using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aegis.Audit;
using Aegis.DataContext;
using Aegis.Observability;
using Aegis.Security;
using Microsoft.Extensions.Configuration;
using Orleans;
using Orleans.Runtime;

namespace Aegis.Orleans;

public enum ConversationHistoryRole
{
    User = 1,
    Assistant = 2
}

public enum ConversationHistoryAppendStatus
{
    /// <summary>The exchange was encrypted and persisted as the next history version.</summary>
    Appended = 1,

    /// <summary>The same operation with identical content was already recorded; nothing changed.</summary>
    AlreadyRecorded = 2,

    /// <summary>Another exchange was recorded after the caller loaded the history; nothing changed.</summary>
    VersionConflict = 3,

    /// <summary>The operation identifier was already recorded with different content; nothing changed.</summary>
    OperationConflict = 4
}

/// <summary>A decrypted, provider-neutral conversation turn with its provenance and classification.</summary>
[GenerateSerializer]
public sealed record ConversationHistoryTurn(
    [property: Id(0)] Guid TurnId,
    [property: Id(1)] long Sequence,
    [property: Id(2)] ConversationHistoryRole Role,
    [property: Id(3)] string Text,
    [property: Id(4)] DataClassification Classification,
    [property: Id(5)] string ProviderId,
    [property: Id(6)] string ModelId,
    [property: Id(7)] Guid OperationId,
    [property: Id(8)] Guid AttemptOperationId,
    [property: Id(9)] DateTimeOffset RecordedAt);

/// <param name="Classification">
/// The highest classification of every turn ever recorded in this conversation, including evicted turns, or
/// <see langword="null"/> when nothing has been recorded.
/// </param>
[GenerateSerializer]
public sealed record ConversationHistorySnapshot(
    [property: Id(0)] Guid TenantId,
    [property: Id(1)] Guid ConversationId,
    [property: Id(2)] Guid ExecutionId,
    [property: Id(3)] long Version,
    [property: Id(4)] DataClassification? Classification,
    [property: Id(5)] long EvictedTurnCount,
    [property: Id(6)] IReadOnlyList<ConversationHistoryTurn> Turns);

[GenerateSerializer]
public sealed record ConversationHistoryAppendTurn(
    [property: Id(0)] ConversationHistoryRole Role,
    [property: Id(1)] string Text,
    [property: Id(2)] DataClassification Classification,
    [property: Id(3)] string ProviderId,
    [property: Id(4)] string ModelId,
    [property: Id(5)] DateTimeOffset RecordedAt);

/// <summary>One completed exchange: exactly one user turn followed by the assistant turn that answered it.</summary>
[GenerateSerializer]
public sealed record ConversationHistoryExchange(
    [property: Id(0)] Guid OperationId,
    [property: Id(1)] Guid AttemptOperationId,
    [property: Id(2)] long ExpectedVersion,
    [property: Id(3)] IReadOnlyList<ConversationHistoryAppendTurn> Turns);

[GenerateSerializer]
public sealed record ConversationHistoryAppendResult(
    [property: Id(0)] ConversationHistoryAppendStatus Status,
    [property: Id(1)] long Version,
    [property: Id(2)] string ExchangeSha256);

/// <summary>
/// Provider-neutral, encrypted conversation history keyed by tenant and conversation and bound to one execution.
/// </summary>
public interface IConversationHistoryGrain : IGrainWithStringKey
{
    Task<ConversationHistorySnapshot> GetHistoryAsync(Guid tenantId, Guid executionId);

    Task<ConversationHistoryAppendResult> AppendExchangeAsync(
        Guid tenantId,
        Guid executionId,
        ConversationHistoryExchange exchange);
}

/// <summary>Everything a stored turn's ciphertext is bound to through AES-GCM associated data.</summary>
public sealed record ConversationHistoryTurnBinding(
    Guid TenantId,
    Guid ConversationId,
    Guid ExecutionId,
    Guid TurnId,
    long Sequence,
    ConversationHistoryRole Role,
    DataClassification Classification,
    string ProviderId,
    string ModelId,
    Guid OperationId,
    Guid AttemptOperationId,
    DateTimeOffset RecordedAt);

public interface IConversationHistoryProtector
{
    string Protect(ConversationHistoryTurnBinding binding, string text);

    string Unprotect(ConversationHistoryTurnBinding binding, string protectedText);
}

