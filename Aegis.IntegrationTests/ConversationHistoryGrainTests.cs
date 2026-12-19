using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Aegis.Audit;
using Aegis.DataContext;
using Aegis.Governance;
using Aegis.Orleans;
using Aegis.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Hosting;
using Orleans.Storage;
using Orleans.TestingHost;

namespace Aegis.IntegrationTests;

public sealed class ConversationHistoryGrainTests : IAsyncLifetime
{
    private const string UserSecret = "user secret about the harbour project";
    private const string AssistantSecret = "assistant secret about the harbour project";
    private readonly TestCluster _cluster;
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _executionId = Guid.NewGuid();

    public ConversationHistoryGrainTests()
    {
        HistoryTestServices.Reset();
        var builder = new TestClusterBuilder();
        builder.AddSiloBuilderConfigurator<HistorySiloConfigurator>();
        _cluster = builder.Build();
    }

    public Task InitializeAsync() => _cluster.DeployAsync();

    public Task DisposeAsync() => _cluster.DisposeAsync().AsTask();

    [Fact]
    public async Task TurnsAreEncryptedAtRestAndReturnedWithProvenance()
    {
        var conversationId = Guid.NewGuid();
        var store = new GrainConversationHistoryStore(_cluster.GrainFactory);
        var exchange = Exchange(0, UserSecret, AssistantSecret, DataClassification.Confidential);

        var result = await store.AppendAsync(_tenantId, _executionId, conversationId, exchange);
        var snapshot = await store.LoadAsync(_tenantId, _executionId, conversationId);

        Assert.Equal((ConversationHistoryAppendStatus.Appended, 1L), (result.Status, result.Version));
        Assert.True(AuditEventIntegrity.IsHash(result.ExchangeSha256));
        Assert.Equal((_tenantId, conversationId, _executionId, 1L), (snapshot.TenantId, snapshot.ConversationId, snapshot.ExecutionId, snapshot.Version));
        Assert.Equal(DataClassification.Confidential, snapshot.Classification);
        Assert.Equal([UserSecret, AssistantSecret], snapshot.Turns.Select(turn => turn.Text));
        Assert.Equal([ConversationHistoryRole.User, ConversationHistoryRole.Assistant], snapshot.Turns.Select(turn => turn.Role));
        Assert.All(snapshot.Turns, turn =>
        {
            Assert.Equal(("bedrock", "anthropic.example-model-v1:0"), (turn.ProviderId, turn.ModelId));
            Assert.Equal(exchange.OperationId, turn.OperationId);
            Assert.Equal(exchange.AttemptOperationId, turn.AttemptOperationId);
        });
        Assert.Equal([1L, 2L], snapshot.Turns.Select(turn => turn.Sequence));

        var persisted = Assert.Single(HistoryTestServices.Storage!.ReadStates<ConversationHistoryState>("conversationHistory"));
        Assert.All(persisted.Turns, turn =>
        {
            Assert.StartsWith(ConversationHistoryProtector.StorageEnvelopePrefix, turn.ProtectedText, StringComparison.Ordinal);
            Assert.DoesNotContain("harbour", turn.ProtectedText, StringComparison.Ordinal);
        });
        var raw = Assert.Single(HistoryTestServices.Storage!.RawStates("conversationHistory"));
        Assert.DoesNotContain("harbour", Encoding.UTF8.GetString(raw), StringComparison.Ordinal);
        Assert.DoesNotContain("harbour", Encoding.Unicode.GetString(raw), StringComparison.Ordinal);

        var events = await HistoryTestServices.Audit.GetExecutionEventsAsync(_tenantId, _executionId);
        Assert.Equal(
            [AuditEventPhase.Started, AuditEventPhase.Completed],
            events.Where(auditEvent => auditEvent.Name == "ConversationHistoryAppend").Select(auditEvent => auditEvent.Phase));
        Assert.All(events, auditEvent => Assert.DoesNotContain(
            auditEvent.Attributes.Values, value => value.Contains("harbour", StringComparison.Ordinal)));
        Assert.Contains(HistoryTestServices.Authorisations, call => call is (RuntimeEntityKind.Conversation, true));
        Assert.Contains(HistoryTestServices.Authorisations, call => call is (RuntimeEntityKind.Conversation, false));
    }

