using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aegis.Agents;
using Aegis.Api;
using Aegis.Audit;
using Aegis.DataContext;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Observability;
using Aegis.Orchestration;
using Aegis.Orleans;
using Aegis.Persistence;
using Aegis.Providers;
using Aegis.Tools;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Orleans;
using Orleans.Configuration;
using Orleans.Runtime;
using Orleans.Storage;

namespace Aegis.IntegrationTests;

[Collection(SqlServerExecutionGraphCollection.Name)]
public sealed partial class SqlServerGoalEndToEndTests : IAsyncLifetime
{
    private const string Subject = "goal-owner";
    private const string OtherSubject = "other-goal-owner";
    private const string Goal = "Summarise the report";
    private const string Answer = "The controlled model completed the goal.";
    private const string Issuer = "https://issuer.example.test";
    private const string Audience = "goal-integration-test";
    private const string Model = "goal-test-model";
    private const string Provider = "openai-compatible";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private readonly string _connectionString = GetDisposableConnectionString();
    // A silo helper process receives the parent test's tenant, cluster and keys so that both silos share one cluster.
    private readonly Guid _tenant = GoalSiloHelperEnvironment.Value("TENANT") is { } tenant ? Guid.Parse(tenant) : Guid.NewGuid();
    private readonly Guid _otherTenant = Guid.NewGuid();
    private readonly string _serviceId = GoalSiloHelperEnvironment.Value("SERVICE") ?? $"goal-e2e-{Guid.NewGuid():N}";
    private readonly string _scopeKey = GoalSiloHelperEnvironment.Value("SCOPE_KEY") ?? NewKey();
    private static readonly string OldResponseKey = GoalSiloHelperEnvironment.Value("RESPONSE_KEY") ?? NewKey();
    private static readonly string NewResponseKey = NewKey();
    private readonly SigningCredentials _credentials = new(
        new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)), SecurityAlgorithms.HmacSha256);

    public Task InitializeAsync() => new SqlServerExecutionGraphMigrator(_connectionString).MigrateAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [GoalEndToEndSqlFact]
    public async Task ReadinessChecksSchemaAndOrleansAndSnapshotsDoNotExposeTenantData()
    {
        var graph = new SqlServerExecutionGraph(_connectionString);
        await graph.AddNodeAsync(ExecutionNode.Create(_tenant, ExecutionNodeType.Goal, "private fixture payload"));
        await graph.AddNodeAsync(ExecutionNode.Create(_otherTenant, ExecutionNodeType.Goal, "outside allowlist"));
        var store = new SqlServerGraphOutboxStore(_connectionString, maximumAttempts: 1);
        var claim = Assert.IsType<GraphOutboxClaim>(await store.ClaimAsync(_tenant, "worker", TimeSpan.FromMinutes(1)));
        Assert.True(await store.RetryAsync(_tenant, claim.Message.OutboxId, claim.LeaseToken, TimeSpan.Zero));
        var observed = new ConcurrentDictionary<(string Instrument, string State), long>();
        using var meter = new MeterListener();
        meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == AegisTelemetry.InstrumentationName && instrument is ObservableGauge<long>)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "aegis.state" && tag.Value is string state)
                {
                    observed[(instrument.Name, state)] = measurement;
                }
            }
        });
        meter.Start();
        var spans = new ConcurrentQueue<(string Name, KeyValuePair<string, object?>[] Tags)>();
        using var activities = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AegisTelemetry.InstrumentationName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => spans.Enqueue((activity.OperationName, activity.TagObjects.ToArray()))
        };
        ActivitySource.AddActivityListener(activities);

        await using var host = CreateHost(new ModelTransport(), monitoring: true);
        using var client = CreateClient(host, _tenant, Subject);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        using var deadline = new CancellationTokenSource(Deadline);
        do
        {
            meter.RecordObservableInstruments();
            if (observed.ContainsKey(("aegis.outbox.rows", "DeadLetter")))
            {
                break;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(50), deadline.Token);
        }
        while (true);
        Assert.Equal(1, observed[("aegis.outbox.rows", "DeadLetter")]);
        Assert.Equal(0, observed[("aegis.outbox.rows", "Pending")]);
        Assert.Contains(("aegis.goal.queue.rows", "Pending"), observed.Keys);
        Assert.Contains(("aegis.provider.ledger.rows", "Uncertain"), observed.Keys);
        await SubmitAsync(client);
        var submission = Assert.Single(spans, span => span.Name == "goal.queue.submit");
        var outcome = Assert.Single(submission.Tags);
        Assert.Equal(new KeyValuePair<string, object?>("aegis.outcome", "accepted"), outcome);
        Assert.Contains(spans, span => span.Name == "ops.snapshot");

        await ExecuteSqlAsync("""
            UPDATE dbo.AegisSchemaMigrations SET MigrationId = 'test-unexpected-migration'
            WHERE MigrationId = '014_GraphOutboxPolicies';
            """);
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
            var notReady = await client.GetAsync("/health/ready");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, notReady.StatusCode);
            Assert.Equal("Unhealthy", await notReady.Content.ReadAsStringAsync());
        }
        finally
        {
            await ExecuteSqlAsync("""
                UPDATE dbo.AegisSchemaMigrations SET MigrationId = '014_GraphOutboxPolicies'
                WHERE MigrationId = 'test-unexpected-migration';
                """);
        }
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
    }

    [GoalEndToEndSqlFact]
    public async Task OutboxOperatorRoutesCanInspectRequeueAndPruneWithoutASink()
    {
        await new SqlServerExecutionGraph(_connectionString).AddNodeAsync(
            ExecutionNode.Create(_tenant, ExecutionNodeType.Goal, "outbox operator"));
        var store = new SqlServerGraphOutboxStore(_connectionString, maximumAttempts: 1);
        var claim = Assert.IsType<GraphOutboxClaim>(await store.ClaimAsync(_tenant, "worker", TimeSpan.FromMinutes(1)));
        Assert.True(await store.RetryAsync(_tenant, claim.Message.OutboxId, claim.LeaseToken, TimeSpan.Zero));
        await using var host = CreateHost(new ModelTransport(), outboxOperators: true);
        using var owner = CreateClient(host, _tenant, Subject);
        using var outsideAllowlist = CreateClient(host, _otherTenant, Subject);
        var dead = Assert.Single((await owner.GetFromJsonAsync<GraphOutboxDeadLetter[]>(
            "/api/operator/outbox/dead-letters"))!);
        Assert.Equal("SinkFailure", dead.Reason);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsideAllowlist.GetAsync("/api/operator/outbox/dead-letters")).StatusCode);
        var path = $"/api/operator/outbox/{dead.OutboxId:D}/requeue";
        var request = new GraphOutboxRequeueRequest(dead.Token);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync(path, request)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(path, request)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync("/api/operator/outbox/retention",
            new GraphOutboxRetentionRequest(7, 1))).StatusCode);
        Assert.Equal(dead.OutboxId, (await store.ClaimAsync(_tenant, "worker", TimeSpan.FromMinutes(1)))!.Message.OutboxId);
    }

    [GoalEndToEndSqlFact]
    public async Task OfflineKeyLifecycleResumesMigratesLegacyAndRefusesRetirementUntilUsageIsZero()
    {
        const string retired = "key-lifecycle-target";
        const string snapshot = """{"private":"session"}""";
        var old = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aegis:AgentSessions:KeyId"] = retired,
            ["Aegis:AgentSessions:Key"] = OldResponseKey,
            ["Aegis:ConversationHistory:KeyId"] = retired,
            ["Aegis:ConversationHistory:Key"] = OldResponseKey
        }).Build();
        var values = new Dictionary<string, string?>();
        foreach (var section in new[] { "GoalResponses", "AgentSessions", "ConversationHistory" })
        {
            values[$"Aegis:{section}:KeyId"] = "new-key";
            values[$"Aegis:{section}:Key"] = NewResponseKey;
            values[$"Aegis:{section}:PreviousKeys:0:KeyId"] = retired;
            values[$"Aegis:{section}:PreviousKeys:0:Key"] = OldResponseKey;
        }
        values["Aegis:GoalResponses:PreviousKeys:1:KeyId"] = "old-key";
        values["Aegis:GoalResponses:PreviousKeys:1:Key"] = OldResponseKey;
        var current = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var execution = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var legacyId = Guid.NewGuid();
        var historyId = Guid.NewGuid();
        var observed = DateTimeOffset.UtcNow;
        var turnId = Guid.NewGuid();
        var operation = Guid.NewGuid();
        var binding = new ConversationHistoryTurnBinding(_tenant, historyId, execution, turnId, 1,
            ConversationHistoryRole.User, DataClassification.Public, Provider, Model, operation, operation, observed);
        SqlServerKeyMaintenance maintenance;
        Guid goalExecution;
        await using (var host = CreateHost(new ModelTransport(), responseKeyId: retired))
        using (var client = CreateClient(host, _tenant, Subject))
        {
            var grainStorage = host.Services.GetRequiredKeyedService<IGrainStorage>("AegisRuntime");
            maintenance = new(_connectionString, current, host.Services.GetRequiredService<IGrainStorageSerializer>());
            foreach (var conversation in new[] { sessionId, legacyId })
            {
                var stored = conversation == legacyId ? snapshot
                    : new AgentSessionStateProtector(old).Protect(_tenant, conversation, execution, "agent", 1, snapshot);
                var session = new ConversationState
                {
                    TenantId = _tenant, ConversationId = conversation, ExecutionId = execution, Version = 1,
                    AgentSessions = new() { ["agent"] = new(_tenant, conversation, execution, "agent", 1, stored, observed) }
                };
                await grainStorage.WriteStateAsync("conversation", GrainId.Create("conversation",
                    RuntimeGrainKey.Create(_tenant, conversation)), new GrainState<ConversationState>(session));
            }
            var history = new ConversationHistoryState
            {
                TenantId = _tenant, ConversationId = historyId, ExecutionId = execution, Version = 1,
                HighestClassification = DataClassification.Public, LastSequence = 1,
                Turns = [new(turnId, 1, binding.Role, binding.Classification, Provider, Model, operation, operation,
                    observed, Answer.Length, new ConversationHistoryProtector(old).Protect(binding, Answer))]
            };
            await grainStorage.WriteStateAsync("conversationHistory", GrainId.Create("conversationhistory",
                RuntimeGrainKey.Create(_tenant, historyId)), new GrainState<ConversationHistoryState>(history));

            goalExecution = await SubmitAsync(client);
            var worker = host.Services.GetRequiredService<GoalWorkDispatcher>();
            await worker.StartAsync(CancellationToken.None);
            try
            {
                await WaitForStatusAsync(goalExecution, GoalWorkStatus.Completed);
                await AssertStoredResponseAsync(goalExecution, retired);
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => maintenance.RunAsync("usage", "sessions", retired, 0, 1));
        }

        foreach (var store in new[] { "responses", "sessions", "history" })
        {
            var usage = await maintenance.RunAsync("usage", store, retired, 0, 1);
            Assert.Equal(1, usage.References);
            Assert.Equal(store == "sessions" ? 1 : 0, usage.Legacy);
            await Assert.ThrowsAsync<InvalidOperationException>(() => maintenance.RunAsync("retire", store, retired, 0, 1));
            var cursor = 0L;
            KeyMaintenanceResult batch;
            do
            {
                batch = await maintenance.RunAsync("migrate", store, null, cursor, 1);
                Assert.InRange(batch.Rows, 0, 1);
                cursor = batch.After;
            }
            while (batch.More);
            Assert.Equal(0, (await maintenance.RunAsync("migrate", store, null, 0, 1)).Rewritten);
            var retiredUsage = await maintenance.RunAsync("retire", store, retired, 0, 1);
            Assert.Equal(0, retiredUsage.References);
            Assert.Equal(0, retiredUsage.Legacy);
            await maintenance.RunAsync("retire", store, retired, 0, 1);
        }
        await AssertStoredResponseAsync(goalExecution, "new-key");
        await using var readers = CreateHost(new ModelTransport(), rotate: true);
        using var owner = CreateClient(readers, _tenant, Subject);
        await AssertResponseAsync(owner, goalExecution);
        var storage = readers.Services.GetRequiredKeyedService<IGrainStorage>("AegisRuntime");
        var activeOnly = new ConfigurationBuilder().AddInMemoryCollection(values.Where(item =>
            !item.Key.Contains("PreviousKeys", StringComparison.Ordinal))).Build();
        foreach (var conversation in new[] { sessionId, legacyId })
        {
            var loaded = new GrainState<ConversationState>(new());
            await storage.ReadStateAsync("conversation", GrainId.Create("conversation",
                RuntimeGrainKey.Create(_tenant, conversation)), loaded);
            Assert.NotNull(loaded.State);
            Assert.Equal(snapshot, new AgentSessionStateProtector(activeOnly).Unprotect(loaded.State.AgentSessions["agent"]));
        }
        var loadedHistory = new GrainState<ConversationHistoryState>(new());
        await storage.ReadStateAsync("conversationHistory", GrainId.Create("conversationhistory",
            RuntimeGrainKey.Create(_tenant, historyId)), loadedHistory);
        Assert.NotNull(loadedHistory.State);
        Assert.Equal(Answer, new ConversationHistoryProtector(activeOnly)
            .Unprotect(binding, Assert.Single(loadedHistory.State.Turns).ProtectedText));
    }

    [GoalEndToEndSqlFact]
    public async Task ProviderOperatorRoutesRequireExactGrantsAndUseTheAuthenticatedTenant()
    {
        var key = new ProviderOperationKey(_tenant, Guid.NewGuid(), Guid.NewGuid());
        var digest = new string('A', 64);
        var ledger = new SqlServerProviderExecutionLedger(_connectionString);
        var claim = Assert.IsType<ProviderExecutionClaim>(await ledger.ClaimAsync(key, digest, false, null));
        Assert.True(await ledger.MarkStartedAsync(claim));
        Assert.True(await ledger.FinishAsync(claim, ProviderExecutionOutcome.Uncertain, null));
        var transport = new ModelTransport();
        await using var host = CreateHost(transport, providerOperations: true);
        using var owner = CreateClient(host, _tenant, Subject);
        using var denied = CreateClient(host, _tenant, OtherSubject);
        using var anonymous = host.CreateClient();
        var path = $"/api/operator/provider/{key.ExecutionId:D}/{key.OperationId:D}";
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await denied.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(path)).StatusCode);
        var resolution = new ResolveProviderOperationRequest("Abandoned", digest);
        Assert.Equal(HttpStatusCode.Forbidden, (await denied.PostAsJsonAsync(path + "/resolution", resolution)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync(path + "/resolution", resolution)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"/api/operator/provider/{Guid.NewGuid():D}/{key.OperationId:D}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync("/api/operator/provider/retention",
            new ProviderRetentionRequest(30, 1))).StatusCode);
        Assert.Empty(transport.Requests);
    }

    [GoalEndToEndSqlFact]
    public async Task SubmitsDispatchesAndRetrievesEncryptedResponsesAcrossKeyRotation()
    {
        var oldTransport = new ModelTransport();
        Guid first;
        await using (var original = CreateHost(oldTransport))
        using (var owner = CreateClient(original, _tenant, Subject))
        {
            first = await SubmitAsync(owner);
            var queued = await GetWorkAsync(first);
            Assert.Equal(GoalWorkStatus.Pending, queued.Status);
            Assert.Equal(Subject, queued.SubjectId);
            await AssertResponseStatusAsync(owner, first, HttpStatusCode.NotFound);

            var worker = original.Services.GetRequiredService<GoalWorkDispatcher>();
            await worker.StartAsync(CancellationToken.None);
            try
            {
                Assert.Equal(1, (await WaitForStatusAsync(first, GoalWorkStatus.Completed)).Attempt);
                await AssertResponseAsync(owner, first);
                await AssertStoredResponseAsync(first, "old-key");
                Assert.Single(oldTransport.Requests);
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }
        }

        var newTransport = new ModelTransport();
        await using var rotated = CreateHost(newTransport, rotate: true);
        using var rotatedOwner = CreateClient(rotated, _tenant, Subject);
        using var otherSubject = CreateClient(rotated, _tenant, OtherSubject);
        using var otherTenant = CreateClient(rotated, _otherTenant, Subject);
        using var anonymous = rotated.CreateClient();

        await AssertResponseAsync(rotatedOwner, first);
        await AssertResponseStatusAsync(otherSubject, first, HttpStatusCode.NotFound);
        await AssertResponseStatusAsync(otherTenant, first, HttpStatusCode.NotFound);
        await AssertResponseStatusAsync(anonymous, first, HttpStatusCode.Unauthorized);
        Assert.Equal(first, await SubmitAsync(rotatedOwner, first, GoalWorkStatus.Completed));

        var second = await SubmitAsync(rotatedOwner);
        var rotatedWorker = rotated.Services.GetRequiredService<GoalWorkDispatcher>();
        await rotatedWorker.StartAsync(CancellationToken.None);
        try
        {
            await WaitForStatusAsync(second, GoalWorkStatus.Completed);
            await AssertResponseAsync(rotatedOwner, second);
            await AssertStoredResponseAsync(first, "old-key");
            await AssertStoredResponseAsync(second, "new-key");
            Assert.Single(newTransport.Requests);
        }
        finally
        {
            await rotatedWorker.StopAsync(CancellationToken.None);
        }

        AssertModelRequest(Assert.Single(oldTransport.Requests));
        AssertModelRequest(Assert.Single(newTransport.Requests));
        var replay = await new ExecutionReplayService(new SqlServerAuditEventStore(_connectionString))
            .ReplayAsync(_tenant, first);
        Assert.True(replay.IntegrityVerified);
        var events = replay.Events;
        Assert.Single(events, item => item.Kind == AuditEventKind.Tool && item.Phase == AuditEventPhase.Completed &&
            item.Attributes.TryGetValue("toolId", out var tool) && tool == "goal.metrics");
        Assert.Single(events, item => HasGoalStatus(item, "DispatchStarted"));
        Assert.Contains(events, item => item.Kind == AuditEventKind.Governance &&
            item.Attributes.TryGetValue("resourceId", out var resource) && resource == "goal.response" &&
            item.Attributes.TryGetValue("allowed", out var allowed) && allowed == "True");
        Assert.Equal(new[] { 1, 1 }, await ReadDispatchStateVersionsAsync());
    }

    [GoalEndToEndSqlFact]
    public async Task RestartsSiloAndReclaimsExpiredLeaseWithoutDispatchingTwice()
    {
        GoalWorkItem abandoned;
        var originalTransport = new ModelTransport();
        await using (var original = CreateHost(originalTransport))
        using (var owner = CreateClient(original, _tenant, Subject))
        {
            var execution = await SubmitAsync(owner);
            abandoned = Assert.IsType<GoalWorkItem>(await Store.ClaimNextAsync("interrupted-worker", TimeSpan.FromMinutes(2)));
            Assert.Equal(execution, abandoned.ExecutionId);
            await RecordLeaseAsync(original.Services, abandoned);
            Assert.Equal(new[] { 1 }, await ReadDispatchStateVersionsAsync());
        }
        Assert.Empty(originalTransport.Requests);

        await ExpireLeaseAsync(abandoned.WorkId);
        var transport = new ModelTransport();
        await using var restarted = CreateHost(transport);
        using var restartedOwner = CreateClient(restarted, _tenant, Subject);
        var expired = await Assert.ThrowsAsync<InvalidOperationException>(
            () => RecordLeaseAsync(restarted.Services, abandoned));
        Assert.Contains("no longer current", expired.Message);
        Assert.False(await Store.MarkDispatchStartedAsync(abandoned.WorkId, abandoned.LeaseToken!.Value));

        var worker = restarted.Services.GetRequiredService<GoalWorkDispatcher>();
        await worker.StartAsync(CancellationToken.None);
        try
        {
            var completed = await WaitForStatusAsync(abandoned.ExecutionId, GoalWorkStatus.Completed);
            Assert.Equal(2, completed.Attempt);
            Assert.Equal(new[] { 2 }, await ReadDispatchStateVersionsAsync());
            Assert.Single(transport.Requests);
            await AssertResponseAsync(restartedOwner, abandoned.ExecutionId);
            var events = await ReadAuditAsync(abandoned.ExecutionId);
            Assert.Contains(events, item => HasGoalStatus(item, "RetryPending"));
            Assert.Single(events, item => HasGoalStatus(item, "DispatchStarted"));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [GoalEndToEndSqlFact]
    public async Task ExpiredInFlightDispatchBecomesUncertainAndRejectsLateCompletion()
    {
        var transport = new ModelTransport(pause: true);
        Guid execution;
        await using (var original = CreateHost(transport))
        using (var owner = CreateClient(original, _tenant, Subject))
        {
            execution = await SubmitAsync(owner);
            var worker = original.Services.GetRequiredService<GoalWorkDispatcher>();
            await worker.StartAsync(CancellationToken.None);
            try
            {
                await transport.Entered.Task.WaitAsync(Deadline);
                var dispatching = await GetWorkAsync(execution);
                Assert.Equal(GoalWorkStatus.Dispatching, dispatching.Status);
                Assert.Equal("Dispatching", await ProviderStatusAsync(execution));
                Assert.False(await Store.MarkDispatchStartedAsync(dispatching.WorkId, dispatching.LeaseToken!.Value));
                await ExpireLeaseAsync(dispatching.WorkId);
                Assert.Null(await Store.ClaimNextAsync("replacement-worker", TimeSpan.FromMinutes(2)));
                var response = original.Services.GetRequiredService<IGoalResponseProtector>()
                    .Protect(_tenant, execution, dispatching.WorkId, Answer);
                Assert.False(await Store.CompleteAsync(dispatching.WorkId, dispatching.LeaseToken.Value,
                    AnswerDigest(), response, Provider, Model));
                transport.Resume.TrySetResult();
            }
            finally
            {
                transport.Resume.TrySetResult();
                await worker.StopAsync(CancellationToken.None);
            }
        }

        var restartedTransport = new ModelTransport();
        await using var restarted = CreateHost(restartedTransport);
        using var restartedOwner = CreateClient(restarted, _tenant, Subject);
        var next = await SubmitAsync(restartedOwner);
        var restartedWorker = restarted.Services.GetRequiredService<GoalWorkDispatcher>();
        await restartedWorker.StartAsync(CancellationToken.None);
        try
        {
            await WaitForStatusAsync(next, GoalWorkStatus.Completed);
            var uncertain = await GetWorkAsync(execution);
            Assert.Equal(GoalWorkStatus.Uncertain, uncertain.Status);
            Assert.Equal("LeaseExpiredAfterDispatchStart", uncertain.LastErrorCode);
            Assert.Equal("Uncertain", await ProviderStatusAsync(execution));
            Assert.Equal(1, uncertain.Attempt);
            Assert.Null(await Store.GetResponseAsync(_tenant, execution, Subject));
            await AssertResponseStatusAsync(restartedOwner, execution, HttpStatusCode.NotFound);
            Assert.Single(transport.Requests);
            Assert.Single(restartedTransport.Requests);
            Assert.Single(await ReadAuditAsync(execution), item => HasGoalStatus(item, "DispatchStarted"));
        }
        finally
        {
            await restartedWorker.StopAsync(CancellationToken.None);
        }
    }

    [GoalEndToEndSqlFact]
    public async Task RestartAfterPossibleDeliveryOnlyRetrievesTheOriginalScopedResult()
    {
        var provider = new RetrievableProvider();
        Guid execution;
        await using (var original = CreateHost(new ModelTransport(), provider: provider))
        using (var owner = CreateClient(original, _tenant, Subject))
        {
            execution = await SubmitAsync(owner);
            var worker = original.Services.GetRequiredService<GoalWorkDispatcher>();
            await worker.StartAsync(CancellationToken.None);
            try
            {
                await provider.Entered.Task.WaitAsync(Deadline);
                var dispatching = await GetWorkAsync(execution);
                Assert.Equal("Dispatching", await ProviderStatusAsync(execution));
                await ExpireLeaseAsync(dispatching.WorkId);
                Assert.Null(await Store.ClaimNextAsync("recovery", TimeSpan.FromMinutes(2)));
                var retry = await GetWorkAsync(execution);
                Assert.Equal(GoalWorkStatus.Pending, retry.Status);
                Assert.True(retry.ProviderRecoveryOnly);
                Assert.Equal("Uncertain", await ProviderStatusAsync(execution));
                Assert.Null(await Store.GetResponseAsync(_tenant, execution, Subject));
            }
            finally
            {
                provider.Resume.TrySetResult();
                await worker.StopAsync(CancellationToken.None);
            }
        }

        Assert.Equal("Uncertain", await ProviderStatusAsync(execution));
        var key = new ProviderOperationKey(_tenant, execution, execution);
        Assert.Equal(key, Assert.Single(provider.Requests));
        var restartedProvider = new RetrievableProvider();
        await using var restarted = CreateHost(new ModelTransport(), provider: restartedProvider);
        using var restartedOwner = CreateClient(restarted, _tenant, Subject);
        var restartedWorker = restarted.Services.GetRequiredService<GoalWorkDispatcher>();
        await restartedWorker.StartAsync(CancellationToken.None);
        try
        {
            var completed = await WaitForStatusAsync(execution, GoalWorkStatus.Completed);
            Assert.Equal(2, completed.Attempt);
            Assert.Equal("Completed", await ProviderStatusAsync(execution));
            Assert.Empty(restartedProvider.Requests);
            Assert.Equal(key, Assert.Single(restartedProvider.Lookups));
            await AssertResponseAsync(restartedOwner, execution);
            await AssertStoredResponseAsync(execution, "old-key");
            var events = await ReadAuditAsync(execution);
            Assert.Single(events, item => HasGoalStatus(item, "DispatchStarted"));
            Assert.Single(events, item => HasGoalStatus(item, "ReconciliationStarted"));
            var lookup = Assert.Single(events, item => item.Kind == AuditEventKind.Provider &&
                item.Phase == AuditEventPhase.Completed && item.Attributes.ContainsKey("reconciliationOnly"));
            Assert.NotEqual(execution, lookup.OperationId);
            Assert.Equal(execution.ToString("D"), lookup.Attributes["originalOperationId"]);
        }
        finally
        {
            await restartedWorker.StopAsync(CancellationToken.None);
        }
    }

    [GoalEndToEndSqlFact]
    public async Task ExplicitRefusalIsAuditedBeforeBoundedRetryWithTheSameKey()
    {
        var transport = new ModelTransport(rejectFirst: true);
        await using var host = CreateHost(transport);
        using var owner = CreateClient(host, _tenant, Subject);
        var execution = await SubmitAsync(owner);
        var worker = host.Services.GetRequiredService<GoalWorkDispatcher>();
        await worker.StartAsync(CancellationToken.None);
        try
        {
            var completed = await WaitForStatusAsync(execution, GoalWorkStatus.Completed);
            Assert.Equal(2, completed.Attempt);
            Assert.Equal("Completed", await ProviderStatusAsync(execution));
            Assert.Equal(2, transport.Keys.Count);
            Assert.Single(transport.Keys.Distinct());
            Assert.Equal(transport.Requests.First(), transport.Requests.Last());
            var replay = await new ExecutionReplayService(new SqlServerAuditEventStore(_connectionString))
                .ReplayAsync(_tenant, execution);
            Assert.True(replay.IntegrityVerified);
            Assert.True(replay.IsComplete);
            Assert.Single(replay.Events, item => HasGoalStatus(item, "ProviderRejected"));
            Assert.Single(replay.Events, item => item.Kind == AuditEventKind.Provider &&
                item.Attributes.TryGetValue("outcome", out var outcome) && outcome == "Rejected");
            await AssertResponseAsync(owner, execution);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [GoalEndToEndSqlFact]
    public async Task TerminalAuditFailureAfterDeliveryWithholdsOutputAndParksWork()
    {
        var transport = new ModelTransport();
        await using var host = CreateHost(transport);
        using var owner = CreateClient(host, _tenant, Subject);
        var execution = await SubmitAsync(owner);
        await ExecuteSqlAsync($"""
            CREATE TRIGGER dbo.TR_ProviderTerminalAuditFailure ON dbo.ExecutionAuditEvents AFTER INSERT AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted WHERE ExecutionId = '{execution:D}'
                    AND EventKind = {(int)AuditEventKind.Provider} AND Phase = {(int)AuditEventPhase.Completed})
                    THROW 51020, 'Injected provider completion audit failure.', 1;
            END;
            """);
        var worker = host.Services.GetRequiredService<GoalWorkDispatcher>();
        try
        {
            await worker.StartAsync(CancellationToken.None);
            await WaitForStatusAsync(execution, GoalWorkStatus.Uncertain);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await ExecuteSqlAsync("DROP TRIGGER dbo.TR_ProviderTerminalAuditFailure;");
        }

        Assert.Equal("Uncertain", await ProviderStatusAsync(execution));
        Assert.Equal(execution, await SubmitAsync(owner, execution, GoalWorkStatus.Uncertain));
        Assert.Null(await Store.ClaimNextAsync("restart", TimeSpan.FromMinutes(2)));
        Assert.Single(transport.Requests);
        await AssertResponseStatusAsync(owner, execution, HttpStatusCode.NotFound);
        var events = await ReadAuditAsync(execution);
        Assert.Contains(events, item => item.Kind == AuditEventKind.Provider &&
            item.Attributes.TryGetValue("outcome", out var outcome) && outcome == "Uncertain");
    }

    [GoalEndToEndSqlFact]
    public async Task SqlAuditFailurePreventsDispatchAndWithholdsExistingResponse()
    {
        var transport = new ModelTransport();
        await using var host = CreateHost(transport);
        using var owner = CreateClient(host, _tenant, Subject);
        var control = await SubmitAsync(owner);
        var worker = host.Services.GetRequiredService<GoalWorkDispatcher>();
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitForStatusAsync(control, GoalWorkStatus.Completed);
            await AssertResponseAsync(owner, control);

            var blocked = Guid.NewGuid();
            await ExecuteSqlAsync($"""
                CREATE TRIGGER dbo.TR_GoalEndToEndAuditFailure ON dbo.ExecutionAuditEvents AFTER INSERT AS
                BEGIN
                    SET NOCOUNT ON;
                    IF EXISTS (SELECT 1 FROM inserted WHERE
                        (ExecutionId = '{blocked:D}' AND JSON_VALUE(AttributesJson, '$.resourceId') = 'goal.read') OR
                        (ExecutionId = '{control:D}' AND JSON_VALUE(AttributesJson, '$.resourceId') = 'goal.response'))
                        THROW 51020, 'Injected goal authorisation audit failure.', 1;
                END;
                """);
            try
            {
                await SubmitAsync(owner, blocked);
                var failed = await WaitForStatusAsync(blocked, GoalWorkStatus.Failed);
                Assert.Equal("GovernanceDenied", failed.LastErrorCode);
                Assert.Null(failed.DispatchStartedAt);
                Assert.Null(await Store.GetResponseAsync(_tenant, blocked, Subject));
                Assert.Single(transport.Requests);
                await AssertResponseStatusAsync(owner, control, HttpStatusCode.InternalServerError);
            }
            finally
            {
                await ExecuteSqlAsync("DROP TRIGGER dbo.TR_GoalEndToEndAuditFailure;");
            }

            await AssertResponseAsync(owner, control);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private SqlServerGoalWorkStore Store => new(_connectionString);

    private GoalHost CreateHost(HttpMessageHandler transport, bool rotate = false, IExecutionProvider? provider = null,
        bool providerOperations = false, string? responseKeyId = null, bool outboxOperators = false,
        bool monitoring = false, Action<IServiceCollection>? services = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:ExecutionGraph"] = _connectionString,
            ["Aegis:GoalSubmission:Enabled"] = "true",
            ["Aegis:GoalWorker:Enabled"] = "false",
            ["Aegis:GraphOutbox:Enabled"] = "false",
            ["Aegis:GraphOutbox:OperatorEnabled"] = outboxOperators.ToString(),
            ["Aegis:GraphOutbox:RetentionEnabled"] = outboxOperators.ToString(),
            ["Aegis:GraphOutbox:TenantIds:0"] = _tenant.ToString("D"),
            ["Aegis:Telemetry:SnapshotsEnabled"] = monitoring.ToString(),
            ["Aegis:ProviderOperations:Enabled"] = providerOperations.ToString(),
            ["Aegis:ProviderOperations:RetentionEnabled"] = providerOperations.ToString(),
            ["Aegis:Authentication:Authority"] = "",
            ["Aegis:Authentication:Audience"] = "",
            ["Aegis:Authentication:TenantClaim"] = "tenant_id",
            ["Aegis:Authentication:SubjectClaim"] = "sub",
            ["Aegis:GoalWorker:ModelId"] = Model,
            ["Aegis:Internal:ScopeTicketSigningKey"] = _scopeKey,
            ["Aegis:GoalResponses:KeyId"] = responseKeyId ?? (rotate ? "new-key" : "old-key"),
            ["Aegis:GoalResponses:Key"] = rotate ? NewResponseKey : OldResponseKey,
            ["Aegis:ModelProvider:ProviderId"] = Provider,
            ["Aegis:ModelProvider:Endpoint"] = "https://model.example.test/chat",
            ["Aegis:ModelProvider:ApiKey"] = "fixture-only",
            ["Aegis:ModelProvider:ModelIds:0"] = Model,
            ["Orleans:ClusterId"] = _serviceId,
            ["Orleans:ServiceId"] = _serviceId
        };
        if (rotate)
        {
            values["Aegis:GoalResponses:PreviousKeys:0:KeyId"] = "old-key";
            values["Aegis:GoalResponses:PreviousKeys:0:Key"] = OldResponseKey;
        }

        var permissions = new[]
        {
            (GovernanceActions.AccessData, "ExecutionEntity", "goal.response"),
            (GovernanceActions.ManageExecution, "ExecutionEntity", "goal.submit"),
            (GovernanceActions.AccessData, "ExecutionEntity", "goal.read"),
            (GovernanceActions.InvokeAgent, "Agent", "goal-worker"),
            (GovernanceActions.InvokeTool, "Tool", "goal.metrics"),
            (GovernanceActions.SelectModel, "Model", $"{Provider}/{Model}"),
            ("operations.admin", "ExecutionEntity", "provider.inspect"),
            ("operations.admin", "ExecutionEntity", "provider.resolve"),
            ("operations.admin", "ExecutionEntity", "provider.retention"),
            ("operations.admin", "ExecutionEntity", "outbox.inspect"),
            ("operations.admin", "ExecutionEntity", "outbox.requeue"),
            ("operations.admin", "ExecutionEntity", "outbox.retention")
        };
        var identities = new[] { (_tenant, Subject), (_tenant, OtherSubject), (_otherTenant, Subject) };
        for (var index = 0; index < identities.Length; index++)
        {
            var prefix = $"Aegis:Authorization:Grants:{index}";
            values[$"{prefix}:TenantId"] = identities[index].Item1.ToString("D");
            values[$"{prefix}:SubjectId"] = identities[index].Item2;
            values[$"{prefix}:MaximumAgentDelegationDepth"] = "1";
            var count = index == 0 ? permissions.Length : 1;
            for (var permission = 0; permission < count; permission++)
            {
                var (action, kind, id) = permissions[permission];
                values[$"{prefix}:Permissions:{permission}:Action"] = action;
                values[$"{prefix}:Permissions:{permission}:ResourceKind"] = kind;
                values[$"{prefix}:Permissions:{permission}:ResourceId"] = id;
            }
            if (outboxOperators && index == 2)
            {
                values[$"{prefix}:Permissions:1:Action"] = "operations.admin";
                values[$"{prefix}:Permissions:1:ResourceKind"] = "ExecutionEntity";
                values[$"{prefix}:Permissions:1:ResourceId"] = "outbox.inspect";
            }
        }

        return new GoalHost(values, _credentials.Key, transport, provider, services);
    }

    private HttpClient CreateClient(GoalHost host, Guid tenant, string subject)
    {
        var client = host.CreateClient();
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Subject = new ClaimsIdentity([new Claim("tenant_id", tenant.ToString("D")), new Claim("sub", subject)]),
            SigningCredentials = _credentials
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<Guid> SubmitAsync(
        HttpClient client, Guid? idempotencyKey = null, GoalWorkStatus expected = GoalWorkStatus.Pending)
    {
        var execution = idempotencyKey ?? Guid.NewGuid();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/goals") { Content = JsonContent.Create(new SubmitGoalRequest(Goal)) };
        request.Headers.Add("Idempotency-Key", execution.ToString("D"));
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var submitted = Assert.IsType<GoalSubmissionResult>(await response.Content.ReadFromJsonAsync<GoalSubmissionResult>());
        Assert.Equal(execution, submitted.ExecutionId);
        Assert.Equal(expected, submitted.Status);
        return execution;
    }

    private static async Task AssertResponseAsync(HttpClient client, Guid execution)
    {
        using var response = await client.GetAsync($"/api/goals/{execution:D}/response");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(Answer, body.GetProperty("response").GetString());
    }

    private static async Task AssertResponseStatusAsync(HttpClient client, Guid execution, HttpStatusCode status)
    {
        using var response = await client.GetAsync($"/api/goals/{execution:D}/response");
        Assert.Equal(status, response.StatusCode);
        Assert.DoesNotContain(Answer, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private async Task AssertStoredResponseAsync(Guid execution, string keyId)
    {
        var stored = Assert.IsType<StoredGoalResponse>(await Store.GetResponseAsync(_tenant, execution, Subject));
        Assert.Equal(keyId, stored.Response.KeyId);
        Assert.Equal(AnswerDigest(), stored.ResponseSha256);
        Assert.NotEqual(Encoding.UTF8.GetBytes(Answer), Convert.FromBase64String(stored.Response.Ciphertext));
        Assert.Equal(12, Convert.FromBase64String(stored.Response.Nonce).Length);
        Assert.Equal(16, Convert.FromBase64String(stored.Response.Tag).Length);
    }

    private async Task<GoalWorkItem> GetWorkAsync(Guid execution) =>
        Assert.IsType<GoalWorkItem>(await Store.GetAsync(_tenant, GoalSubmissionService.StableId(_tenant, execution, "goal-work")));

    private async Task<string> ProviderStatusAsync(Guid execution)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT Status, RequestHash, OutputHash, LeaseToken FROM dbo.ProviderExecutions
            WHERE TenantId = @tenant AND ExecutionId = @id AND OperationId = @id;
            """, connection);
        command.Parameters.AddWithValue("@tenant", _tenant);
        command.Parameters.AddWithValue("@id", execution);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var status = reader.GetString(0);
        Assert.True(AuditEventIntegrity.IsHash(reader.GetString(1)));
        Assert.Equal(status == "Completed" ? AnswerDigest() : null, reader.IsDBNull(2) ? null : reader.GetString(2));
        Assert.Equal(status != "Dispatching", reader.IsDBNull(3));
        return status;
    }

    private async Task<GoalWorkItem> WaitForStatusAsync(Guid execution, GoalWorkStatus status, TimeSpan? deadline = null)
    {
        using var timeout = new CancellationTokenSource(deadline ?? Deadline);
        while (true)
        {
            var work = await GetWorkAsync(execution);
            if (work.Status == status || work.Status is GoalWorkStatus.Completed or GoalWorkStatus.Failed or GoalWorkStatus.Uncertain ||
                timeout.IsCancellationRequested)
            {
                Assert.True(work.Status == status, $"Expected {status}; found {work.Status} (attempt {work.Attempt}, error {work.LastErrorCode}).");
                return work;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    private ValueTask<IReadOnlyList<AuditEvent>> ReadAuditAsync(Guid execution) =>
        new SqlServerAuditEventStore(_connectionString).GetExecutionEventsAsync(_tenant, execution);

    private static bool HasGoalStatus(AuditEvent audit, string status) =>
        audit.Kind == AuditEventKind.Goal &&
        audit.Attributes.TryGetValue("status", out var recorded) && recorded == status;

    private async Task<int[]> ReadDispatchStateVersionsAsync()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT Version FROM dbo.OrleansStorage
            WHERE ServiceId = @service AND PayloadBinary IS NOT NULL
            ORDER BY Version;
            """, connection);
        command.Parameters.Add("@service", SqlDbType.NVarChar, 150).Value = _serviceId;
        await using var reader = await command.ExecuteReaderAsync();
        var versions = new List<int>();
        while (await reader.ReadAsync())
        {
            versions.Add(reader.GetInt32(0));
        }
        return versions.ToArray();
    }

    private async Task ExpireLeaseAsync(Guid workId) =>
        Assert.Equal(1, await ExecuteSqlAsync("""
            UPDATE dbo.ExecutionWorkItems SET LeaseUntil = DATEADD(SECOND, -1, SYSUTCDATETIME())
            WHERE WorkId = @work AND LeaseToken IS NOT NULL;
            """, workId));

    private async Task<int> ExecuteSqlAsync(string sql, Guid? workId = null)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        if (workId is { } work)
        {
            command.Parameters.Add("@work", SqlDbType.UniqueIdentifier).Value = work;
        }
        return await command.ExecuteNonQueryAsync();
    }

    private static async Task RecordLeaseAsync(IServiceProvider services, GoalWorkItem work)
    {
        var identities = services.GetRequiredService<ExecutionIdentityAccessor>();
        using var identity = identities.Enter(new ExecutionIdentity(
            work.TenantId, work.SubjectId, GovernanceActorKind.Human, work.ActorId));
        var scope = await services.GetRequiredService<IScopeManager>()
            .ResolveForExecutionAsync(work.TenantId, work.SubjectId, work.ExecutionId);
        var ticket = services.GetRequiredService<ExecutionScopeTicketService>().Create(scope);
        var grain = services.GetRequiredService<IGrainFactory>()
            .GetGrain<IGoalDispatchGrain>(RuntimeGrainKey.Create(work.TenantId, work.WorkId));
        RequestContext.Set(ExecutionScopeTicketService.RequestContextKey, ticket);
        try
        {
            await grain.RecordClaimedWorkAsync(work.TenantId, work.ExecutionId, work.WorkId, work.LeaseToken!.Value);
        }
        finally
        {
            RequestContext.Remove(ExecutionScopeTicketService.RequestContextKey);
        }
    }

    private static void AssertModelRequest(string request)
    {
        using var body = JsonDocument.Parse(request);
        Assert.Equal(Model, body.RootElement.GetProperty("model").GetString());
        var message = Assert.Single(body.RootElement.GetProperty("messages").EnumerateArray(),
            item => item.GetProperty("role").GetString() == "user");
        Assert.Equal($"{Goal}{Environment.NewLine}{Environment.NewLine}" +
            "A local, governed text-metrics tool counted 3 words and 20 characters.", message.GetProperty("content").GetString());
    }

    private static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static string AnswerDigest() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Answer)));

    private static string GetDisposableConnectionString()
    {
        var connection = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable(GoalEndToEndSqlFactAttribute.Variable));
        if (!Regex.IsMatch(connection.InitialCatalog, @"\AAegisGoalE2E_[0-9a-f]{32}\z", RegexOptions.CultureInvariant))
        {
            throw new InvalidOperationException("Use a fresh disposable database named AegisGoalE2E_<32 lowercase hex digits>.");
        }
        return connection.ConnectionString;
    }

    private sealed class GoalHost(
        Dictionary<string, string?> settings, SecurityKey signingKey, HttpMessageHandler transport,
        IExecutionProvider? provider, Action<IServiceCollection>? configureServices = null) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(settings));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<EndpointOptions>(options =>
                {
                    using var listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    options.AdvertisedIPAddress = IPAddress.Loopback;
                    options.SiloPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                    options.GatewayPort = 0;
                });
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    options.ConfigurationManager = null;
                    options.Events = new JwtBearerEvents();
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidIssuer = Issuer,
                        ValidAudience = Audience,
                        IssuerSigningKey = signingKey,
                        ValidateIssuerSigningKey = true
                    };
                });
                services.AddHttpClient<OpenAiCompatibleProvider>()
                    .ConfigurePrimaryHttpMessageHandler(() => transport);
                if (provider is not null)
                {
                    services.AddSingleton(new ProviderRegistry([provider]));
                }
                services.AddSingleton<GoalTextMetricsTool>();
                services.AddSingleton<GoalWorkDispatcher>();
                configureServices?.Invoke(services);
            });
        }
    }

    private sealed class RetrievableProvider : IExecutionProvider, IProviderOperationReconciler
    {
        public string ProviderId => Provider;
        public string RecoveryNamespace => "fixture-account";
        public ProviderCapabilities Capabilities { get; } = new(Provider, [Model], true, false, ProviderCostReporting.None);
        public ConcurrentQueue<ProviderOperationKey> Requests { get; } = new();
        public ConcurrentQueue<ProviderOperationKey> Lookups { get; } = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<ProviderExecutionResponse> ExecuteAsync(
            ProviderExecutionRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(new(request.TenantId, request.ExecutionId, request.OperationId));
            Entered.TrySetResult();
            await Resume.Task.WaitAsync(Deadline);
            return Response(request.OperationId);
        }

        public ValueTask<ProviderOperationResult?> RetrieveAsync(
            ProviderOperationKey key, string modelId, CancellationToken cancellationToken = default)
        {
            Lookups.Enqueue(key);
            return ValueTask.FromResult<ProviderOperationResult?>(new(key, modelId, Response(key.OperationId)));
        }

        private static ProviderExecutionResponse Response(Guid operationId) =>
            new(operationId, Provider, ProviderExecutionOutcome.Completed, ProviderCost.Unknown, Answer);
    }

    private sealed class ModelTransport(bool pause = false, bool rejectFirst = false) : HttpMessageHandler
    {
        public ConcurrentQueue<string> Requests { get; } = new();
        public ConcurrentQueue<string> Keys { get; } = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(await request.Content!.ReadAsStringAsync(cancellationToken));
            Keys.Enqueue(request.Headers.GetValues("Idempotency-Key").Single());
            Entered.TrySetResult();
            if (rejectFirst && Requests.Count == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            if (pause)
            {
                await Resume.Task.WaitAsync(cancellationToken);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { choices = new[] { new { message = new { content = Answer } } } })
            };
        }
    }
}

public sealed class GoalEndToEndSqlFactAttribute : FactAttribute
{
    public const string Variable = "AEGIS_GOAL_E2E_TEST_SQLSERVER_CONNECTION_STRING";

    public GoalEndToEndSqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
        {
            Skip = $"Set {Variable} to run SQL goal end-to-end tests.";
        }
    }
}
