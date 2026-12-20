using System.Security.Cryptography;
using Aegis.Agents;
using Aegis.Audit;
using Aegis.Governance;
using Aegis.Orleans;

namespace Aegis.Providers;

public enum ProviderFailureClass
{
    /// <summary>The request definitely did not reach a model; trying another route cannot duplicate execution.</summary>
    NotDelivered,

    /// <summary>The model may have executed, or the failure is not explicitly classified. Never fall back.</summary>
    Uncertain
}

public static class ProviderFailureClassifier
{
    /// <summary>
    /// Provider error codes that adapters return with <see cref="ProviderExecutionOutcome.Rejected"/> only when the
    /// request was not executed. Any other code, outcome or exception is uncertain (fail closed).
    /// </summary>
    public static IReadOnlySet<string> NotDeliveredErrorCodes { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        OpenAiCompatibleProvider.ProviderUnreachableErrorCode,
        OpenAiCompatibleProvider.ProviderAuthenticationRejectedErrorCode
    };

    public static ProviderFailureClass Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            ProviderExecutionException
            {
                Outcome: ProviderExecutionOutcome.Rejected
            } rejected when NotDeliveredErrorCodes.Contains(rejected.ErrorCode) => ProviderFailureClass.NotDelivered,
            // Aegis governance denied the route before the provider was called.
            AuthorisationDeniedException => ProviderFailureClass.NotDelivered,
            _ => ProviderFailureClass.Uncertain
        };
    }

    internal static string ErrorCode(Exception exception) =>
        exception switch
        {
            ProviderExecutionException providerException => providerException.ErrorCode,
            AuthorisationDeniedException => "AuthorisationDenied",
            OperationCanceledException => "Cancelled",
            _ => "ProviderOutcomeUnknown"
        };
}

public sealed record RoleRoutedExecutionResult(
    ModelRoleSelection Selection,
    ModelRouteCandidate Route,
    Guid AttemptOperationId,
    ProviderExecutionResponse Response);

public sealed class ModelRouteUnavailableException(ModelRoleSelection selection)
    : InvalidOperationException($"No eligible model route is available for role '{selection.Role}'.")
{
    public ModelRoleSelection Selection { get; } = selection;
}

/// <summary>
/// Executes a request on the routes selected for a role. It moves to the next eligible route only when a failure is
/// classified as <see cref="ProviderFailureClass.NotDelivered"/>; uncertain or unclassified failures are rethrown
/// without trying another route. Each failed attempt and fallback decision is audited. Each attempt uses its own
/// operation identifier (the first is the caller's) so that the process-local duplicate-operation guard is preserved.
/// </summary>
public sealed class RoleRoutedModelExecutor
{
    private readonly RoleModelRouter _router;
    private readonly ProviderExecutionService _executionService;
    private readonly ICurrentExecutionScopeAccessor _scopeAccessor;
    private readonly IAuditEventStore _auditEventStore;
    private readonly IConversationHistoryStore _historyStore;

    public RoleRoutedModelExecutor(
        RoleModelRouter router,
        ProviderExecutionService executionService,
        ICurrentExecutionScopeAccessor scopeAccessor,
        IAuditEventStore auditEventStore,
        IConversationHistoryStore historyStore)
    {
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _executionService = executionService ?? throw new ArgumentNullException(nameof(executionService));
        _scopeAccessor = scopeAccessor ?? throw new ArgumentNullException(nameof(scopeAccessor));
        _auditEventStore = auditEventStore ?? throw new ArgumentNullException(nameof(auditEventStore));
        _historyStore = historyStore ?? throw new ArgumentNullException(nameof(historyStore));
    }

