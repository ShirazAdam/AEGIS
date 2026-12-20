namespace Aegis.Agents;

public readonly record struct ProviderOperationKey(Guid TenantId, Guid ExecutionId, Guid OperationId);

public sealed record ProviderOperationResult(
    ProviderOperationKey Key,
    string ModelId,
    ProviderExecutionResponse Response);

/// <summary>
/// Looks up the original result by its scoped idempotency key. Never submit a request here:
/// even a missing result cannot rule out an earlier request still in flight.
/// The non-secret namespace must change if the account, deployment or key domain changes.
/// </summary>
public interface IProviderOperationReconciler
{
    string RecoveryNamespace { get; }

    ValueTask<ProviderOperationResult?> RetrieveAsync(
        ProviderOperationKey key, string modelId, CancellationToken cancellationToken = default);
}

public sealed record ProviderExecutionClaim(
    ProviderOperationKey Key,
    Guid LeaseToken,
    Guid? GoalLeaseToken,
    int Attempt,
    bool ReconciliationOnly,
    string? CompletedOutputHash);

/// <summary>
/// A null claim denies dispatch. Only a fresh, fenced start permits an external call.
/// Reconciliation claims permit retrieval only, never execution.
/// </summary>
public interface IProviderExecutionLedger
{
    ValueTask<ProviderExecutionClaim?> ClaimAsync(
        ProviderOperationKey key, string requestHash, bool canReconcile, Guid? goalLeaseToken,
        bool allowRejectedRetry = true,
        CancellationToken cancellationToken = default);

    ValueTask<bool> MarkStartedAsync(
        ProviderExecutionClaim claim, CancellationToken cancellationToken = default);

    ValueTask<bool> FinishAsync(
        ProviderExecutionClaim claim, ProviderExecutionOutcome outcome, string? outputHash,
        CancellationToken cancellationToken = default);
}