    [Fact]
    public async Task AppendIsIdempotentOnOperationAndGuardedByVersion()
    {
        var conversationId = Guid.NewGuid();
        var store = new GrainConversationHistoryStore(_cluster.GrainFactory);
        var first = Exchange(0, "first question", "first answer");

        var appended = await store.AppendAsync(_tenantId, _executionId, conversationId, first);
        // A retry of the same operation, even with fresh timestamps, records nothing new.
        var retried = await store.AppendAsync(_tenantId, _executionId, conversationId, first with
        {
            Turns = first.Turns.Select(turn => turn with { RecordedAt = turn.RecordedAt.AddMinutes(1) }).ToArray()
        });
        var conflicting = await store.AppendAsync(_tenantId, _executionId, conversationId, first with
        {
            Turns = [first.Turns[0], first.Turns[1] with { Text = "a different answer" }]
        });
        var stale = await store.AppendAsync(_tenantId, _executionId, conversationId, Exchange(0, "late question", "late answer"));
        var next = await store.AppendAsync(_tenantId, _executionId, conversationId, Exchange(1, "second question", "second answer"));

        Assert.Equal((ConversationHistoryAppendStatus.Appended, 1L), (appended.Status, appended.Version));
        Assert.Equal((ConversationHistoryAppendStatus.AlreadyRecorded, 1L), (retried.Status, retried.Version));
        Assert.Equal(appended.ExchangeSha256, retried.ExchangeSha256);
        Assert.Equal(ConversationHistoryAppendStatus.OperationConflict, conflicting.Status);
        Assert.Equal(ConversationHistoryAppendStatus.VersionConflict, stale.Status);
        Assert.Equal((ConversationHistoryAppendStatus.Appended, 2L), (next.Status, next.Version));
        var snapshot = await store.LoadAsync(_tenantId, _executionId, conversationId);
        Assert.Equal(
            ["first question", "first answer", "second question", "second answer"],
            snapshot.Turns.Select(turn => turn.Text));
        var completed = (await HistoryTestServices.Audit.GetExecutionEventsAsync(_tenantId, _executionId))
            .Where(auditEvent => auditEvent.Name == "ConversationHistoryAppend" && auditEvent.Phase == AuditEventPhase.Completed)
            .ToArray();
        Assert.Equal(["1", "2"], completed.Select(auditEvent => auditEvent.Attributes["historyVersion"]));
    }