/// <summary>
/// Encrypts each conversation turn's text with the shared AES-GCM key ring. Associated data binds tenant, conversation,
/// execution, turn identity, sequence, role, classification, operation and provenance, so a ciphertext cannot be moved
/// to another conversation, execution or turn, or have its role or classification altered, without failing closed.
/// </summary>
public sealed class ConversationHistoryProtector : IConversationHistoryProtector
{
    public const string ConfigurationSectionPath = "Aegis:ConversationHistory";
    public const string StorageEnvelopePrefix = "AEGIS-CONVERSATION-HISTORY-V1:";
    private const int MaximumPlaintextCharacters = 4_194_304;
    private const int MaximumPlaintextBytes = MaximumPlaintextCharacters * 3;
    private const int EnvelopeVersion = 1;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly AesGcmKeyRing _keyRing;

    public ConversationHistoryProtector(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(ConfigurationSectionPath);
        var activeKeyId = section["KeyId"]
            ?? throw new InvalidOperationException("A conversation history encryption key identifier is required.");
        var activeKey = section["Key"]
            ?? throw new InvalidOperationException("A base64 conversation history encryption key is required.");
        var previousKeys = section
            .GetSection("PreviousKeys")
            .GetChildren()
            .Select(child => new AesGcmDecryptionKey(
                child["KeyId"]
                ?? throw new InvalidOperationException("A previous conversation history key identifier is required."),
                child["Key"]
                ?? throw new InvalidOperationException("A base64 previous conversation history decryption key is required.")))
            .ToArray();
        _keyRing = new AesGcmKeyRing(activeKeyId, activeKey, previousKeys);
    }

    public string Protect(ConversationHistoryTurnBinding binding, string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumPlaintextCharacters)
        {
            throw new ArgumentException("Conversation turn text is empty or exceeds the supported size.", nameof(text));
        }

        var plaintext = StrictUtf8.GetBytes(text);
        try
        {
            var payload = _keyRing.Protect(plaintext, AssociatedData(binding));
            return StorageEnvelopePrefix + JsonSerializer.Serialize(
                new EncryptedTurnEnvelope(EnvelopeVersion, payload.KeyId, payload.Nonce, payload.Ciphertext, payload.Tag));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public string Unprotect(ConversationHistoryTurnBinding binding, string protectedText) =>
        Unprotect(binding, protectedText, out _);

    public string Unprotect(ConversationHistoryTurnBinding binding, string protectedText, out string keyId)
    {
        if (protectedText is null || !protectedText.StartsWith(StorageEnvelopePrefix, StringComparison.Ordinal))
        {
            throw new CryptographicException("The stored conversation turn is not an encrypted envelope.");
        }

        EncryptedTurnEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<EncryptedTurnEnvelope>(
                protectedText.AsSpan(StorageEnvelopePrefix.Length));
        }
        catch (JsonException exception)
        {
            throw new CryptographicException("The stored conversation turn envelope is invalid.", exception);
        }

        if (envelope is null || envelope.Version != EnvelopeVersion)
        {
            throw new CryptographicException("The stored conversation turn envelope has an unsupported version.");
        }

        keyId = envelope.KeyId;
        var plaintext = _keyRing.Unprotect(
            new AesGcmProtectedPayload(envelope.KeyId, envelope.Nonce, envelope.Ciphertext, envelope.Tag),
            AssociatedData(binding),
            MaximumPlaintextBytes);
        try
        {
            var text = StrictUtf8.GetString(plaintext);
            if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumPlaintextCharacters)
            {
                throw new CryptographicException("The decrypted conversation turn is invalid.");
            }

            return text;
        }
        catch (DecoderFallbackException exception)
        {
            throw new CryptographicException("The decrypted conversation turn is not valid UTF-8.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static byte[] AssociatedData(ConversationHistoryTurnBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (binding.TenantId == Guid.Empty || binding.ConversationId == Guid.Empty ||
            binding.ExecutionId == Guid.Empty || binding.TurnId == Guid.Empty || binding.Sequence <= 0 ||
            !Enum.IsDefined(binding.Role) || !Enum.IsDefined(binding.Classification) ||
            binding.OperationId == Guid.Empty || binding.AttemptOperationId == Guid.Empty ||
            string.IsNullOrWhiteSpace(binding.ProviderId) || binding.ProviderId.Length > 64 ||
            string.IsNullOrWhiteSpace(binding.ModelId) || binding.ModelId.Length > 191 ||
            binding.RecordedAt == default)
        {
            throw new ArgumentException("Conversation turn protection requires a complete, valid binding.", nameof(binding));
        }

        return Encoding.UTF8.GetBytes(string.Create(
            CultureInfo.InvariantCulture,
            $"Aegis.ConversationHistory.v1:{binding.TenantId:N}:{binding.ConversationId:N}:{binding.ExecutionId:N}:" +
            $"{binding.TurnId:N}:{binding.Sequence}:{(int)binding.Role}:{(int)binding.Classification}:" +
            $"{binding.OperationId:N}:{binding.AttemptOperationId:N}:{binding.RecordedAt.UtcTicks}:" +
            $"{binding.ProviderId.Length}:{binding.ProviderId}:{binding.ModelId.Length}:{binding.ModelId}"));
    }

