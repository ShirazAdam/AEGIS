using Aegis.Agents;
using Aegis.Orleans;
using Orleans;

namespace Aegis.Providers;

/// <summary>
/// Provider-neutral conversation history shared by every model route. Tenant and execution identifiers must come from
/// the trusted execution scope, never from caller-supplied headers.
/// </summary>
public interface IConversationHistoryStore
{
    ValueTask<ConversationHistorySnapshot> LoadAsync(
        Guid tenantId,
        Guid executionId,
        Guid conversationId,
        CancellationToken cancellationToken = default);

    ValueTask<ConversationHistoryAppendResult> AppendAsync(
        Guid tenantId,
        Guid executionId,
        Guid conversationId,
        ConversationHistoryExchange exchange,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Stores history in <see cref="IConversationHistoryGrain"/>, which encrypts turn text at rest and applies the runtime
/// authoriser. Grain calls carry the caller's Orleans request context, so a host that authorises grain operations
/// through scope tickets must propagate the current execution scope ticket before calling the executor.
/// </summary>
public sealed class GrainConversationHistoryStore(IGrainFactory grainFactory) : IConversationHistoryStore
{
    private readonly IGrainFactory _grainFactory = grainFactory ?? throw new ArgumentNullException(nameof(grainFactory));

    public async ValueTask<ConversationHistorySnapshot> LoadAsync(
        Guid tenantId,
        Guid executionId,
        Guid conversationId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await Grain(tenantId, conversationId).GetHistoryAsync(tenantId, executionId);
    }

    public async ValueTask<ConversationHistoryAppendResult> AppendAsync(
        Guid tenantId,
        Guid executionId,
        Guid conversationId,
        ConversationHistoryExchange exchange,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await Grain(tenantId, conversationId).AppendExchangeAsync(tenantId, executionId, exchange);
    }

    private IConversationHistoryGrain Grain(Guid tenantId, Guid conversationId) =>
        _grainFactory.GetGrain<IConversationHistoryGrain>(RuntimeGrainKey.Create(tenantId, conversationId));
}

/// <summary>The history selected for one route: the most recent whole exchanges that fit its allowance.</summary>
public sealed record ConversationHistoryWindow(ProviderConversationHistory History, int IncludedTurnCount, long OmittedTurnCount)
{
    /// <summary>
    /// Selects the most recent complete exchanges (a user turn and the assistant turn that answered it) whose combined
    /// text fits <paramref name="budgetCharacters"/>. The oldest exchanges are dropped first, turns are never split and
    /// an assistant turn is never sent without its user turn. Earlier evicted or dropped turns are counted as omitted,
    /// which makes adapters add the fixed omission notice.
    /// </summary>
    public static ConversationHistoryWindow Select(ConversationHistorySnapshot? snapshot, int budgetCharacters)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budgetCharacters);
        if (snapshot is null || (snapshot.Turns.Count == 0 && snapshot.EvictedTurnCount == 0))
        {
            return new ConversationHistoryWindow(ProviderConversationHistory.Empty, 0, 0);
        }

        var budget = Math.Min(budgetCharacters, ProviderConversationHistory.MaximumCharacters);
        var exchanges = new List<ConversationHistoryTurn[]>();
        var index = 0;
        while (index < snapshot.Turns.Count)
        {
            var operationId = snapshot.Turns[index].OperationId;
            var end = index;
            while (end < snapshot.Turns.Count && snapshot.Turns[end].OperationId == operationId)
            {
                end++;
            }

            exchanges.Add(snapshot.Turns.Skip(index).Take(end - index).ToArray());
            index = end;
        }

        var selected = new List<ConversationHistoryTurn[]>();
        long characters = 0;
        for (var position = exchanges.Count - 1; position >= 0; position--)
        {
            var exchange = exchanges[position];
            var size = exchange.Sum(turn => (long)turn.Text.Length);
            if (characters + size > budget)
            {
                break;
            }

            characters += size;
            selected.Insert(0, exchange);
        }

        var turns = selected.SelectMany(exchange => exchange).ToList();
        // History sent to a provider always begins with a user turn.
        while (turns.Count > 0 && turns[0].Role != ConversationHistoryRole.User)
        {
            turns.RemoveAt(0);
        }

        var omitted = snapshot.EvictedTurnCount + (snapshot.Turns.Count - turns.Count);
        var history = new ProviderConversationHistory(
            turns.Select(turn => new ProviderConversationTurn(
                turn.Role == ConversationHistoryRole.User
                    ? ProviderConversationRole.User
                    : ProviderConversationRole.Assistant,
                turn.Text)),
            (int)Math.Min(omitted, int.MaxValue));
        return new ConversationHistoryWindow(history, turns.Count, omitted);
    }
}

public enum ConversationHistoryAppendOutcome
{
    Appended,
    AlreadyRecorded,
    VersionConflict,
    OperationConflict,
    Failed
}

/// <summary>How conversation history was used and recorded for one role-routed execution. Contains no content.</summary>
public sealed record ConversationHistoryUse(
    long LoadedVersion,
    int LoadedTurnCount,
    long EvictedTurnCount,
    Aegis.DataContext.DataClassification? StoredClassification,
    int IncludedTurnCount,
    long OmittedTurnCount,
    ConversationHistoryAppendOutcome AppendOutcome,
    long? RecordedVersion);
