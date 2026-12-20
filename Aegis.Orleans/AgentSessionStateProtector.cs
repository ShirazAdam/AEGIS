using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aegis.Security;
using Microsoft.Extensions.Configuration;

namespace Aegis.Orleans;

public interface IAgentSessionStateProtector
{
    ProtectedConversationTurn[] ProtectExchange(
        Guid tenantId, Guid conversationId, Guid executionId, int position, ConversationExchange exchange);

    ConversationHistoryTurn UnprotectTurn(
        Guid tenantId, Guid conversationId, Guid executionId, int position, ProtectedConversationTurn stored);

    ConversationExchange UnprotectExchange(
        Guid tenantId, Guid conversationId, Guid executionId, int position, IReadOnlyList<ProtectedConversationTurn> stored);

    string Protect(
        Guid tenantId,
        Guid conversationId,
        Guid executionId,
        string agentId,
        long version,
        string serialisedState);

    string Unprotect(RuntimeAgentSessionSnapshot snapshot);

    string ProtectIfLegacy(RuntimeAgentSessionSnapshot snapshot);
}

public sealed class AgentSessionStateProtector : IAgentSessionStateProtector
{
    public const string StorageEnvelopePrefix = "AEGIS-AGENT-SESSION-V1:";
    private const int MaximumPlaintextCharacters = 4_194_304;
    private const int MaximumPlaintextBytes = MaximumPlaintextCharacters * 3;
    private const int EnvelopeVersion = 1;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly AesGcmKeyRing _keyRing;

    public AgentSessionStateProtector(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var activeKeyId = configuration["Aegis:AgentSessions:KeyId"]
            ?? throw new InvalidOperationException("An agent session encryption key identifier is required.");
        var activeKey = configuration["Aegis:AgentSessions:Key"]
            ?? throw new InvalidOperationException("A base64 agent session encryption key is required.");
        var previousKeys = configuration
            .GetSection("Aegis:AgentSessions:PreviousKeys")
            .GetChildren()
            .Select(section => new AesGcmDecryptionKey(
                section["KeyId"]
                ?? throw new InvalidOperationException("A previous agent session key identifier is required."),
                section["Key"]
                ?? throw new InvalidOperationException("A base64 previous agent session decryption key is required.")))
            .ToArray();
        _keyRing = new AesGcmKeyRing(activeKeyId, activeKey, previousKeys);
    }