    private sealed record EncryptedTurnEnvelope(int Version, string KeyId, string Nonce, string Ciphertext, string Tag);
}

[GenerateSerializer]
public sealed class ConversationHistoryState
{
    [Id(0)] public Guid TenantId { get; set; }
    [Id(1)] public Guid ConversationId { get; set; }
    [Id(2)] public Guid ExecutionId { get; set; }
    [Id(3)] public long Version { get; set; }
    [Id(4)] public DataClassification HighestClassification { get; set; }
    [Id(5)] public long LastSequence { get; set; }
    [Id(6)] public long EvictedTurnCount { get; set; }
    [Id(7)] public List<StoredConversationHistoryTurn> Turns { get; set; } = [];
    [Id(8)] public List<ConversationHistoryOperationRecord> Operations { get; set; } = [];
}

/// <summary>A persisted turn: metadata in clear (authenticated as associated data) and the text only as ciphertext.</summary>
[GenerateSerializer]
public sealed record StoredConversationHistoryTurn(
    [property: Id(0)] Guid TurnId,
    [property: Id(1)] long Sequence,
    [property: Id(2)] ConversationHistoryRole Role,
    [property: Id(3)] DataClassification Classification,
    [property: Id(4)] string ProviderId,
    [property: Id(5)] string ModelId,
    [property: Id(6)] Guid OperationId,
    [property: Id(7)] Guid AttemptOperationId,
    [property: Id(8)] DateTimeOffset RecordedAt,
    [property: Id(9)] int TextLength,
    [property: Id(10)] string ProtectedText);

[GenerateSerializer]
public sealed record ConversationHistoryOperationRecord(
    [property: Id(0)] Guid OperationId,
    [property: Id(1)] string ExchangeSha256,
    [property: Id(2)] long Version,
    [property: Id(3)] DateTimeOffset OccurredAt);