    public async ValueTask<RoleRoutedExecutionResult> ExecuteAsync(
        ModelRoleRoutingRequest routing,
        string agentId,
        AegisAgentRole agentRole,
        string instructions,
        AgentInvocationRequest invocation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(routing);
        ArgumentNullException.ThrowIfNull(invocation);
        var scope = await _scopeAccessor.GetCurrentScopeAsync(cancellationToken);
        if (scope is null ||
            !scope.IsAuthenticated ||
            scope.TenantId != invocation.TenantId ||
            scope.ExecutionId != invocation.ExecutionId)
        {
            throw new InvalidOperationException(
                "A trusted, authenticated execution scope matching the invocation is required.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var requestedAt = DateTimeOffset.UtcNow;
        var history = await _historyStore.ReadAsync(invocation.TenantId, invocation.ConversationId, invocation.ExecutionId);
        var classification = invocation.ContextRequest is null
            ? routing.DataClassification
            : ModelDataClassification.Higher(routing.DataClassification, scope.MaximumDataClassification);
        foreach (var exchange in history)
        {
            classification = ModelDataClassification.Higher(classification, exchange.Classification);
            if (exchange.OperationId == invocation.OperationId)
            {
                throw new ProviderExecutionException(invocation.OperationId, exchange.ProviderId,
                    ProviderExecutionOutcome.Rejected, "DuplicateOperation", "This conversation operation has already completed.");
            }
        }

        var selection = await _router.SelectAsync(
            new ModelRoleRoutingRequest(routing.Role, classification, routing.Policy), cancellationToken);
        if (selection.EligibleRoutes.Count == 0)
        {
            throw new ModelRouteUnavailableException(selection);
        }

        for (var index = 0; ; index++)
        {
            var route = selection.EligibleRoutes[index];
            var attemptOperationId = index == 0
                ? invocation.OperationId
                : AttemptOperationId(invocation.OperationId, index);
            var attempt = new AgentInvocationRequest(
                invocation.TenantId,
                invocation.ExecutionId,
                invocation.ConversationId,
                invocation.Input,
                invocation.ContextRequest,
                attemptOperationId);
            var turns = RecentTurns(history, route.HistoryBudgetCharacters);
            ProviderExecutionResponse response;
            try
            {
                response = await _executionService.ExecuteWithHistoryAsync(
                    route.ProviderId,
                    route.ModelId,
                    agentId,
                    agentRole,
                    instructions,
                    attempt,
                    turns,
                    turns.Count < history.Length,
                    cancellationToken);
            }
            catch (Exception exception)
            {
                var failureClass = cancellationToken.IsCancellationRequested
                    ? ProviderFailureClass.Uncertain
                    : ProviderFailureClassifier.Classify(exception);
                var next = index + 1 < selection.EligibleRoutes.Count ? selection.EligibleRoutes[index + 1] : null;
                var decision = failureClass != ProviderFailureClass.NotDelivered
                    ? "FallbackRefused"
                    : next is null ? "NoFurtherRoute" : "FallbackToNextRoute";
                await _auditEventStore.AppendAsync(
                    new ModelRouteFallbackEvent(
                        selection.SelectionId,
                        invocation.OperationId,
                        attemptOperationId,
                        selection.Role,
                        route.PriorityPosition,
                        route.ProviderId,
                        route.ModelId,
                        failureClass.ToString(),
                        ProviderFailureClassifier.ErrorCode(exception),
                        decision,
                        decision == "FallbackToNextRoute" ? next!.PriorityPosition : null)
                        .ToAuditEvent(scope.TenantId, scope.ExecutionId, scope.ActorId),
                    CancellationToken.None);
                if (decision != "FallbackToNextRoute")
                {
                    throw;
                }

                continue;
            }

            // The model ran. A failed history commit must never be classified as an undelivered attempt.
            try
            {
                await _historyStore.AppendAsync(
                    invocation.TenantId, invocation.ConversationId, invocation.ExecutionId, history.Length,
                    new ConversationExchange(invocation.OperationId, route.ProviderId, route.ModelId,
                        classification, invocation.Input, requestedAt, response.Output!, DateTimeOffset.UtcNow));
            }
            catch (Exception exception)
            {
                throw new ProviderExecutionException(attemptOperationId, route.ProviderId,
                    ProviderExecutionOutcome.Uncertain, "HistoryCommitUnconfirmed",
                    "The model completed but conversation persistence could not be confirmed.", exception);
            }

            return new RoleRoutedExecutionResult(selection, route, attemptOperationId, response);
        }
    }

    private static List<ProviderHistoryTurn> RecentTurns(ConversationHistoryTurn[] history, int remaining)
    {
        var turns = new List<ProviderHistoryTurn>();
        for (var index = history.Length - 1; index >= 0 && remaining > 0; index--)
        {
            var turn = history[index];
            if (turn.Text.Length > remaining)
            {
                break;
            }

            remaining -= turn.Text.Length;
            turns.Add(new(turn.Role == ConversationTurnRole.User ? ProviderTurnRole.User : ProviderTurnRole.Assistant, turn.Text));
        }

        turns.Reverse();
        return turns;
    }

    /// <summary>A deterministic, distinct operation identifier for fallback attempt <paramref name="attempt"/>.</summary>
    public static Guid AttemptOperationId(Guid operationId, int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        Span<byte> input = stackalloc byte[20];
        operationId.TryWriteBytes(input);
        BitConverter.TryWriteBytes(input[16..], attempt);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        var bytes = hash[..16];
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // RFC 9562 version 8 (custom)
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 9562 variant
        return new Guid(bytes);
    }
}
