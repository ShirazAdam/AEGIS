using System.Collections.Frozen;
using System.Security.Cryptography;
using Aegis.Agents;
using Aegis.Audit;
using Aegis.DataContext;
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
    public static IReadOnlySet<string> NotDeliveredErrorCodes { get; } = new[]
    {
        OpenAiCompatibleProvider.ProviderUnreachableErrorCode,
        OpenAiCompatibleProvider.ProviderAuthenticationRejectedErrorCode,
        OpenAiCompatibleProvider.ProviderCredentialUnavailableErrorCode,
        LocalDeviceRouting.UnavailableErrorCode
    }.ToFrozenSet(StringComparer.Ordinal);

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
    ProviderExecutionResponse Response,
    ConversationHistoryUse? History = null);

public sealed class ModelRouteUnavailableException(ModelRoleSelection selection)
    : InvalidOperationException($"No eligible model route is available for role '{selection.Role}'.")
{
    public ModelRoleSelection Selection { get; } = selection;
}

/// <summary>
/// Executes a request on the routes selected for a role. It moves to the next eligible route only when a failure is
/// classified as <see cref="ProviderFailureClass.NotDelivered"/>; uncertain or unclassified failures are rethrown
/// without trying another route. Each failed attempt and fallback decision is audited. Each attempt uses its own
/// operation identifier (the first is the caller's). A rejected route must not be re-executed on replay:
/// a later route may already have received the request.
/// </summary>
/// <remarks>
/// When an <see cref="IConversationHistoryStore"/> is registered, the conversation's provider-neutral history is loaded
/// once before routing. The whole history is classified at its most sensitive recorded turn (fail closed), so a route
/// below that classification is skipped even if that turn would later be trimmed. Each attempted route receives the
/// most recent whole exchanges that fit its own history allowance, with a fixed omission notice when earlier turns are
/// left out. History is never filtered or redacted per model. The current user and assistant turns are appended once,
/// only after a completed response; an uncertain, failed or cancelled outcome records neither turn.
/// </remarks>
public sealed class RoleRoutedModelExecutor
{
    private readonly RoleModelRouter _router;
    private readonly ProviderExecutionService _executionService;
    private readonly ICurrentExecutionScopeAccessor _scopeAccessor;
    private readonly IAuditEventStore _auditEventStore;
    private readonly IConversationHistoryStore? _historyStore;

    public RoleRoutedModelExecutor(
        RoleModelRouter router,
        ProviderExecutionService executionService,
        ICurrentExecutionScopeAccessor scopeAccessor,
        IAuditEventStore auditEventStore,
        IConversationHistoryStore? historyStore = null)
    {
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _executionService = executionService ?? throw new ArgumentNullException(nameof(executionService));
        _scopeAccessor = scopeAccessor ?? throw new ArgumentNullException(nameof(scopeAccessor));
        _auditEventStore = auditEventStore ?? throw new ArgumentNullException(nameof(auditEventStore));
        _historyStore = historyStore;
    }

    /// <summary>Whether role-routed executions share provider-neutral conversation history.</summary>
    public bool UsesConversationHistory => _historyStore is not null;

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

        var submittedAt = DateTimeOffset.UtcNow;
        var requestedClassification = ModelDataClassification.Effective(routing.DataClassification);
        // Projected context may contain data up to the scope ceiling, so the route must be permitted to receive it.
        var effectiveClassification = invocation.ContextRequest is null
            ? requestedClassification
            : ModelDataClassification.Higher(requestedClassification, scope.MaximumDataClassification);