    public string Protect(
        Guid tenantId,
        Guid conversationId,
        Guid executionId,
        string agentId,
        long version,
        string serialisedState)
    {
        ArgumentNullException.ThrowIfNull(serialisedState);
        ValidateSerialisedState(serialisedState);
        var associatedData = AssociatedData(tenantId, conversationId, executionId, agentId, version);
        var plaintext = StrictUtf8.GetBytes(serialisedState);
        try
        {
            if (plaintext.Length > MaximumPlaintextBytes)
            {
                throw new ArgumentException("Agent session state exceeds the supported encrypted size.", nameof(serialisedState));
            }

            var payload = _keyRing.Protect(plaintext, associatedData);
            return StorageEnvelopePrefix + JsonSerializer.Serialize(
                new EncryptedSessionEnvelope(
                    EnvelopeVersion,
                    payload.KeyId,
                    payload.Nonce,
                    payload.Ciphertext,
                    payload.Tag));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public string Unprotect(RuntimeAgentSessionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var associatedData = AssociatedData(
            snapshot.TenantId,
            snapshot.ConversationId,
            snapshot.ExecutionId,
            snapshot.AgentId,
            snapshot.Version);
        if (!snapshot.SerialisedState.StartsWith(StorageEnvelopePrefix, StringComparison.Ordinal))
        {
            ValidateSerialisedState(snapshot.SerialisedState);
            return snapshot.SerialisedState;
        }

        EncryptedSessionEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<EncryptedSessionEnvelope>(
                snapshot.SerialisedState.AsSpan(StorageEnvelopePrefix.Length));
        }
        catch (JsonException exception)
        {
            throw new CryptographicException("The stored agent session envelope is invalid.", exception);
        }

        if (envelope is null || envelope.Version != EnvelopeVersion)
        {
            throw new CryptographicException("The stored agent session envelope has an unsupported version.");
        }

        var plaintext = _keyRing.Unprotect(
            new AesGcmProtectedPayload(envelope.KeyId, envelope.Nonce, envelope.Ciphertext, envelope.Tag),
            associatedData,
            MaximumPlaintextBytes);
        try
        {
            var serialisedState = StrictUtf8.GetString(plaintext);
            try
            {
                ValidateSerialisedState(serialisedState);
            }
            catch (JsonException exception)
            {
                throw new CryptographicException("The decrypted agent session state is invalid.", exception);
            }

            return serialisedState;
        }
        catch (DecoderFallbackException exception)
        {
            throw new CryptographicException("The decrypted agent session state is not valid UTF-8.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public string ProtectIfLegacy(RuntimeAgentSessionSnapshot snapshot)
    {
        var serialisedState = Unprotect(snapshot);
        return snapshot.SerialisedState.StartsWith(StorageEnvelopePrefix, StringComparison.Ordinal)
            ? snapshot.SerialisedState
            : Protect(
                snapshot.TenantId,
                snapshot.ConversationId,
                snapshot.ExecutionId,
                snapshot.AgentId,
                snapshot.Version,
                serialisedState);
    }

    public ProtectedConversationTurn[] ProtectExchange(
        Guid tenantId, Guid conversationId, Guid executionId, int position, ConversationExchange exchange)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        return
        [
            ProtectTurn(tenantId, conversationId, executionId, position, new ConversationHistoryTurn(
                exchange.OperationId, exchange.ProviderId, exchange.ModelId, exchange.Classification,
                ConversationTurnRole.User, exchange.UserText, exchange.RequestedAt)),
            ProtectTurn(tenantId, conversationId, executionId, position + 1, new ConversationHistoryTurn(
                exchange.OperationId, exchange.ProviderId, exchange.ModelId, exchange.Classification,
                ConversationTurnRole.Assistant, exchange.AssistantText, exchange.CompletedAt))
        ];
    }

    public ConversationHistoryTurn UnprotectTurn(
        Guid tenantId, Guid conversationId, Guid executionId, int position, ProtectedConversationTurn stored)
    {
        var binding = TurnBinding(tenantId, conversationId, executionId, position, stored.OperationId, stored.Role);
        var payload = JsonSerializer.Deserialize<AesGcmProtectedPayload>(stored.Envelope)
            ?? throw new CryptographicException("Missing conversation history envelope.");
        var plaintext = _keyRing.Unprotect(payload, binding, (1_048_576 + 4_194_304) * 6 + 4096);
        try
        {
            var turn = JsonSerializer.Deserialize<ConversationHistoryTurn>(plaintext);
            return turn is not null &&
                   turn.OperationId == stored.OperationId &&
                   turn.Role == stored.Role &&
                   Enum.IsDefined(turn.Role)
                ? turn
                : throw new CryptographicException("Invalid conversation history turn identity.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public ConversationExchange UnprotectExchange(
        Guid tenantId, Guid conversationId, Guid executionId, int position, IReadOnlyList<ProtectedConversationTurn> stored)
    {
        if (stored.Count != 2 ||
            stored[0].Role != ConversationTurnRole.User ||
            stored[1].Role != ConversationTurnRole.Assistant ||
            stored[0].OperationId != stored[1].OperationId)
        {
            throw new CryptographicException("Invalid conversation history exchange.");
        }

        var user = UnprotectTurn(tenantId, conversationId, executionId, position, stored[0]);
        var assistant = UnprotectTurn(tenantId, conversationId, executionId, position + 1, stored[1]);
        if (user.ProviderId != assistant.ProviderId || user.ModelId != assistant.ModelId ||
            user.Classification != assistant.Classification)
        {
            throw new CryptographicException("Conversation exchange metadata does not match.");
        }

        return new ConversationExchange(user.OperationId, user.ProviderId, user.ModelId, user.Classification,
            user.Text, user.RecordedAt, assistant.Text, assistant.RecordedAt);
    }

    private ProtectedConversationTurn ProtectTurn(
        Guid tenantId, Guid conversationId, Guid executionId, int position, ConversationHistoryTurn turn)
    {
        if (turn.OperationId == Guid.Empty || !Enum.IsDefined(turn.Role) ||
            string.IsNullOrWhiteSpace(turn.ProviderId) || string.IsNullOrWhiteSpace(turn.ModelId) ||
            string.IsNullOrWhiteSpace(turn.Text) || turn.RecordedAt == default ||
            turn.Text.Length > (turn.Role == ConversationTurnRole.User ? 1_048_576 : 4_194_304))
        {
            throw new ArgumentException("Invalid conversation history turn.", nameof(turn));
        }

        var binding = TurnBinding(tenantId, conversationId, executionId, position, turn.OperationId, turn.Role);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(turn);
        try
        {
            return new(turn.OperationId, turn.Role, JsonSerializer.Serialize(_keyRing.Protect(plaintext, binding)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static byte[] TurnBinding(
        Guid tenantId, Guid conversationId, Guid executionId, int position, Guid operationId, ConversationTurnRole role)
    {
        if (tenantId == Guid.Empty || conversationId == Guid.Empty || executionId == Guid.Empty ||
            operationId == Guid.Empty || position < 0 || !Enum.IsDefined(role))
        {
            throw new ArgumentException("Invalid conversation history binding.");
        }

        return Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"Aegis.ConversationTurn.v1:{tenantId:N}:{conversationId:N}:{executionId:N}:{position}:{operationId:N}:{role}"));
    }

    private static byte[] AssociatedData(
        Guid tenantId,
        Guid conversationId,
        Guid executionId,
        string agentId,
        long version)
    {
        if (tenantId == Guid.Empty || conversationId == Guid.Empty || executionId == Guid.Empty ||
            string.IsNullOrWhiteSpace(agentId) || agentId.Length > 256 || version <= 0)
        {
            throw new ArgumentException("Agent session protection requires valid tenant, conversation, execution, agent and version values.");
        }

        return Encoding.UTF8.GetBytes(
            $"Aegis.AgentSession.v1:{tenantId:N}:{conversationId:N}:{executionId:N}:{agentId.Length}:{agentId}:{version.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
    }

    private static void ValidateSerialisedState(string serialisedState)
    {
        if (string.IsNullOrWhiteSpace(serialisedState) || serialisedState.Length > MaximumPlaintextCharacters)
        {
            throw new ArgumentException("Agent session state is empty or exceeds the supported size.", nameof(serialisedState));
        }

        using var document = JsonDocument.Parse(serialisedState);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Serialised agent session state must be a JSON object.", nameof(serialisedState));
        }
    }

    private sealed record EncryptedSessionEnvelope(
        int Version,
        string KeyId,
        string Nonce,
        string Ciphertext,
        string Tag);
}
