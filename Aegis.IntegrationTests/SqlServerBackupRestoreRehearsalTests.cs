using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aegis.Agents;
using Aegis.Api;
using Aegis.Audit;
using Aegis.DataContext;
using Aegis.DataDiscovery;
using Aegis.ExecutionGraph;
using Aegis.Orchestration;
using Aegis.Orleans;
using Aegis.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.Storage;
using Xunit.Abstractions;

namespace Aegis.IntegrationTests;

/// <summary>
/// Opt-in backup and restore rehearsal. It creates its own uniquely named databases on the configured server, seeds
/// representative state through AEGIS code, takes a chain-base full backup plus COPY_ONLY full and log backups with
/// CHECKSUM, restores to the end of the log and to a marked transaction, verifies the restored state and recovery
/// rules, then drops only the databases it created and deletes its backup folder.
/// </summary>
[Trait("Category", Category)]
public sealed class SqlServerBackupRestoreRehearsalTests(ITestOutputHelper output)
{
    public const string Category = "BackupRestoreRehearsal";
    public const string ConnectionVariable = "AEGIS_BACKUP_REHEARSAL_SQLSERVER_CONNECTION_STRING";
    public const string DirectoryVariable = "AEGIS_BACKUP_REHEARSAL_DIRECTORY";
    public const string ReportVariable = "AEGIS_BACKUP_REHEARSAL_REPORT";
    private const string MarkName = "AegisRehearsalMark";
    private const string Subject = "rehearsal-subject";
    private const string Provider = "rehearsal-provider";
    private const string Model = "rehearsal-model";
    private const string ResponseText = "The rehearsal goal completed with a governed answer.";
    private const string UserTurn = "Which assets were discovered?";
    private const string AssistantTurn = "Orders and Customers were discovered; Customers is now stale.";
    private const string SessionSnapshot = """{"rehearsal":"agent session"}""";
    private static readonly Regex OwnedDatabase = new(@"\AAegisRehearsal_[0-9a-f]{32}_(src|rst|pit)\z",
        RegexOptions.CultureInvariant);
    private static readonly TimeSpan LiveLease = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ShortLease = TimeSpan.FromSeconds(10);

    private readonly List<string> _created = [];
    private readonly List<(string Name, bool Passed, long Milliseconds, string Detail)> _checks = [];
    private readonly List<(string Phase, long Milliseconds)> _timings = [];
    private readonly string _run = Guid.NewGuid().ToString("N");
    private readonly string _serviceId = $"aegis-rehearsal-{Guid.NewGuid():N}";
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _outboxTenant = Guid.NewGuid();
    private readonly Guid _catalogueTenant = Guid.NewGuid();
    private readonly string _responseKey1 = NewKey();
    private readonly string _responseKey2 = NewKey();
    private readonly string _historyKey = NewKey();
    private readonly string _sessionKey = NewKey();