        ConversationHistorySnapshot? history = null;
        DataClassification? historyClassification = null;
        if (_historyStore is not null)
        {
            history = await _historyStore.LoadAsync(
                scope.TenantId, scope.ExecutionId, invocation.ConversationId, cancellationToken);
            historyClassification = ValidateHistory(history, scope, invocation.ConversationId);
            if (historyClassification is { } recorded)
            {
                effectiveClassification = ModelDataClassification.Higher(effectiveClassification, recorded);
            }

            await _auditEventStore.AppendAsync(
                new ConversationHistoryLoadEvent(
                    invocation.OperationId,
                    invocation.ConversationId,
                    history.Version,
                    history.Turns.Count,
                    history.EvictedTurnCount,
                    historyClassification?.ToString(),
                    requestedClassification.ToString(),
                    effectiveClassification.ToString())
                    .ToAuditEvent(scope.TenantId, scope.ExecutionId, scope.ActorId),
                CancellationToken.None);
        }

        routing = new ModelRoleRoutingRequest(routing.Role, effectiveClassification, routing.Policy);
        var selection = await _router.SelectAsync(routing, cancellationToken);
        if (selection.EligibleRoutes.Count == 0)
        {
            throw new ModelRouteUnavailableException(selection);
        }

        ModelRouteCandidate route;
        Guid attemptOperationId;
        ConversationHistoryWindow? window;
        ProviderExecutionResponse response;
        for (var index = 0; ; index++)
        {
            route = selection.EligibleRoutes[index];
            attemptOperationId = index == 0
                ? invocation.OperationId
                : AttemptOperationId(invocation.OperationId, index);
            window = history is null ? null : ConversationHistoryWindow.Select(history, HistoryBudget(route));
            var attempt = new AgentInvocationRequest(
                invocation.TenantId,
                invocation.ExecutionId,
                invocation.ConversationId,
                invocation.Input,
                invocation.ContextRequest,
                attemptOperationId) { PreferredDevice = invocation.PreferredDevice };
            try
            {
                response = await _executionService.ExecuteAttemptAsync(
                    route.ProviderId,
                    route.ModelId,
                    agentId,
                    agentRole,
                    instructions,
                    attempt,
                    window?.History ?? ProviderConversationHistory.Empty,
                    cancellationToken,
                    routedAttempt: true);
                break;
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
            }
        }

        if (history is null || window is null)
        {
            return new RoleRoutedExecutionResult(selection, route, attemptOperationId, response);
        }

