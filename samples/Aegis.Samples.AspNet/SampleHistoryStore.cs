using System.Security.Cryptography;
using System.Text.Json;
using Aegis.DataContext;
using Aegis.Orleans;
using Aegis.Providers;

namespace Aegis.Samples.AspNet;

internal sealed class SampleHistoryStore(SamplePrincipal principal) : IConversationHistoryStore
{
    private const int TurnLimit = 20;
    private readonly object _gate = new();
    private readonly List<ConversationHistoryTurn> _turns = [];
    private readonly Dictionary<Guid, string> _hashes = [];
    private long _version;
    private long _evicted;
    private DataClassification? _classification;

    public ValueTask<ConversationHistorySnapshot> LoadAsync(Guid tenantId, Guid executionId, Guid conversationId,
        CancellationToken cancellationToken = default)
    {
        Validate(tenantId, executionId, conversationId, cancellationToken);
        lock (_gate)
        {
            return ValueTask.FromResult(new ConversationHistorySnapshot(
                tenantId, conversationId, executionId, _version, _classification, _evicted, _turns.ToArray()));
        }
    }

    public ValueTask<ConversationHistoryAppendResult> AppendAsync(Guid tenantId, Guid executionId, Guid conversationId,
        ConversationHistoryExchange exchange, CancellationToken cancellationToken = default)
    {
        Validate(tenantId, executionId, conversationId, cancellationToken);
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            exchange.AttemptOperationId,
            Turns = exchange.Turns.Select(turn => new { turn.Role, turn.Text, turn.Classification, turn.ProviderId, turn.ModelId })
        })));
        lock (_gate)
        {
            if (_hashes.TryGetValue(exchange.OperationId, out var previous))
            {
                return Result(previous == hash
                    ? ConversationHistoryAppendStatus.AlreadyRecorded : ConversationHistoryAppendStatus.OperationConflict);
            }

            if (exchange.ExpectedVersion != _version)
            {
                return Result(ConversationHistoryAppendStatus.VersionConflict);
            }

            foreach (var turn in exchange.Turns)
            {
                _turns.Add(new(Guid.NewGuid(), _evicted + _turns.Count + 1, turn.Role, turn.Text, turn.Classification,
                    turn.ProviderId, turn.ModelId, exchange.OperationId, exchange.AttemptOperationId, turn.RecordedAt));
                if (_classification is null || turn.Classification > _classification)
                {
                    _classification = turn.Classification;
                }
            }

            _hashes.Add(exchange.OperationId, hash);
            if (_turns.Count > TurnLimit)
            {
                _hashes.Remove(_turns[0].OperationId);
                _turns.RemoveRange(0, 2);
                _evicted += 2;
            }

            _version++;
            return Result(ConversationHistoryAppendStatus.Appended);
        }

        ValueTask<ConversationHistoryAppendResult> Result(ConversationHistoryAppendStatus status) =>
            ValueTask.FromResult(new ConversationHistoryAppendResult(status, _version, hash));
    }

    private void Validate(Guid tenantId, Guid executionId, Guid conversationId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (tenantId != principal.TenantId || executionId != principal.ExecutionId || conversationId != principal.ConversationId)
        {
            throw new InvalidOperationException("The sample only permits its local demonstration conversation.");
        }
    }
}