/// <summary>
/// Stores provider-neutral conversation turns encrypted at rest. Reads and writes use the existing runtime authoriser
/// for the conversation entity, the grain key fixes the tenant and the first append binds the conversation to one
/// execution. Appends are whole exchanges, idempotent on operation identifier and guarded by an expected version.
/// The recorded classification high-water mark never decreases, even when old exchanges are evicted.
/// </summary>
public sealed class ConversationHistoryGrain(
    [PersistentState("conversationHistory", "AegisRuntime")] IPersistentState<ConversationHistoryState> state,
    IRuntimeOperationAuthorizer authorizer,
    IAuditEventStore auditStore,
    IConversationHistoryProtector protector) : Grain, IConversationHistoryGrain
{
    public const int MaximumRetainedTurns = 1_000;
    public const long MaximumRetainedCharacters = 8_388_608;
    public const int MaximumOperationRecords = 4_096;
    public const int MaximumTurnTextLength = 4_194_304;

    public async Task<ConversationHistorySnapshot> GetHistoryAsync(Guid tenantId, Guid executionId)
    {
        using var telemetry = OperationalTelemetry.Start("history.read");
        var (keyTenantId, conversationId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        ValidateKey(tenantId, executionId, keyTenantId, conversationId);
        var snapshot = await authorizer.ExecuteAsync(
            tenantId,
            executionId,
            RuntimeEntityKind.Conversation,
            conversationId,
            write: false,
            _ =>
            {
                var current = state.State;
                ValidateState(current, tenantId, executionId, conversationId);
                return ValueTask.FromResult(Snapshot(current, tenantId, conversationId, executionId));
            });
        telemetry.Complete("loaded", snapshot.Turns.Count);
        return snapshot;
    }

    public async Task<ConversationHistoryAppendResult> AppendExchangeAsync(
        Guid tenantId,
        Guid executionId,
        ConversationHistoryExchange exchange)
    {
        using var telemetry = OperationalTelemetry.Start("history.append");
        var (keyTenantId, conversationId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        ValidateKey(tenantId, executionId, keyTenantId, conversationId);
        var turns = ValidateExchange(exchange);
        var exchangeHash = HashExchange(conversationId, exchange, turns);
        var occurredAt = turns[^1].RecordedAt;

        var result = await authorizer.ExecuteAsync(
            tenantId,
            executionId,
            RuntimeEntityKind.Conversation,
            conversationId,
            write: true,
            async cancellationToken =>
            {
                var current = state.State;
                ValidateState(current, tenantId, executionId, conversationId);
                var operations = current.Operations ?? [];
                var recorded = operations.FirstOrDefault(record => record.OperationId == exchange.OperationId);
                if (recorded is not null)
                {
                    if (!CryptographicOperations.FixedTimeEquals(
                            Encoding.ASCII.GetBytes(recorded.ExchangeSha256),
                            Encoding.ASCII.GetBytes(exchangeHash)))
                    {
                        return new ConversationHistoryAppendResult(
                            ConversationHistoryAppendStatus.OperationConflict, current.Version, exchangeHash);
                    }

                    var retryActorId = await authorizer.GetRequiredActorIdAsync(tenantId, executionId, cancellationToken);
                    await AppendAuditAsync(tenantId, executionId, retryActorId, conversationId, exchange, turns,
                        exchangeHash, recorded.Version, AuditEventPhase.Started, recorded.OccurredAt, cancellationToken);
                    await AppendAuditAsync(tenantId, executionId, retryActorId, conversationId, exchange, turns,
                        exchangeHash, recorded.Version, AuditEventPhase.Completed, recorded.OccurredAt, CancellationToken.None);
                    return new ConversationHistoryAppendResult(
                        ConversationHistoryAppendStatus.AlreadyRecorded, recorded.Version, exchangeHash);
                }

                if (current.Version != exchange.ExpectedVersion)
                {
                    return new ConversationHistoryAppendResult(
                        ConversationHistoryAppendStatus.VersionConflict, current.Version, exchangeHash);
                }

                var nextVersion = checked(current.Version + 1);
                var sequence = current.LastSequence;
                var stored = (current.Turns ?? []).ToList();
                for (var index = 0; index < turns.Length; index++)
                {
                    var turn = turns[index];
                    sequence = checked(sequence + 1);
                    var turnId = StableRuntimeId.ConversationHistoryTurn(conversationId, exchange.OperationId, index);
                    var binding = new ConversationHistoryTurnBinding(
                        tenantId,
                        conversationId,
                        executionId,
                        turnId,
                        sequence,
                        turn.Role,
                        turn.Classification,
                        turn.ProviderId,
                        turn.ModelId,
                        exchange.OperationId,
                        exchange.AttemptOperationId,
                        turn.RecordedAt);
                    stored.Add(new StoredConversationHistoryTurn(
                        turnId,
                        sequence,
                        turn.Role,
                        turn.Classification,
                        turn.ProviderId,
                        turn.ModelId,
                        exchange.OperationId,
                        exchange.AttemptOperationId,
                        turn.RecordedAt,
                        turn.Text.Length,
                        protector.Protect(binding, turn.Text)));
                }

                var evicted = current.EvictedTurnCount;
                while (stored.Count > MaximumRetainedTurns ||
                       stored.Sum(turn => (long)turn.TextLength) > MaximumRetainedCharacters)
                {
                    // Evict the oldest whole exchange; the newest exchange is always retained.
                    var oldest = stored[0].OperationId;
                    var count = stored.TakeWhile(turn => turn.OperationId == oldest).Count();
                    if (count == stored.Count)
                    {
                        break;
                    }

                    stored.RemoveRange(0, count);
                    evicted += count;
                }

                var updated = new ConversationHistoryState
                {
                    TenantId = tenantId,
                    ConversationId = conversationId,
                    ExecutionId = executionId,
                    Version = nextVersion,
                    HighestClassification = Highest(
                        current.Version == 0 ? turns[0].Classification : current.HighestClassification,
                        turns.Select(turn => turn.Classification)),
                    LastSequence = sequence,
                    EvictedTurnCount = evicted,
                    Turns = stored,
                    Operations = operations
                        .Append(new ConversationHistoryOperationRecord(
                            exchange.OperationId, exchangeHash, nextVersion, occurredAt))
                        .TakeLast(MaximumOperationRecords)
                        .ToList()
                };
                var actorId = await authorizer.GetRequiredActorIdAsync(tenantId, executionId, cancellationToken);
                await AppendAuditAsync(tenantId, executionId, actorId, conversationId, exchange, turns, exchangeHash,
                    nextVersion, AuditEventPhase.Started, occurredAt, cancellationToken);

                state.State = updated;
                try
                {
                    await state.WriteStateAsync();
                }
                catch (Exception persistenceException)
                {
                    state.State = current;
                    try
                    {
                        await AppendAuditAsync(tenantId, executionId, actorId, conversationId, exchange, turns,
                            exchangeHash, nextVersion, AuditEventPhase.Failed, occurredAt, CancellationToken.None);
                    }
                    catch (Exception auditException)
                    {
                        throw new AggregateException(
                            "Conversation history persistence failed and its terminal audit event could not be persisted.",
                            persistenceException,
                            auditException);
                    }

                    throw;
                }

                await AppendAuditAsync(tenantId, executionId, actorId, conversationId, exchange, turns, exchangeHash,
                    nextVersion, AuditEventPhase.Completed, occurredAt, CancellationToken.None);
                return new ConversationHistoryAppendResult(
                    ConversationHistoryAppendStatus.Appended, nextVersion, exchangeHash);
            });
        telemetry.Complete(result.Status.ToString(),
            result.Status == ConversationHistoryAppendStatus.Appended ? turns.Length : 0);
        return result;
    }

    /// <summary>Unknown or unrecognised classifications are treated as <see cref="DataClassification.Restricted"/>.</summary>
    public static DataClassification Effective(DataClassification classification) =>
        classification is DataClassification.Public or DataClassification.Internal or
            DataClassification.Confidential or DataClassification.Restricted
            ? classification
            : DataClassification.Restricted;

    private static DataClassification Highest(DataClassification first, IEnumerable<DataClassification> others) =>
        others.Select(Effective).Append(Effective(first)).MaxBy(classification => (int)classification);

    private ConversationHistorySnapshot Snapshot(
        ConversationHistoryState current,
        Guid tenantId,
        Guid conversationId,
        Guid executionId)
    {
        var stored = current.Turns ?? [];
        if (current.Version < 0 || (current.Version == 0 && (stored.Count > 0 || current.EvictedTurnCount != 0)))
        {
            throw new InvalidOperationException("Persisted conversation history state is inconsistent.");
        }

        long previousSequence = 0;
        var turns = new ConversationHistoryTurn[stored.Count];
        for (var index = 0; index < stored.Count; index++)
        {
            var turn = stored[index] ?? throw new InvalidOperationException("A persisted conversation turn is missing.");
            if (turn.Sequence <= previousSequence || turn.TurnId == Guid.Empty || turn.TextLength <= 0)
            {
                throw new InvalidOperationException("Persisted conversation history turns are out of order or invalid.");
            }

            previousSequence = turn.Sequence;
            var binding = new ConversationHistoryTurnBinding(
                tenantId,
                conversationId,
                executionId,
                turn.TurnId,
                turn.Sequence,
                turn.Role,
                turn.Classification,
                turn.ProviderId,
                turn.ModelId,
                turn.OperationId,
                turn.AttemptOperationId,
                turn.RecordedAt);
            var text = protector.Unprotect(binding, turn.ProtectedText);
            if (text.Length != turn.TextLength)
            {
                throw new CryptographicException("A decrypted conversation turn does not match its stored length.");
            }

            turns[index] = new ConversationHistoryTurn(
                turn.TurnId,
                turn.Sequence,
                turn.Role,
                text,
                Effective(turn.Classification),
                turn.ProviderId,
                turn.ModelId,
                turn.OperationId,
                turn.AttemptOperationId,
                turn.RecordedAt);
        }

        DataClassification? classification = current.Version == 0
            ? null
            : Highest(current.HighestClassification, turns.Select(turn => turn.Classification));
        return new ConversationHistorySnapshot(
            tenantId,
            conversationId,
            executionId,
            current.Version,
            classification,
            current.EvictedTurnCount,
            Array.AsReadOnly(turns));
    }

    private async Task AppendAuditAsync(
        Guid tenantId,
        Guid executionId,
        string actorId,
        Guid conversationId,
        ConversationHistoryExchange exchange,
        IReadOnlyList<ConversationHistoryAppendTurn> turns,
        string exchangeHash,
        long version,
        AuditEventPhase phase,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        var assistant = turns[^1];
        await auditStore.AppendAsync(
            AuditEvent.CreateUnpersisted(
                StableRuntimeId.ConversationHistoryEvent(conversationId, exchange.OperationId, version, phase, occurredAt),
                tenantId,
                executionId,
                AuditEventKind.Agent,
                "ConversationHistoryAppend",
                actorId,
                exchange.OperationId,
                phase,
                occurredAt,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["conversationId"] = conversationId.ToString("D"),
                    ["attemptOperationId"] = exchange.AttemptOperationId.ToString("D"),
                    ["historyVersion"] = version.ToString(CultureInfo.InvariantCulture),
                    ["turnCount"] = turns.Count.ToString(CultureInfo.InvariantCulture),
                    ["exchangeSha256"] = exchangeHash,
                    ["dataClassification"] = Highest(turns[0].Classification, turns.Select(turn => turn.Classification)).ToString(),
                    ["providerId"] = assistant.ProviderId,
                    ["modelId"] = assistant.ModelId
                }),
            cancellationToken);
    }

    private static ConversationHistoryAppendTurn[] ValidateExchange(ConversationHistoryExchange exchange)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        if (exchange.OperationId == Guid.Empty || exchange.AttemptOperationId == Guid.Empty ||
            exchange.ExpectedVersion < 0 || exchange.Turns is not { Count: 2 } ||
            exchange.Turns[0]?.Role != ConversationHistoryRole.User ||
            exchange.Turns[1]?.Role != ConversationHistoryRole.Assistant)
        {
            throw new ArgumentException(
                "A conversation exchange requires operation identifiers, a non-negative expected version and exactly " +
                "one user turn followed by one assistant turn.",
                nameof(exchange));
        }

        return exchange.Turns
            .Select(turn =>
            {
                if (string.IsNullOrWhiteSpace(turn.Text) || turn.Text.Length > MaximumTurnTextLength ||
                    !Enum.IsDefined(turn.Classification) || turn.RecordedAt == default ||
                    !IsIdentifier(turn.ProviderId, 64, allowSlash: false) ||
                    !IsIdentifier(turn.ModelId, 191, allowSlash: true))
                {
                    throw new ArgumentException("A conversation turn is empty, oversized or has invalid metadata.", nameof(exchange));
                }

                return turn with
                {
                    Classification = Effective(turn.Classification),
                    RecordedAt = turn.RecordedAt.ToUniversalTime()
                };
            })
            .ToArray();
    }

    private static string HashExchange(
        Guid conversationId,
        ConversationHistoryExchange exchange,
        IEnumerable<ConversationHistoryAppendTurn> turns) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            ConversationId = conversationId,
            exchange.OperationId,
            exchange.AttemptOperationId,
            Turns = turns.Select(turn => new
            {
                Role = turn.Role.ToString(),
                turn.Text,
                Classification = turn.Classification.ToString(),
                turn.ProviderId,
                turn.ModelId
            }).ToArray()
        })));

    private static bool IsIdentifier(string? value, int maximumLength, bool allowSlash) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Length <= maximumLength &&
        value.All(character =>
            char.IsAsciiLetterOrDigit(character) ||
            character is '.' or '_' or '-' or ':' ||
            (allowSlash && character == '/'));

    private static void ValidateState(
        ConversationHistoryState current,
        Guid tenantId,
        Guid executionId,
        Guid conversationId)
    {
        if (current.ConversationId == Guid.Empty)
        {
            if (current.Version != 0 || (current.Turns?.Count ?? 0) != 0)
            {
                throw new InvalidOperationException("Persisted conversation history state is inconsistent.");
            }

            return;
        }

        if (current.TenantId != tenantId || current.ConversationId != conversationId)
        {
            throw new InvalidOperationException("Persisted conversation history does not match its tenant-scoped key.");
        }

        if (current.ExecutionId != executionId)
        {
            throw new InvalidOperationException("The conversation history belongs to a different execution.");
        }
    }

    private static void ValidateKey(Guid tenantId, Guid executionId, Guid keyTenantId, Guid conversationId)
    {
        if (tenantId == Guid.Empty || tenantId != keyTenantId ||
            executionId == Guid.Empty || conversationId == Guid.Empty)
        {
            throw new InvalidOperationException("The conversation history request does not match its tenant-scoped key.");
        }
    }
}
