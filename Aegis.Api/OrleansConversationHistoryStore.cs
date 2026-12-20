using Aegis.Governance;
using Aegis.Orleans;
using Orleans;
using Orleans.Runtime;

namespace Aegis.Api;

internal sealed class OrleansConversationHistoryStore(
    IGrainFactory grains,
    ICurrentExecutionScopeAccessor scopes,
    ExecutionScopeTicketService tickets) : IConversationHistoryStore
{
    public Task<ConversationHistoryTurn[]> ReadAsync(Guid tenantId, Guid conversationId, Guid executionId) =>
        CallAsync(tenantId, conversationId, executionId, grain => grain.GetHistoryAsync(tenantId, executionId));

    public Task AppendAsync(
        Guid tenantId, Guid conversationId, Guid executionId, int expectedVersion, ConversationExchange exchange) =>
        CallAsync(tenantId, conversationId, executionId, async grain =>
        {
            await grain.AppendExchangeAsync(tenantId, executionId, expectedVersion, exchange);
            return true;
        });

    private async Task<T> CallAsync<T>(
        Guid tenantId, Guid conversationId, Guid executionId, Func<IConversationGrain, Task<T>> call)
    {
        // Tickets re-resolve the subject's root grant; never promote a narrowed agent scope.
        var scope = await scopes.GetCurrentScopeAsync();
        if (scope is not { IsAuthenticated: true, ParentScopeId: null, AgentBoundary: null } ||
            scope.TenantId != tenantId || scope.ExecutionId != executionId)
        {
            throw new InvalidOperationException("Conversation history requires a matching authenticated root scope.");
        }

        var grain = grains.GetGrain<IConversationGrain>(RuntimeGrainKey.Create(tenantId, conversationId));
        var previous = RequestContext.Get(ExecutionScopeTicketService.RequestContextKey);
        RequestContext.Set(ExecutionScopeTicketService.RequestContextKey, tickets.Create(scope));
        try
        {
            return await call(grain);
        }
        finally
        {
            if (previous is null)
            {
                RequestContext.Remove(ExecutionScopeTicketService.RequestContextKey);
            }
            else
            {
                RequestContext.Set(ExecutionScopeTicketService.RequestContextKey, previous);
            }
        }
    }
}