    [BackupRestoreRehearsalFact]
    public async Task FullLogAndPointInTimeRestorePreserveStateAndRecoveryRules()
    {
        var server = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionVariable));
        if (!string.IsNullOrEmpty(server.InitialCatalog) &&
            !string.Equals(server.InitialCatalog, "master", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{ConnectionVariable} must target master: the rehearsal creates its own databases.");
        }
        server.InitialCatalog = "master";
        var source = $"AegisRehearsal_{_run}_src";
        var restored = $"AegisRehearsal_{_run}_rst";
        var pointInTime = $"AegisRehearsal_{_run}_pit";
        string? backupDirectory = null;
        var total = Stopwatch.StartNew();
        try
        {
            await using var master = new SqlConnection(server.ConnectionString);
            await master.OpenAsync();
            backupDirectory = await CreateBackupDirectoryAsync(master);
            var full = Path.Combine(backupDirectory, "aegis-copy-only-full.bak");
            var log = Path.Combine(backupDirectory, "aegis-copy-only-log.trn");
            var chainBase = Path.Combine(backupDirectory, "aegis-chain-base.bak");

            await TimeAsync("create and migrate source", async () =>
            {
                await CreateDatabaseAsync(master, source);
                await new SqlServerExecutionGraphMigrator(Database(server, source)).MigrateAsync();
            });
            var seed = await TimeAsync("seed through AEGIS code", () => SeedAsync(Database(server, source)));
            await TimeAsync("chain-base full backup", () => ExecuteAsync(master,
                $"BACKUP DATABASE [{source}] TO DISK = @Path WITH INIT, CHECKSUM;", ("@Path", chainBase)));
            await TimeAsync("COPY_ONLY full backup", () => ExecuteAsync(master,
                $"BACKUP DATABASE [{source}] TO DISK = @Path WITH COPY_ONLY, INIT, CHECKSUM;", ("@Path", full)));
            var atMark = await TimeAsync("marked transaction", async () =>
            {
                await using var connection = new SqlConnection(Database(server, source));
                await connection.OpenAsync();
                await ExecuteAsync(connection, $"""
                    BEGIN TRANSACTION {MarkName} WITH MARK N'AEGIS restore rehearsal: before the last change';
                    INSERT dbo.AegisRestoreRehearsalMarks (MarkName, MarkedAt) VALUES (N'{MarkName}', SYSUTCDATETIME());
                    COMMIT TRANSACTION {MarkName};
                    """);
                return await FingerprintAsync(Database(server, source));
            });
            var late = await TimeAsync("last change after the mark", () => LastChangeAsync(Database(server, source), seed));
            await TimeAsync("COPY_ONLY log backup", () => ExecuteAsync(master,
                $"BACKUP LOG [{source}] TO DISK = @Path WITH COPY_ONLY, INIT, CHECKSUM;", ("@Path", log)));
            var atEnd = await TimeAsync("fingerprint source", () => FingerprintAsync(Database(server, source)));
            var sourceSchema = await SchemaAsync(Database(server, source));

            await CheckAsync("backup.verifyonly", async () =>
            {
                await ExecuteAsync(master, "RESTORE VERIFYONLY FROM DISK = @Path WITH CHECKSUM;", ("@Path", full));
                await ExecuteAsync(master, "RESTORE VERIFYONLY FROM DISK = @Path WITH CHECKSUM;", ("@Path", log));
                return $"full {new FileInfo(full).Length:N0} bytes, log {new FileInfo(log).Length:N0} bytes";
            });
            await CheckAsync("restore.full-and-log", () => RestoreAsync(master, restored, full, log, null));
            await CheckAsync("restore.point-in-time-to-mark", () => RestoreAsync(master, pointInTime, full, log, MarkName));
            await CheckAsync("restore.checkdb", async () =>
            {
                await ExecuteAsync(master, $"DBCC CHECKDB ([{restored}]) WITH NO_INFOMSGS, ALL_ERRORMSGS;");
                await ExecuteAsync(master, $"DBCC CHECKDB ([{pointInTime}]) WITH NO_INFOMSGS, ALL_ERRORMSGS;");
                return "no consistency errors";
            });
            await CheckAsync("schema.identical-and-migrations-current", async () =>
            {
                Assert.Equal(sourceSchema, await SchemaAsync(Database(server, restored)));
                Assert.Equal(sourceSchema, await SchemaAsync(Database(server, pointInTime)));
                foreach (var database in new[] { source, restored, pointInTime })
                {
                    Assert.Equal(SqlServerExecutionGraphMigrator.ExpectedMigrationIds, await MigrationsAsync(Database(server, database)));
                }
                return $"{SqlServerExecutionGraphMigrator.ExpectedMigrationIds.Count} migrations, schema SHA-256 {sourceSchema[..16]}";
            });
            await CheckAsync("data.rows-and-hashes-identical", async () =>
            {
                var actual = await FingerprintAsync(Database(server, restored));
                AssertSameFingerprint(atEnd, actual);
                return $"{actual.Count} tables, {actual.Values.Sum(item => item.Rows)} rows";
            });
            await CheckAsync("audit.chain-verifies", () => AuditAsync(Database(server, source), Database(server, restored), seed, late));
            await CheckAsync("encryption.responses-and-key-metadata", () => ResponsesAsync(Database(server, restored), seed));
            await CheckAsync("encryption.history-and-session-decrypt", () => HistoryAsync(Database(server, restored), seed));
            await CheckAsync("catalogue.assets-runs-and-stale-state", () => CatalogueAsync(Database(server, restored), seed));
            await CheckAsync("recovery.queue-after-restore", () => QueueAsync(Database(server, restored), seed, late));
            await CheckAsync("recovery.restored-dispatch-becomes-uncertain", () => ExpiredDispatchAsync(Database(server, restored), seed));
            await CheckAsync("outbox.published-not-republished-pending-once", () => OutboxAsync(Database(server, restored), seed));
            await CheckAsync("point-in-time.earlier-state", async () =>
            {
                var connection = Database(server, pointInTime);
                AssertSameFingerprint(atMark, await FingerprintAsync(connection));
                Assert.Null(await new SqlServerGoalWorkStore(connection).GetAsync(_tenant, late.WorkId));
                Assert.Equal(1, await ScalarAsync<int>(connection,
                    $"SELECT COUNT(*) FROM dbo.AegisRestoreRehearsalMarks WHERE MarkName = N'{MarkName}';"));
                var published = await PublishAllAsync(connection);
                Assert.Equal(new[] { seed.Outbox[3], seed.Outbox[4] }, published);
                return "matches the fingerprint taken at the mark; late goal absent; late acknowledgement not applied";
            });
        }
        finally
        {
            var cleanup = Stopwatch.StartNew();
            await CleanupAsync(server, backupDirectory);
            _timings.Add(("cleanup", cleanup.ElapsedMilliseconds));
            _timings.Add(("total", total.ElapsedMilliseconds));
            await ReportAsync(server.DataSource);
        }

        Assert.All(_checks, check => Assert.True(check.Passed, $"{check.Name}: {check.Detail}"));
        Assert.Equal(15, _checks.Count);
    }

    private async Task<Seed> SeedAsync(string connectionString)
    {
        var store = new SqlServerGoalWorkStore(connectionString);
        var graph = new SqlServerExecutionGraph(connectionString);
        var ledger = new SqlServerProviderExecutionLedger(connectionString);
        var responsesK1 = new GoalResponseProtector(ResponseConfiguration(current: false));

        var completed = await ClaimSubmittedAsync(store, "Summarise the quarterly report", TimeSpan.FromMinutes(2));
        await graph.AddNodeAsync(new ExecutionNode(_tenant, GoalSubmissionService.StableId(_tenant, completed.OperationId,
            "goal-agent"), ExecutionNodeType.Agent, "goal-worker", DateTimeOffset.UtcNow));
        Assert.True(await store.MarkDispatchStartedAsync(completed.WorkId, completed.LeaseToken!.Value));
        var call = Assert.IsType<ProviderExecutionClaim>(await ledger.ClaimAsync(
            Key(completed), completed.ContentSha256, false, completed.LeaseToken));
        Assert.True(await ledger.MarkStartedAsync(call));
        Assert.True(await ledger.FinishAsync(call, ProviderExecutionOutcome.Completed, Sha(ResponseText)));
        Assert.True(await store.CompleteAsync(completed.WorkId, completed.LeaseToken.Value, Sha(ResponseText),
            responsesK1.Protect(_tenant, completed.ExecutionId, completed.WorkId, ResponseText), Provider, Model));

        var dispatching = await ClaimSubmittedAsync(store, "Draft the board pack", LiveLease);
        await StartProviderCallAsync(store, ledger, dispatching, canReconcile: false);
        var uncertain = await ClaimSubmittedAsync(store, "Reconcile the ledger", ShortLease);
        await StartProviderCallAsync(store, ledger, uncertain, canReconcile: false);
        var reconcile = await ClaimSubmittedAsync(store, "Check the stored completion", ShortLease);
        await StartProviderCallAsync(store, ledger, reconcile, canReconcile: true);
        // Let both short leases expire in real time; the next polls apply the normal expiry rules.
        await Task.Delay(ShortLease + TimeSpan.FromSeconds(2));
        Assert.Null(await store.ClaimNextAsync("rehearsal-recovery", ShortLease));
        Assert.Null(await store.ClaimNextAsync("rehearsal-recovery", ShortLease));
        Assert.Equal(GoalWorkStatus.Uncertain, (await store.GetAsync(_tenant, uncertain.WorkId))!.Status);
        var parked = (await store.GetAsync(_tenant, reconcile.WorkId))!;
        Assert.Equal((GoalWorkStatus.Pending, true, "ReconciliationPending"),
            (parked.Status, parked.ProviderRecoveryOnly, parked.LastErrorCode));
        var pending = await store.SubmitAsync(Submission("Prepare the monthly summary"));

        var standalone = new List<ProviderOperationKey>();
        var operations = new SqlServerProviderOperations(connectionString);
        foreach (var outcome in new[] { ProviderExecutionOutcome.Completed, ProviderExecutionOutcome.Rejected,
                     ProviderExecutionOutcome.Uncertain })
        {
            var key = new ProviderOperationKey(_tenant, Guid.NewGuid(), Guid.NewGuid());
            var claim = Assert.IsType<ProviderExecutionClaim>(await ledger.ClaimAsync(key, Sha($"request {outcome}"), false, null));
            Assert.True(await ledger.MarkStartedAsync(claim));
            Assert.True(await ledger.FinishAsync(claim, outcome,
                outcome == ProviderExecutionOutcome.Completed ? Sha("standalone output") : null));
            if (outcome == ProviderExecutionOutcome.Uncertain)
            {
                Assert.Equal(ProviderResolutionResult.Recorded, await operations.ResolveAsync(key,
                    ProviderOperatorDisposition.Abandoned, Sha("operator evidence"), "rehearsal-operator", default));
            }
            standalone.Add(key);
        }

        for (var index = 1; index <= 5; index++)
        {
            await graph.AddNodeAsync(ExecutionNode.Create(_outboxTenant, ExecutionNodeType.Goal, $"outbox message {index}"));
        }
        var outboxIds = await OutboxIdsAsync(connectionString, _outboxTenant);
        Assert.Equal(5, outboxIds.Count);
        var outbox = new SqlServerGraphOutboxStore(connectionString);
        var published = Assert.IsType<GraphOutboxClaim>(await outbox.ClaimAsync(_outboxTenant, "rehearsal-publisher", TimeSpan.FromMinutes(1)));
        Assert.Equal(outboxIds[0], published.Message.OutboxId);
        Assert.True(await outbox.AcknowledgeAsync(_outboxTenant, published.Message.OutboxId, published.LeaseToken));
        var failing = new SqlServerGraphOutboxStore(connectionString, maximumAttempts: 1);
        var dead = Assert.IsType<GraphOutboxClaim>(await failing.ClaimAsync(_outboxTenant, "rehearsal-publisher", TimeSpan.FromMinutes(1)));
        Assert.Equal(outboxIds[1], dead.Message.OutboxId);
        Assert.True(await failing.RetryAsync(_outboxTenant, dead.Message.OutboxId, dead.LeaseToken, TimeSpan.Zero));
        var inFlight = Assert.IsType<GraphOutboxClaim>(await outbox.ClaimAsync(_outboxTenant, "rehearsal-publisher", LiveLease));
        Assert.Equal(outboxIds[2], inFlight.Message.OutboxId);

        var catalogue = await SeedCatalogueAsync(connectionString);

        var historyConversation = Guid.NewGuid();
        var sessionConversation = Guid.NewGuid();
        var historyExecution = Guid.NewGuid();
        var bindings = new[]
        {
            Binding(historyConversation, historyExecution, 1, ConversationHistoryRole.User),
            Binding(historyConversation, historyExecution, 2, ConversationHistoryRole.Assistant)
        };
        var historyProtector = new ConversationHistoryProtector(HistoryConfiguration());
        var history = new ConversationHistoryState
        {
            TenantId = _tenant, ConversationId = historyConversation, ExecutionId = historyExecution, Version = 1,
            HighestClassification = DataClassification.Internal, LastSequence = 2,
            Turns = bindings.Select(binding =>
            {
                var text = binding.Role == ConversationHistoryRole.User ? UserTurn : AssistantTurn;
                return new StoredConversationHistoryTurn(binding.TurnId, binding.Sequence, binding.Role,
                    binding.Classification, binding.ProviderId, binding.ModelId, binding.OperationId,
                    binding.AttemptOperationId, binding.RecordedAt, text.Length, historyProtector.Protect(binding, text));
            }).ToList()
        };
        var observed = DateTimeOffset.UtcNow;
        var protectedSession = new AgentSessionStateProtector(SessionConfiguration())
            .Protect(_tenant, sessionConversation, historyExecution, "rehearsal-agent", 1, SessionSnapshot);
        var session = new ConversationState
        {
            TenantId = _tenant, ConversationId = sessionConversation, ExecutionId = historyExecution, Version = 1,
            AgentSessions = new()
            {
                ["rehearsal-agent"] = new(_tenant, sessionConversation, historyExecution, "rehearsal-agent", 1,
                    protectedSession, observed)
            }
        };
        using (var silo = await StartStorageSiloAsync(connectionString))
        {
            var storage = silo.Services.GetRequiredKeyedService<IGrainStorage>("AegisRuntime");
            await storage.WriteStateAsync("conversationHistory", HistoryGrain(historyConversation),
                new GrainState<ConversationHistoryState>(history));
            await storage.WriteStateAsync("conversation", SessionGrain(sessionConversation),
                new GrainState<ConversationState>(session));

            // Rotate the response key offline: re-encrypt under k2, then retire k1 (key metadata in migration 013).
            var maintenance = new SqlServerKeyMaintenance(connectionString, ResponseConfiguration(current: true),
                silo.Services.GetRequiredService<IGrainStorageSerializer>());
            Assert.Equal(1, (await maintenance.RunAsync("migrate", "responses", null, 0, 20)).Rewritten);
            Assert.Equal(0, (await maintenance.RunAsync("retire", "responses", "rehearsal-responses-k1", 0, 1)).References);
            await silo.StopAsync();
        }

        await ExecuteAsync(connectionString, """
            CREATE TABLE dbo.AegisRestoreRehearsalMarks
            (
                MarkName nvarchar(64) NOT NULL CONSTRAINT PK_AegisRestoreRehearsalMarks PRIMARY KEY,
                MarkedAt datetimeoffset(7) NOT NULL
            );
            """);
        return new(completed, dispatching, uncertain, reconcile, pending, standalone, outboxIds, inFlight.Message,
            catalogue, bindings, sessionConversation, historyExecution);
    }

    private async Task<CatalogueSeed> SeedCatalogueAsync(string connectionString)
    {
        var source = new DataSourceReference("sqlserver", "rehearsal", DataSourceKind.SqlServer);
        var store = new SqlServerDataCatalogue(connectionString);
        var authority = Guid.NewGuid();
        var orders = SqlServerDataCatalogueTests.Asset(_catalogueTenant, source, Guid.NewGuid(), "Orders", null);
        var customers = SqlServerDataCatalogueTests.Asset(_catalogueTenant, source, Guid.NewGuid(), "Customers", null);
        DataConnectorDiscoveryResult result = new(source, DataDiscoveryStatus.Complete, [orders, customers], authorityId: authority);
        var connector = new SqlServerDataCatalogueTests.RunConnector((_, _) =>
            ValueTask.FromResult(new DataConnectorDiscoveryBatch([result])));
        var (service, execution) = await SqlServerDataCatalogueTests.DiscoveryManagerAsync(_catalogueTenant, [source], store,
            new SqlServerAuditEventStore(connectionString), connector);
        var scope = new DataAccessScope(_catalogueTenant, SqlServerDataCatalogueTests.SubjectId);
        var first = await SqlServerDataCatalogueTests.ExecuteRunAsync(service, scope, source);
        Assert.Equal((DataDiscoveryRunStatus.Complete, 2), (first.Status, first.SeenAssets));
        var cancelled = Guid.NewGuid();
        await service.StartAsync(scope, source, cancelled);
        Assert.Equal(DataDiscoveryRunStatus.Cancelled, (await service.CancelAsync(scope, source, cancelled)).Status);
        result = new(source, DataDiscoveryStatus.Complete, [orders], authorityId: authority);
        var second = await SqlServerDataCatalogueTests.ExecuteRunAsync(service, scope, source);
        Assert.Equal((DataDiscoveryRunStatus.Complete, 1), (second.Status, second.StaledAssets));
        var derived = SqlServerDataCatalogueTests.Asset(_catalogueTenant, source, Guid.NewGuid(), "Order totals", orders.Id);
        await store.UpsertAssetAsync(SqlServerDataCatalogueTests.Context(_catalogueTenant, execution), derived, null);
        return new(source, execution, orders.Id, customers.Id, derived.Id, second.RunId, connector);
    }

    private async Task<GoalWorkItem> LastChangeAsync(string connectionString, Seed seed)
    {
        var store = new SqlServerGoalWorkStore(connectionString);
        var late = await store.SubmitAsync(Submission("Submitted after the mark"));
        var outbox = new SqlServerGraphOutboxStore(connectionString);
        var claim = Assert.IsType<GraphOutboxClaim>(await outbox.ClaimAsync(_outboxTenant, "rehearsal-publisher", TimeSpan.FromMinutes(1)));
        Assert.Equal(seed.Outbox[3], claim.Message.OutboxId);
        Assert.True(await outbox.AcknowledgeAsync(_outboxTenant, claim.Message.OutboxId, claim.LeaseToken));
        return late;
    }

    private async Task<string> AuditAsync(string source, string restored, Seed seed, GoalWorkItem late)
    {
        var executions = new[] { seed.Completed, seed.Dispatching, seed.Uncertain, seed.Reconcile, seed.Pending, late }
            .Select(work => (work.TenantId, work.ExecutionId, Required: true))
            .Append((_catalogueTenant, seed.Catalogue.Execution, Required: true))
            // Standalone ledger rows carry audit only when an operator resolves them.
            .Concat(seed.Standalone.Select(key => (key.TenantId, key.ExecutionId, Required: false)))
            .ToArray();
        var original = new ExecutionReplayService(new SqlServerAuditEventStore(source));
        var copy = new ExecutionReplayService(new SqlServerAuditEventStore(restored));
        var events = 0;
        foreach (var (tenant, execution, required) in executions)
        {
            var expected = await original.ReplayAsync(tenant, execution);
            var actual = await copy.ReplayAsync(tenant, execution);
            Assert.True(expected.IntegrityVerified || expected.Events.Count == 0);
            Assert.True(actual.IntegrityVerified || actual.Events.Count == 0, string.Join("; ", actual.Diagnostics.Select(item => item.Code)));
            Assert.True(!required || actual.Events.Count > 0, $"No audit events for execution {execution:D}.");
            Assert.Equal(expected.Events.Select(item => (item.EventId, item.SequenceNumber, item.EventHash)),
                actual.Events.Select(item => (item.EventId, item.SequenceNumber, item.EventHash)));
            events += actual.Events.Count;
        }
        return $"{executions.Length} execution chains, {events} events, hashes identical";
    }

    private async Task<string> ResponsesAsync(string connectionString, Seed seed)
    {
        var stored = await new SqlServerGoalWorkStore(connectionString)
            .GetResponseAsync(_tenant, seed.Completed.ExecutionId, Subject);
        Assert.NotNull(stored);
        Assert.Equal("rehearsal-responses-k2", stored!.Response.KeyId);
        var activeOnly = new GoalResponseProtector(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Aegis:GoalResponses:KeyId"] = "rehearsal-responses-k2",
                ["Aegis:GoalResponses:Key"] = _responseKey2
            }).Build());
        var text = activeOnly.Unprotect(_tenant, seed.Completed.ExecutionId, stored.WorkId, stored.Response);
        Assert.Equal(ResponseText, text);
        Assert.Equal(Sha(text), stored.ResponseSha256);
        Assert.Equal(1, await ScalarAsync<int>(connectionString, """
            SELECT COUNT(*) FROM dbo.AegisRetiredEncryptionKeys
            WHERE StoreName = 'responses' AND KeyId = 'rehearsal-responses-k1';
            """));
        return "response decrypts with the restored key reference k2 only; k1 retirement record restored";
    }

    private async Task<string> HistoryAsync(string connectionString, Seed seed)
    {
        using var silo = await StartStorageSiloAsync(connectionString);
        var storage = silo.Services.GetRequiredKeyedService<IGrainStorage>("AegisRuntime");
        var history = new GrainState<ConversationHistoryState>(new());
        await storage.ReadStateAsync("conversationHistory", HistoryGrain(seed.History[0].ConversationId), history);
        Assert.True(history.RecordExists);
        Assert.NotNull(history.State);
        var protector = new ConversationHistoryProtector(HistoryConfiguration());
        Assert.Equal(2, history.State.Turns.Count);
        foreach (var (turn, binding) in history.State.Turns.Zip(seed.History))
        {
            Assert.Equal(binding.TurnId, turn.TurnId);
            var text = protector.Unprotect(binding, turn.ProtectedText, out var keyId);
            Assert.Equal("rehearsal-history-k1", keyId);
            Assert.Equal(binding.Role == ConversationHistoryRole.User ? UserTurn : AssistantTurn, text);
            Assert.DoesNotContain(text, turn.ProtectedText, StringComparison.Ordinal);
        }
        var session = new GrainState<ConversationState>(new());
        await storage.ReadStateAsync("conversation", SessionGrain(seed.SessionConversation), session);
        Assert.True(session.RecordExists);
        Assert.NotNull(session.State);
        Assert.Equal(SessionSnapshot, new AgentSessionStateProtector(SessionConfiguration())
            .Unprotect(session.State.AgentSessions["rehearsal-agent"], out var sessionKey));
        Assert.Equal("rehearsal-session-k1", sessionKey);
        await silo.StopAsync();
        return "2 history turns and 1 agent session decrypt with the same key identifiers";
    }

    private async Task<string> CatalogueAsync(string connectionString, Seed seed)
    {
        var catalogue = seed.Catalogue;
        var store = new SqlServerDataCatalogue(connectionString);
        var assets = await store.GetAssetsAsync(_catalogueTenant, [catalogue.Orders, catalogue.Customers, catalogue.Derived]);
        Assert.Equal(new[] { catalogue.Orders, catalogue.Derived }.Order().ToArray(), assets.Select(asset => asset.Id).Order().ToArray());
        var (service, _) = await SqlServerDataCatalogueTests.DiscoveryManagerAsync(_catalogueTenant, [catalogue.Source], store,
            new SqlServerAuditEventStore(connectionString), catalogue.Connector);
        var stale = Assert.Single((await service.ListStaleAsync(
            new DataAccessScope(_catalogueTenant, SqlServerDataCatalogueTests.SubjectId), catalogue.Source)).Items);
        Assert.Equal((catalogue.Customers, catalogue.StalingRun), (stale.AssetId, stale.StaleSinceRunId));
        Assert.Equal(3, await ScalarAsync<int>(connectionString,
            $"SELECT COUNT(*) FROM dbo.DataDiscoveryRuns WHERE TenantId = '{_catalogueTenant:D}';"));
        return "active assets, lineage asset, stale asset and 3 discovery runs restored";
    }

    private async Task<string> QueueAsync(string connectionString, Seed seed, GoalWorkItem late)
    {
        var store = new SqlServerGoalWorkStore(connectionString);
        var ledger = new SqlServerProviderExecutionLedger(connectionString);
        var restoredDispatch = (await store.GetAsync(_tenant, seed.Dispatching.WorkId))!;
        Assert.Equal((GoalWorkStatus.Dispatching, seed.Dispatching.LeaseToken), (restoredDispatch.Status, restoredDispatch.LeaseToken));
        Assert.Equal(GoalWorkStatus.Uncertain, (await store.GetAsync(_tenant, seed.Uncertain.WorkId))!.Status);
        Assert.Equal(GoalWorkStatus.Completed, (await store.GetAsync(_tenant, seed.Completed.WorkId))!.Status);

        var expected = new HashSet<Guid> { seed.Reconcile.WorkId, seed.Pending.WorkId, late.WorkId };
        var claimed = new HashSet<Guid>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        while (!claimed.SetEquals(expected))
        {
            var work = await store.ClaimNextAsync("restored-worker", TimeSpan.FromMinutes(2), deadline.Token);
            if (work is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), deadline.Token);
                continue;
            }
            Assert.Contains(work.WorkId, expected);
            Assert.True(claimed.Add(work.WorkId), "Restored work was claimed twice.");
            Assert.Equal(work.WorkId == seed.Reconcile.WorkId, work.ProviderRecoveryOnly);
            if (work.WorkId != seed.Reconcile.WorkId)
            {
                continue;
            }

            Assert.True(await store.MarkDispatchStartedAsync(work.WorkId, work.LeaseToken!.Value));
            var lookup = Assert.IsType<ProviderExecutionClaim>(
                await ledger.ClaimAsync(Key(work), work.ContentSha256, true, work.LeaseToken));
            Assert.True(lookup.ReconciliationOnly, "Restored reconciliation work must be lookup-only.");
            Assert.True(await ledger.MarkStartedAsync(lookup));
            Assert.True(await ledger.FinishAsync(lookup, ProviderExecutionOutcome.Uncertain, null));
            Assert.True(await store.FailAsync(work.WorkId, work.LeaseToken.Value, "LookupFailed", true));
            Assert.Equal(GoalWorkStatus.Uncertain, (await store.GetAsync(_tenant, work.WorkId))!.Status);
        }
        Assert.Null(await store.ClaimNextAsync("restored-worker", TimeSpan.FromMinutes(2)));
        Assert.Equal(GoalWorkStatus.Dispatching, (await store.GetAsync(_tenant, seed.Dispatching.WorkId))!.Status);
        Assert.Equal(GoalWorkStatus.Uncertain, (await store.GetAsync(_tenant, seed.Uncertain.WorkId))!.Status);
        Assert.Equal("Uncertain", await LedgerStatusAsync(connectionString, Key(seed.Uncertain)));
        Assert.Equal("Uncertain", (await new SqlServerProviderOperations(connectionString)
            .InspectAsync(Key(seed.Uncertain), default))!.State);
        return "pending and late work claimed once each; reconciliation was lookup-only; live Dispatching and Uncertain untouched";
    }

    private async Task<string> ExpiredDispatchAsync(string connectionString, Seed seed)
    {
        var store = new SqlServerGoalWorkStore(connectionString);
        var ledger = new SqlServerProviderExecutionLedger(connectionString);
        var key = Key(seed.Dispatching);
        Assert.Equal("Dispatching", await LedgerStatusAsync(connectionString, key));
        Assert.Null(await ledger.ClaimAsync(key, seed.Dispatching.ContentSha256, false, seed.Dispatching.LeaseToken));
        // Simulate the restored ten-minute lease elapsing rather than waiting for it.
        await ExecuteAsync(connectionString, """
            UPDATE dbo.ExecutionWorkItems SET LeaseUntil = DATEADD(SECOND, -1, SYSUTCDATETIME())
            WHERE WorkId = @WorkId AND LeaseToken = @LeaseToken AND Status = 'Dispatching';
            """, ("@WorkId", seed.Dispatching.WorkId), ("@LeaseToken", seed.Dispatching.LeaseToken!.Value));
        Assert.Null(await store.ClaimNextAsync("restored-worker", TimeSpan.FromMinutes(2)));
        var recovered = (await store.GetAsync(_tenant, seed.Dispatching.WorkId))!;
        Assert.Equal((GoalWorkStatus.Uncertain, "LeaseExpiredAfterDispatchStart"), (recovered.Status, recovered.LastErrorCode));
        Assert.Equal("Uncertain", await LedgerStatusAsync(connectionString, key));
        Assert.Null(await ledger.ClaimAsync(key, seed.Dispatching.ContentSha256, false, seed.Dispatching.LeaseToken));
        Assert.Null(await ledger.ClaimAsync(key, seed.Dispatching.ContentSha256, true, null));
        Assert.False(await store.MarkDispatchStartedAsync(seed.Dispatching.WorkId, seed.Dispatching.LeaseToken.Value));
        Assert.False(await store.CompleteAsync(seed.Dispatching.WorkId, seed.Dispatching.LeaseToken.Value, Sha(ResponseText),
            new ProtectedGoalResponse("rehearsal-responses-k2", "AAAAAAAAAAAAAAAA", "", "AAAAAAAAAAAAAAAAAAAAAA=="), Provider, Model));
        Assert.Null(await store.ClaimNextAsync("restored-worker", TimeSpan.FromMinutes(2)));
        Assert.Equal("Uncertain", (await new SqlServerProviderOperations(connectionString).InspectAsync(key, default))!.State);
        return "parked as Uncertain (LeaseExpiredAfterDispatchStart); no provider claim, stale token fenced";
    }

    private async Task<string> OutboxAsync(string connectionString, Seed seed)
    {
        Assert.Equal(new[] { seed.Outbox[4] }, await PublishAllAsync(connectionString));
        Assert.Empty(await PublishAllAsync(connectionString));
        var dead = Assert.Single(await new SqlServerGraphOutboxOperations(connectionString).ListAsync(_outboxTenant, 10, default));
        Assert.Equal(seed.Outbox[1], dead.OutboxId);
        // A message claimed but unacknowledged at backup time is redelivered with the same identity once its lease expires.
        await ExecuteAsync(connectionString, """
            UPDATE dbo.ExecutionGraphOutbox SET LeaseUntil = DATEADD(SECOND, -1, SYSUTCDATETIME()) WHERE OutboxId = @Id;
            """, ("@Id", seed.InFlight.OutboxId));
        var store = new SqlServerGraphOutboxStore(connectionString, expiryRetrySeconds: 0);
        var redelivered = Assert.IsType<GraphOutboxClaim>(await store.ClaimAsync(_outboxTenant, "restored-publisher", TimeSpan.FromMinutes(1)));
        Assert.Equal(seed.InFlight, redelivered.Message);
        Assert.True(await store.AcknowledgeAsync(_outboxTenant, redelivered.Message.OutboxId, redelivered.LeaseToken));
        Assert.Empty(await PublishAllAsync(connectionString));
        return "1 pending published once; 2 acknowledged not republished; dead letter kept; in-flight message redelivered with its OutboxId";
    }

    private async Task<List<Guid>> PublishAllAsync(string connectionString)
    {
        var store = new SqlServerGraphOutboxStore(connectionString);
        var published = new List<Guid>();
        while (await store.ClaimAsync(_outboxTenant, "restored-publisher", TimeSpan.FromMinutes(1)) is { } claim)
        {
            Assert.True(await store.AcknowledgeAsync(_outboxTenant, claim.Message.OutboxId, claim.LeaseToken));
            published.Add(claim.Message.OutboxId);
        }
        return published;
    }

    private async Task<GoalWorkItem> ClaimSubmittedAsync(SqlServerGoalWorkStore store, string goal, TimeSpan lease)
    {
        var submitted = await store.SubmitAsync(Submission(goal));
        var claimed = Assert.IsType<GoalWorkItem>(await store.ClaimNextAsync("rehearsal-seed", lease));
        Assert.Equal(submitted.WorkId, claimed.WorkId);
        return claimed;
    }

    private static async Task StartProviderCallAsync(
        SqlServerGoalWorkStore store, SqlServerProviderExecutionLedger ledger, GoalWorkItem work, bool canReconcile)
    {
        Assert.True(await store.MarkDispatchStartedAsync(work.WorkId, work.LeaseToken!.Value));
        var claim = Assert.IsType<ProviderExecutionClaim>(
            await ledger.ClaimAsync(Key(work), work.ContentSha256, canReconcile, work.LeaseToken));
        Assert.True(await ledger.MarkStartedAsync(claim));
    }

    private GoalSubmissionRecord Submission(string goal)
    {
        var operation = Guid.NewGuid();
        return new(_tenant, operation, operation,
            GoalSubmissionService.StableId(_tenant, operation, "goal"),
            GoalSubmissionService.StableId(_tenant, operation, "goal-task"),
            Subject, Subject, goal, Sha(goal), DateTimeOffset.UtcNow);
    }

    private ConversationHistoryTurnBinding Binding(Guid conversation, Guid execution, long sequence, ConversationHistoryRole role)
    {
        var operation = Guid.NewGuid();
        return new(_tenant, conversation, execution, Guid.NewGuid(), sequence, role, DataClassification.Internal,
            Provider, Model, operation, operation, DateTimeOffset.UtcNow);
    }

    private GrainId HistoryGrain(Guid conversation) =>
        GrainId.Create("conversationhistory", RuntimeGrainKey.Create(_tenant, conversation));

    private GrainId SessionGrain(Guid conversation) =>
        GrainId.Create("conversation", RuntimeGrainKey.Create(_tenant, conversation));

    private IConfiguration ResponseConfiguration(bool current) =>
        new ConfigurationBuilder().AddInMemoryCollection(current
            ? new Dictionary<string, string?>
            {
                ["Aegis:GoalResponses:KeyId"] = "rehearsal-responses-k2",
                ["Aegis:GoalResponses:Key"] = _responseKey2,
                ["Aegis:GoalResponses:PreviousKeys:0:KeyId"] = "rehearsal-responses-k1",
                ["Aegis:GoalResponses:PreviousKeys:0:Key"] = _responseKey1
            }
            : new Dictionary<string, string?>
            {
                ["Aegis:GoalResponses:KeyId"] = "rehearsal-responses-k1",
                ["Aegis:GoalResponses:Key"] = _responseKey1
            }).Build();

    private IConfiguration HistoryConfiguration() => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            [$"{ConversationHistoryProtector.ConfigurationSectionPath}:KeyId"] = "rehearsal-history-k1",
            [$"{ConversationHistoryProtector.ConfigurationSectionPath}:Key"] = _historyKey
        }).Build();

    private IConfiguration SessionConfiguration() => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["Aegis:AgentSessions:KeyId"] = "rehearsal-session-k1",
            ["Aegis:AgentSessions:Key"] = _sessionKey
        }).Build();

    private async Task<IHost> StartStorageSiloAsync(string connectionString)
    {
        var host = new HostBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
            .UseOrleans(silo =>
            {
                silo.UseLocalhostClustering(FreePort(), FreePort(), serviceId: _serviceId,
                    clusterId: $"aegis-rehearsal-{Guid.NewGuid():N}");
                silo.AddAdoNetGrainStorage("AegisRuntime", options =>
                {
                    options.Invariant = "Microsoft.Data.SqlClient";
                    options.ConnectionString = connectionString;
                });
            })
            .Build();
        await host.StartAsync();
        return host;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task<string> CreateBackupDirectoryAsync(SqlConnection master)
    {
        var parent = Environment.GetEnvironmentVariable(DirectoryVariable);
        string? serviceAccount = null;
        if (string.IsNullOrWhiteSpace(parent))
        {
            var machine = await ScalarAsync<string>(master, "SELECT CAST(SERVERPROPERTY('MachineName') AS nvarchar(128));");
            if (!string.Equals(machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"The SQL Server is not on this computer; set {DirectoryVariable} to a folder its service account can write.");
            }
            serviceAccount = await ScalarAsync<string>(master, """
                SELECT TOP (1) service_account FROM sys.dm_server_services WHERE servicename LIKE N'SQL Server (%';
                """);
            parent = Path.GetTempPath();
        }

        var directory = Path.Combine(parent, $"aegis-rehearsal-{_run}");
        Directory.CreateDirectory(directory);
        if (serviceAccount is not null)
        {
            var info = new DirectoryInfo(directory);
            var security = info.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(new NTAccount(serviceAccount), FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(security);
        }
        return directory;
    }

    private async Task CreateDatabaseAsync(SqlConnection master, string name)
    {
        RequireOwned(name);
        if (await ScalarAsync<int>(master, "SELECT CASE WHEN DB_ID(@Name) IS NULL THEN 0 ELSE 1 END;", ("@Name", name)) != 0)
        {
            throw new InvalidOperationException($"Database {name} already exists; the rehearsal never reuses a database.");
        }
        _created.Add(name);
        await ExecuteAsync(master, $"CREATE DATABASE [{name}]; ALTER DATABASE [{name}] SET RECOVERY FULL;");
    }

    private async Task<string> RestoreAsync(SqlConnection master, string name, string full, string log, string? mark)
    {
        RequireOwned(name);
        if (await ScalarAsync<int>(master, "SELECT CASE WHEN DB_ID(@Name) IS NULL THEN 0 ELSE 1 END;", ("@Name", name)) != 0)
        {
            throw new InvalidOperationException($"Database {name} already exists.");
        }
        var data = await ScalarAsync<string>(master, "SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(260));");
        var logPath = await ScalarAsync<string>(master, "SELECT CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(260));");
        var files = new List<(string Logical, string Type)>();
        await using (var list = new SqlCommand("RESTORE FILELISTONLY FROM DISK = @Path;", master))
        {
            list.Parameters.AddWithValue("@Path", full);
            await using var reader = await list.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                files.Add((reader.GetString(reader.GetOrdinal("LogicalName")), reader.GetString(reader.GetOrdinal("Type"))));
            }
        }
        var moves = new List<(string, object)> { ("@Full", full), ("@Log", log) };
        var clauses = new StringBuilder();
        for (var index = 0; index < files.Count; index++)
        {
            var (logical, type) = files[index];
            var physical = type == "L"
                ? Path.Combine(logPath, $"{name}_{index}.ldf")
                : Path.Combine(data, $"{name}_{index}.{(index == 0 ? "mdf" : "ndf")}");
            clauses.Append(CultureInfo.InvariantCulture, $", MOVE @Logical{index} TO @Physical{index}");
            moves.Add(($"@Logical{index}", logical));
            moves.Add(($"@Physical{index}", physical));
        }
        _created.Add(name);
        var watch = Stopwatch.StartNew();
        await ExecuteAsync(master, $"RESTORE DATABASE [{name}] FROM DISK = @Full WITH NORECOVERY, CHECKSUM{clauses};", [.. moves]);
        var stop = mark is null ? "" : $", STOPATMARK = N'{mark}'";
        await ExecuteAsync(master, $"RESTORE LOG [{name}] FROM DISK = @Log WITH RECOVERY, CHECKSUM{stop};", [.. moves]);
        Assert.Equal("ONLINE", await ScalarAsync<string>(master,
            "SELECT state_desc COLLATE DATABASE_DEFAULT FROM sys.databases WHERE name = @Name;", ("@Name", name)));
        return $"{files.Count} files restored {(mark is null ? "to the end of the log" : $"to mark {mark}")} in {watch.ElapsedMilliseconds} ms";
    }

    private async Task CleanupAsync(SqlConnectionStringBuilder server, string? backupDirectory)
    {
        var failures = new List<string>();
        SqlConnection.ClearAllPools();
        try
        {
            await using var master = new SqlConnection(server.ConnectionString);
            await master.OpenAsync();
            foreach (var name in _created.AsEnumerable().Reverse())
            {
                try
                {
                    RequireOwned(name);
                    await ExecuteAsync(master, $"""
                        IF DB_ID(@Name) IS NOT NULL
                        BEGIN
                            IF DATABASEPROPERTYEX(@Name, 'Status') = 'ONLINE'
                                ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                            DROP DATABASE [{name}];
                        END;
                        EXEC msdb.dbo.sp_delete_database_backuphistory @database_name = @Name;
                        """, ("@Name", name));
                    Assert.Equal(0, await ScalarAsync<int>(master,
                        "SELECT CASE WHEN DB_ID(@Name) IS NULL THEN 0 ELSE 1 END;", ("@Name", name)));
                }
                catch (Exception exception)
                {
                    failures.Add($"{name}: {exception.GetType().Name}");
                }
            }
        }
        catch (Exception exception)
        {
            failures.Add($"server: {exception.GetType().Name}");
        }

        if (backupDirectory is not null)
        {
            try
            {
                Directory.Delete(backupDirectory, recursive: true);
            }
            catch (Exception exception)
            {
                failures.Add($"backup folder: {exception.GetType().Name}");
            }
        }

        _checks.Add(("cleanup.databases-dropped-and-backups-deleted", failures.Count == 0, 0,
            failures.Count == 0 ? $"{_created.Count} databases dropped; backup folder deleted" : string.Join("; ", failures)));
    }

    private async Task ReportAsync(string server)
    {
        foreach (var (phase, milliseconds) in _timings)
        {
            output.WriteLine($"timing {phase}: {milliseconds} ms");
        }
        foreach (var check in _checks)
        {
            output.WriteLine($"{(check.Passed ? "PASS" : "FAIL")} {check.Name} ({check.Milliseconds} ms): {check.Detail}");
        }
        if (Environment.GetEnvironmentVariable(ReportVariable) is { Length: > 0 } path)
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
            {
                server,
                run = _run,
                completedAt = DateTimeOffset.UtcNow,
                timings = _timings.Select(item => new { item.Phase, item.Milliseconds }),
                checks = _checks.Select(item => new { item.Name, item.Passed, item.Milliseconds, item.Detail })
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private async Task CheckAsync(string name, Func<Task<string>> check)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var detail = await check();
            _checks.Add((name, true, watch.ElapsedMilliseconds, detail));
        }
        catch (Exception exception)
        {
            _checks.Add((name, false, watch.ElapsedMilliseconds, $"{exception.GetType().Name}: {exception.Message}"));
        }
    }

    private async Task TimeAsync(string phase, Func<Task> action) => await TimeAsync(phase, async () =>
    {
        await action();
        return true;
    });

    private async Task<T> TimeAsync<T>(string phase, Func<Task<T>> action)
    {
        var watch = Stopwatch.StartNew();
        var result = await action();
        _timings.Add((phase, watch.ElapsedMilliseconds));
        return result;
    }

    private static void RequireOwned(string name)
    {
        if (!OwnedDatabase.IsMatch(name))
        {
            throw new InvalidOperationException("The rehearsal only touches databases it created.");
        }
    }

    private static string Database(SqlConnectionStringBuilder server, string name)
    {
        RequireOwned(name);
        return new SqlConnectionStringBuilder(server.ConnectionString) { InitialCatalog = name }.ConnectionString;
    }

    /// <summary>Row count and an order-independent SHA-256 over every row of every user table.</summary>
    private static async Task<Dictionary<string, (long Rows, string Hash)>> FingerprintAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var tables = new List<string>();
        await using (var list = new SqlCommand("""
            SELECT QUOTENAME(s.name) + N'.' + QUOTENAME(t.name)
            FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE t.is_ms_shipped = 0 ORDER BY 1;
            """, connection))
        await using (var reader = await list.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        var result = new Dictionary<string, (long, string)>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            var rows = new List<string>();
            await using var command = new SqlCommand($"SELECT * FROM {table};", connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var row = new StringBuilder();
                for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
                {
                    var value = reader.IsDBNull(ordinal) ? "\u0000" : reader.GetValue(ordinal) switch
                    {
                        byte[] bytes => Convert.ToHexString(bytes),
                        DateTimeOffset offset => offset.ToString("O", CultureInfo.InvariantCulture),
                        DateTime time => time.ToString("O", CultureInfo.InvariantCulture),
                        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                        var other => other.ToString()
                    };
                    row.Append(reader.GetName(ordinal)).Append('=').Append(value!.Length).Append(':').Append(value).Append('\u001f');
                }
                rows.Add(Sha(row.ToString()));
            }
            rows.Sort(StringComparer.Ordinal);
            result[table] = (rows.Count, Sha(string.Join('\n', rows)));
        }
        return result;
    }

    private static void AssertSameFingerprint(
        Dictionary<string, (long Rows, string Hash)> expected, Dictionary<string, (long Rows, string Hash)> actual)
    {
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (table, value) in expected)
        {
            Assert.True(value == actual[table],
                $"{table}: expected {value.Rows} rows {value.Hash[..12]}, restored {actual[table].Rows} rows {actual[table].Hash[..12]}");
        }
    }

    private static async Task<string> SchemaAsync(string connectionString)
    {
        // Values are joined in .NET: catalogue and database collations differ, so SQL concatenation would conflict.
        string[] queries =
        [
            """
            SELECT 'O', s.name, o.name, o.type, OBJECT_NAME(o.parent_object_id), m.definition, cc.definition, dc.definition
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
            LEFT JOIN sys.sql_modules m ON m.object_id = o.object_id
            LEFT JOIN sys.check_constraints cc ON cc.object_id = o.object_id
            LEFT JOIN sys.default_constraints dc ON dc.object_id = o.object_id
            WHERE o.is_ms_shipped = 0;
            """,
            """
            SELECT 'C', OBJECT_SCHEMA_NAME(c.object_id), OBJECT_NAME(c.object_id), c.column_id, c.name, t.name,
                c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity, c.collation_name
            FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
            JOIN sys.objects o ON o.object_id = c.object_id
            WHERE o.is_ms_shipped = 0 AND o.type IN ('U', 'V');
            """,
            """
            SELECT 'I', OBJECT_SCHEMA_NAME(i.object_id), OBJECT_NAME(i.object_id), i.name, i.type_desc, i.is_unique,
                i.filter_definition, COL_NAME(ic.object_id, ic.column_id), ic.key_ordinal, ic.is_included_column
            FROM sys.indexes i JOIN sys.objects o ON o.object_id = i.object_id
            LEFT JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            WHERE o.is_ms_shipped = 0;
            """,
            """
            SELECT 'P', USER_NAME(p.grantee_principal_id), p.permission_name, p.state_desc,
                OBJECT_SCHEMA_NAME(p.major_id), OBJECT_NAME(p.major_id), COL_NAME(p.major_id, p.minor_id)
            FROM sys.database_permissions p WHERE p.class = 1;
            """,
            "SELECT 'R', name, type FROM sys.database_principals WHERE type = 'R' AND is_fixed_role = 0;"
        ];
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var lines = new List<string>();
        foreach (var query in queries)
        {
            await using var command = new SqlCommand(query, connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                lines.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(ordinal =>
                    reader.IsDBNull(ordinal) ? "" : Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture))));
            }
        }
        lines.Sort(StringComparer.Ordinal);
        return Sha(string.Join('\n', lines));
    }
    private static async Task<List<string>> MigrationsAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT MigrationId FROM dbo.AegisSchemaMigrations ORDER BY MigrationId;", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<string>();
        while (await reader.ReadAsync())
        {
            result.Add(reader.GetString(0));
        }
        return result;
    }

    private static async Task<List<Guid>> OutboxIdsAsync(string connectionString, Guid tenant)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT OutboxId FROM dbo.ExecutionGraphOutbox WHERE TenantId = @Tenant ORDER BY OccurredAt, OutboxId;
            """, connection);
        command.Parameters.AddWithValue("@Tenant", tenant);
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<Guid>();
        while (await reader.ReadAsync())
        {
            result.Add(reader.GetGuid(0));
        }
        return result;
    }

    private static Task<string> LedgerStatusAsync(string connectionString, ProviderOperationKey key) =>
        ScalarAsync<string>(connectionString, """
            SELECT Status FROM dbo.ProviderExecutions
            WHERE TenantId = @Tenant AND ExecutionId = @Execution AND OperationId = @Operation;
            """, ("@Tenant", key.TenantId), ("@Execution", key.ExecutionId), ("@Operation", key.OperationId));

    private static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, sql, parameters);
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 600 };
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        return await ScalarAsync<T>(connection, sql, parameters);
    }

    private static async Task<T> ScalarAsync<T>(SqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 600 };
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        return (T)(await command.ExecuteScalarAsync() ?? throw new InvalidOperationException("No scalar result."));
    }

    private static ProviderOperationKey Key(GoalWorkItem work) => new(work.TenantId, work.ExecutionId, work.OperationId);

    private static string Sha(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private sealed record CatalogueSeed(DataSourceReference Source, Guid Execution, Guid Orders, Guid Customers, Guid Derived,
        Guid StalingRun, SqlServerDataCatalogueTests.RunConnector Connector);

    private sealed record Seed(GoalWorkItem Completed, GoalWorkItem Dispatching, GoalWorkItem Uncertain,
        GoalWorkItem Reconcile, GoalWorkItem Pending, IReadOnlyList<ProviderOperationKey> Standalone,
        IReadOnlyList<Guid> Outbox, GraphOutboxMessage InFlight, CatalogueSeed Catalogue,
        IReadOnlyList<ConversationHistoryTurnBinding> History, Guid SessionConversation, Guid HistoryExecution);
}

public sealed class BackupRestoreRehearsalFactAttribute : FactAttribute
{
    public BackupRestoreRehearsalFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SqlServerBackupRestoreRehearsalTests.ConnectionVariable)))
        {
            Skip = $"Opt-in: set {SqlServerBackupRestoreRehearsalTests.ConnectionVariable} to a server-level (master) connection " +
                "whose identity may create, back up, restore and drop databases. Run tools/backup-restore-rehearsal.ps1.";
        }
    }
}