    [Fact]
    public async Task TenantAndExecutionIsolationIsEnforced()
    {
        var conversationId = Guid.NewGuid();
        var store = new GrainConversationHistoryStore(_cluster.GrainFactory);
        await store.AppendAsync(_tenantId, _executionId, conversationId, Exchange(0, "question", "answer"));
        var grain = _cluster.GrainFactory.GetGrain<IConversationHistoryGrain>(RuntimeGrainKey.Create(_tenantId, conversationId));

        var otherExecution = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.LoadAsync(_tenantId, Guid.NewGuid(), conversationId).AsTask());
        var otherExecutionAppend = await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendAsync(
            _tenantId, Guid.NewGuid(), conversationId, Exchange(1, "intruder question", "intruder answer")).AsTask());
        var wrongTenant = await Assert.ThrowsAsync<InvalidOperationException>(
            () => grain.GetHistoryAsync(Guid.NewGuid(), _executionId));
        var otherTenantHistory = await store.LoadAsync(Guid.NewGuid(), _executionId, conversationId);

        Assert.Contains("different execution", otherExecution.Message, StringComparison.Ordinal);
        Assert.Contains("different execution", otherExecutionAppend.Message, StringComparison.Ordinal);
        Assert.Contains("tenant-scoped key", wrongTenant.Message, StringComparison.Ordinal);
        Assert.Equal(0, otherTenantHistory.Version);
        Assert.Empty(otherTenantHistory.Turns);
        Assert.Null(otherTenantHistory.Classification);
        Assert.Equal(2, (await store.LoadAsync(_tenantId, _executionId, conversationId)).Turns.Count);
    }

    [Fact]
    public async Task DeniedAuthorisationRecordsNothing()
    {
        var conversationId = Guid.NewGuid();
        var store = new GrainConversationHistoryStore(_cluster.GrainFactory);
        HistoryTestServices.Deny = true;

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => store.AppendAsync(_tenantId, _executionId, conversationId, Exchange(0, "question", "answer")).AsTask());

        HistoryTestServices.Deny = false;
        Assert.Equal(0, (await store.LoadAsync(_tenantId, _executionId, conversationId)).Version);
        Assert.Empty(HistoryTestServices.Storage!.ReadStates<ConversationHistoryState>("conversationHistory"));
    }

    [Theory]
    [InlineData("moved")]
    [InlineData("downgraded")]
    [InlineData("reordered")]
    public async Task TamperedPersistedStateFailsClosed(string tampering)
    {
        var conversationId = Guid.NewGuid();
        var store = new GrainConversationHistoryStore(_cluster.GrainFactory);
        await store.AppendAsync(_tenantId, _executionId, conversationId,
            Exchange(0, UserSecret, AssistantSecret, DataClassification.Confidential));
        var original = Assert.Single(HistoryTestServices.Storage!.ReadStates<ConversationHistoryState>("conversationHistory"));
        var targetConversationId = Guid.NewGuid();
        var turns = original.Turns.ToList();
        switch (tampering)
        {
            case "downgraded":
                turns[0] = turns[0] with { Classification = DataClassification.Public };
                break;
            case "reordered":
                turns[1] = turns[1] with { Role = ConversationHistoryRole.User };
                break;
        }

        HistoryTestServices.Storage!.Forge(RuntimeGrainKey.Create(_tenantId, targetConversationId), new ConversationHistoryState
        {
            TenantId = original.TenantId,
            ConversationId = targetConversationId,
            ExecutionId = original.ExecutionId,
            Version = original.Version,
            HighestClassification = DataClassification.Public,
            LastSequence = original.LastSequence,
            Turns = tampering == "moved" ? original.Turns : turns,
            Operations = original.Operations
        });

        await Assert.ThrowsAnyAsync<CryptographicException>(
            () => store.LoadAsync(_tenantId, _executionId, targetConversationId).AsTask());
    }

    [Fact]
    public async Task EvictionKeepsTheClassificationHighWaterMark()
    {
        var conversationId = Guid.NewGuid();
        var store = new GrainConversationHistoryStore(_cluster.GrainFactory);
        var large = new string('c', (int)(ConversationHistoryGrain.MaximumRetainedCharacters / 2));
        await store.AppendAsync(_tenantId, _executionId, conversationId,
            Exchange(0, large, "confidential answer", DataClassification.Confidential));
        await store.AppendAsync(_tenantId, _executionId, conversationId,
            Exchange(1, large, "public answer", DataClassification.Public));

        var snapshot = await store.LoadAsync(_tenantId, _executionId, conversationId);

        Assert.Equal(2L, snapshot.EvictedTurnCount);
        Assert.Equal(["public answer"], snapshot.Turns.Skip(1).Select(turn => turn.Text));
        Assert.All(snapshot.Turns, turn => Assert.Equal(DataClassification.Public, turn.Classification));
        Assert.Equal(DataClassification.Confidential, snapshot.Classification);
        var window = ConversationHistoryWindow.Select(snapshot, 100);
        Assert.Equal(4L, window.OmittedTurnCount);
        Assert.True(window.History.HasOmissions);
    }

    private static ConversationHistoryExchange Exchange(
        long expectedVersion,
        string user,
        string assistant,
        DataClassification classification = DataClassification.Internal)
    {
        var operationId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        return new ConversationHistoryExchange(
            operationId,
            Guid.NewGuid(),
            expectedVersion,
            [
                new ConversationHistoryAppendTurn(
                    ConversationHistoryRole.User, user, classification, "bedrock", "anthropic.example-model-v1:0", now),
                new ConversationHistoryAppendTurn(
                    ConversationHistoryRole.Assistant, assistant, classification, "bedrock", "anthropic.example-model-v1:0", now.AddSeconds(1))
            ]);
    }

    public sealed class HistorySiloConfigurator : ISiloConfigurator
    {
        public void Configure(ISiloBuilder siloBuilder) =>
            siloBuilder.ConfigureServices(services =>
            {
                services.AddSingleton<IConversationHistoryProtector>(_ =>
                    new ConversationHistoryProtector(ConversationHistoryProtectorTests.Configuration(("history-key-1", 1))));
                services.AddKeyedSingleton<IGrainStorage>("AegisRuntime", (serviceProvider, _) =>
                {
                    // Every silo in the test cluster shares one store, as they would share one database.
                    lock (HistoryTestServices.Sync)
                    {
                        return HistoryTestServices.Storage ??= new HistoryCapturingStorage(
                            serviceProvider.GetRequiredService<IGrainStorageSerializer>());
                    }
                });
                services.AddSingleton<IRuntimeOperationAuthorizer, RecordingAuthorizer>();
                services.AddSingleton<IAuditEventStore>(_ => HistoryTestServices.Audit);
            });
    }

    private static class HistoryTestServices
    {
        public static readonly object Sync = new();
        public static HistoryCapturingStorage? Storage { get; set; }
        public static InMemoryAuditEventStore Audit { get; private set; } = new();
        public static ConcurrentQueue<(RuntimeEntityKind Kind, bool Write)> Authorisations { get; private set; } = new();
        public static volatile bool Deny;

        public static void Reset()
        {
            Storage = null;
            Audit = new InMemoryAuditEventStore();
            Authorisations = new ConcurrentQueue<(RuntimeEntityKind Kind, bool Write)>();
            Deny = false;
        }
    }

    private sealed class RecordingAuthorizer : IRuntimeOperationAuthorizer
    {
        public ValueTask<string> GetRequiredActorIdAsync(
            Guid tenantId, Guid executionId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult("history-test-actor");

        public ValueTask<TResult> ExecuteAsync<TResult>(
            Guid tenantId,
            Guid executionId,
            RuntimeEntityKind entityKind,
            Guid entityId,
            bool write,
            Func<CancellationToken, ValueTask<TResult>> operation,
            CancellationToken cancellationToken = default)
        {
            HistoryTestServices.Authorisations.Enqueue((entityKind, write));
            if (HistoryTestServices.Deny)
            {
                throw new UnauthorizedAccessException("Denied by the test authoriser.");
            }

            return operation(cancellationToken);
        }
    }

    private sealed class HistoryCapturingStorage(IGrainStorageSerializer serializer) : IGrainStorage
    {
        private readonly ConcurrentDictionary<(string StateName, global::Orleans.Runtime.GrainId GrainId), (BinaryData Data, string ETag)> _states = new();
        private readonly ConcurrentDictionary<string, object> _forged = new(StringComparer.Ordinal);

        public IReadOnlyList<T> ReadStates<T>(string stateName)
            where T : class =>
            _states
                .Where(entry => entry.Key.StateName == stateName)
                .Select(entry => serializer.Deserialize<T>(entry.Value.Data)
                    ?? throw new InvalidOperationException("The captured grain state could not be deserialised."))
                .ToArray();

        public IReadOnlyList<byte[]> RawStates(string stateName) =>
            _states.Where(entry => entry.Key.StateName == stateName).Select(entry => entry.Value.Data.ToArray()).ToArray();

        public void Forge(string grainKey, object state) => _forged[grainKey] = state;

        public Task ReadStateAsync<T>(string stateName, global::Orleans.Runtime.GrainId grainId, IGrainState<T> grainState)
        {
            if (_forged.TryGetValue(grainId.Key.ToString()!, out var forged))
            {
                grainState.State = (T)forged;
                grainState.ETag = "forged";
                grainState.RecordExists = true;
            }
            else if (_states.TryGetValue((stateName, grainId), out var stored))
            {
                grainState.State = serializer.Deserialize<T>(stored.Data);
                grainState.ETag = stored.ETag;
                grainState.RecordExists = true;
            }

            return Task.CompletedTask;
        }

        public Task WriteStateAsync<T>(string stateName, global::Orleans.Runtime.GrainId grainId, IGrainState<T> grainState)
        {
            var etag = Guid.NewGuid().ToString("N");
            _states[(stateName, grainId)] = (serializer.Serialize(grainState.State), etag);
            grainState.ETag = etag;
            grainState.RecordExists = true;
            return Task.CompletedTask;
        }

        public Task ClearStateAsync<T>(string stateName, global::Orleans.Runtime.GrainId grainId, IGrainState<T> grainState)
        {
            _states.TryRemove((stateName, grainId), out _);
            grainState.RecordExists = false;
            return Task.CompletedTask;
        }
    }
}