        var (outcome, recordedVersion) = await AppendHistoryAsync(
            scope,
            invocation,
            history,
            selection,
            route,
            attemptOperationId,
            response,
            requestedClassification,
            submittedAt);
        return new RoleRoutedExecutionResult(
            selection,
            route,
            attemptOperationId,
            response,
            new ConversationHistoryUse(
                history.Version,
                history.Turns.Count,
                history.EvictedTurnCount,
                historyClassification,
                window.IncludedTurnCount,
                window.OmittedTurnCount,
                outcome,
                recordedVersion));
    }

    /// <summary>
    /// Records the completed exchange exactly once, after the final successful attempt. Recording problems do not
    /// discard the completed response: they are returned and audited, and the exchange is simply not part of history.
    /// </summary>
    private async ValueTask<(ConversationHistoryAppendOutcome Outcome, long? RecordedVersion)> AppendHistoryAsync(
        ExecutionScope scope,
        AgentInvocationRequest invocation,
        ConversationHistorySnapshot history,
        ModelRoleSelection selection,
        ModelRouteCandidate route,
        Guid attemptOperationId,
        ProviderExecutionResponse response,
        DataClassification requestedClassification,
        DateTimeOffset submittedAt)
    {
        ConversationHistoryAppendOutcome outcome;
        long? recordedVersion = null;
        string? errorCode = null;
        string? exchangeHash = null;
        if (string.IsNullOrWhiteSpace(response.Output))
        {
            outcome = ConversationHistoryAppendOutcome.Failed;
            errorCode = "EmptyAssistantOutput";
        }
        else
        {
            var completedAt = DateTimeOffset.UtcNow;
            var exchange = new ConversationHistoryExchange(
                invocation.OperationId,
                attemptOperationId,
                history.Version,
                [
                    new ConversationHistoryAppendTurn(
                        ConversationHistoryRole.User,
                        invocation.Input,
                        requestedClassification,
                        route.ProviderId,
                        route.ModelId,
                        submittedAt),
                    // The answer may draw on history and projected context, so it carries the effective classification.
                    new ConversationHistoryAppendTurn(
                        ConversationHistoryRole.Assistant,
                        response.Output,
                        selection.DataClassification,
                        route.ProviderId,
                        route.ModelId,
                        completedAt < submittedAt ? submittedAt : completedAt)
                ]);
            try
            {
                var result = await _historyStore!.AppendAsync(
                    scope.TenantId,
                    scope.ExecutionId,
                    invocation.ConversationId,
                    exchange,
                    CancellationToken.None);
                exchangeHash = result.ExchangeSha256;
                outcome = result.Status switch
                {
                    ConversationHistoryAppendStatus.Appended => ConversationHistoryAppendOutcome.Appended,
                    ConversationHistoryAppendStatus.AlreadyRecorded => ConversationHistoryAppendOutcome.AlreadyRecorded,
                    ConversationHistoryAppendStatus.VersionConflict => ConversationHistoryAppendOutcome.VersionConflict,
                    ConversationHistoryAppendStatus.OperationConflict => ConversationHistoryAppendOutcome.OperationConflict,
                    _ => ConversationHistoryAppendOutcome.Failed
                };
                if (outcome is ConversationHistoryAppendOutcome.Appended or ConversationHistoryAppendOutcome.AlreadyRecorded)
                {
                    recordedVersion = result.Version;
                }
                else if (outcome == ConversationHistoryAppendOutcome.Failed)
                {
                    errorCode = "HistoryStoreUnknownStatus";
                }
            }
            catch (Exception exception)
            {
                outcome = ConversationHistoryAppendOutcome.Failed;
                errorCode = exception switch
                {
                    AuthorisationDeniedException => "AuthorisationDenied",
                    System.Security.Cryptography.CryptographicException => "HistoryProtectionFailed",
                    _ => "HistoryStoreFailed"
                };
            }
        }

        await _auditEventStore.AppendAsync(
            new ConversationHistoryAppendEvent(
                invocation.OperationId,
                attemptOperationId,
                invocation.ConversationId,
                outcome.ToString(),
                history.Version,
                recordedVersion,
                route.ProviderId,
                route.ModelId,
                errorCode,
                AuditEventIntegrity.IsHash(exchangeHash) ? exchangeHash : null)
                .ToAuditEvent(scope.TenantId, scope.ExecutionId, scope.ActorId),
            CancellationToken.None);
        return (outcome, recordedVersion);
    }

    /// <summary>
    /// Confirms the history belongs to the trusted scope and returns its classification: the highest of the recorded
    /// high-water mark and every retained turn, with unknown values treated as restricted; null when nothing was recorded.
    /// </summary>
    private static DataClassification? ValidateHistory(
        ConversationHistorySnapshot? history,
        ExecutionScope scope,
        Guid conversationId)
    {
        if (history is null ||
            history.TenantId != scope.TenantId ||
            history.ExecutionId != scope.ExecutionId ||
            history.ConversationId != conversationId ||
            history.Turns is null ||
            history.Version < 0 ||
            history.EvictedTurnCount < 0)
        {
            throw new InvalidOperationException(
                "The conversation history does not belong to the trusted execution scope and conversation.");
        }

        if (history.Version == 0 && history.Turns.Count == 0 && history.EvictedTurnCount == 0)
        {
            return null;
        }

        var classification = ModelDataClassification.Effective(history.Classification ?? DataClassification.Restricted);
        foreach (var turn in history.Turns)
        {
            classification = ModelDataClassification.Higher(classification, turn.Classification);
        }

        return classification;
    }

    private int HistoryBudget(ModelRouteCandidate route) =>
        _router.Roster.TryGetModel(route.ProviderId, route.ModelId, out var model) && model is not null
            ? model.HistoryBudgetCharacters
            : 0;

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