public sealed class ConversationHistoryProtectorTests
{
    [Fact]
    public void PreviousKeysDecryptAfterRotationAndRemovedKeysFailClosed()
    {
        var binding = Binding();
        var original = new ConversationHistoryProtector(Configuration(("history-key-1", 1)));
        var protectedText = original.Protect(binding, "rotated secret");

        var rotated = new ConversationHistoryProtector(Configuration(("history-key-2", 2), ("history-key-1", 1)));
        var withoutPrevious = new ConversationHistoryProtector(Configuration(("history-key-2", 2)));

        Assert.Equal("rotated secret", rotated.Unprotect(binding, protectedText));
        Assert.Contains("\"KeyId\":\"history-key-2\"", rotated.Protect(binding, "new secret"), StringComparison.Ordinal);
        Assert.ThrowsAny<CryptographicException>(() => withoutPrevious.Unprotect(binding, protectedText));
    }

    [Fact]
    public void AssociatedDataBindsEveryIdentityAndProvenanceField()
    {
        var protector = new ConversationHistoryProtector(Configuration(("history-key-1", 1)));
        var binding = Binding();
        var protectedText = protector.Protect(binding, "bound secret");
        ConversationHistoryTurnBinding[] altered =
        [
            binding with { TenantId = Guid.NewGuid() },
            binding with { ConversationId = Guid.NewGuid() },
            binding with { ExecutionId = Guid.NewGuid() },
            binding with { TurnId = Guid.NewGuid() },
            binding with { Sequence = 2 },
            binding with { Role = ConversationHistoryRole.Assistant },
            binding with { Classification = DataClassification.Public },
            binding with { ProviderId = "foundry" },
            binding with { ModelId = "gpt-cloud" },
            binding with { OperationId = Guid.NewGuid() },
            binding with { AttemptOperationId = Guid.NewGuid() },
            binding with { RecordedAt = binding.RecordedAt.AddTicks(1) }
        ];

        Assert.Equal("bound secret", protector.Unprotect(binding, protectedText));
        Assert.DoesNotContain("bound secret", protectedText, StringComparison.Ordinal);
        Assert.All(altered, changed =>
            Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(changed, protectedText)));
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(binding, "plain text"));
    }

    internal static IConfiguration Configuration(params (string KeyId, byte Fill)[] keys)
    {
        var settings = new Dictionary<string, string?>
        {
            [$"{ConversationHistoryProtector.ConfigurationSectionPath}:KeyId"] = keys[0].KeyId,
            [$"{ConversationHistoryProtector.ConfigurationSectionPath}:Key"] = Key(keys[0].Fill)
        };
        for (var index = 1; index < keys.Length; index++)
        {
            settings[$"{ConversationHistoryProtector.ConfigurationSectionPath}:PreviousKeys:{index - 1}:KeyId"] = keys[index].KeyId;
            settings[$"{ConversationHistoryProtector.ConfigurationSectionPath}:PreviousKeys:{index - 1}:Key"] = Key(keys[index].Fill);
        }

        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        static string Key(byte fill) => Convert.ToBase64String(Enumerable.Repeat(fill, 32).ToArray());
    }

    private static ConversationHistoryTurnBinding Binding() =>
        new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            ConversationHistoryRole.User,
            DataClassification.Confidential,
            "laptop",
            "llama-local",
            Guid.NewGuid(),
            Guid.NewGuid(),
            DateTimeOffset.UtcNow);
}
