namespace Aegis.Orchestration;

public enum GoalWorkStatus
{
    Pending,
    Leased,
    Dispatching,
    Completed,
    Failed,
    Uncertain
}

public sealed record GoalSubmissionRecord(
    Guid TenantId,
    Guid ExecutionId,
    Guid OperationId,
    Guid GoalId,
    Guid TaskId,
    string SubjectId,
    string ActorId,
    string GoalText,
    string ContentSha256,
    DateTimeOffset SubmittedAt);

public sealed record GoalWorkItem(
    Guid WorkId,
    Guid TenantId,
    Guid ExecutionId,
    Guid OperationId,
    Guid GoalId,
    Guid TaskId,
    string SubjectId,
    string ActorId,
    string ContentSha256,
    DateTimeOffset SubmittedAt,
    GoalWorkStatus Status,
    int Attempt,
    Guid? LeaseToken,
    DateTimeOffset? LeaseUntil,
    DateTimeOffset? DispatchStartedAt,
    string? LastErrorCode,
    bool ProviderRecoveryOnly = false);

public sealed record ProtectedGoalResponse(
    string KeyId,
    string Nonce,
    string Ciphertext,
    string Tag);

public sealed record StoredGoalResponse(
    Guid WorkId,
    Guid ExecutionId,
    string ResponseSha256,
    ProtectedGoalResponse Response);

public interface IGoalResponseProtector
{
    ProtectedGoalResponse Protect(Guid tenantId, Guid executionId, Guid workId, string plaintext);
    string Unprotect(Guid tenantId, Guid executionId, Guid workId, ProtectedGoalResponse response);
}

public interface IGoalWorkStore
{
    ValueTask<GoalWorkItem> SubmitAsync(
        GoalSubmissionRecord submission,
        CancellationToken cancellationToken = default);

    ValueTask<GoalWorkItem?> ClaimNextAsync(
        string workerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default);

    ValueTask<GoalWorkItem?> GetAsync(
        Guid tenantId,
        Guid workId,
        CancellationToken cancellationToken = default);

    ValueTask<bool> MarkDispatchStartedAsync(
        Guid workId,
        Guid leaseToken,
        CancellationToken cancellationToken = default);

    ValueTask<bool> CompleteAsync(
        Guid workId,
        Guid leaseToken,
        string responseSha256,
        ProtectedGoalResponse response,
        string providerId,
        string modelId,
        CancellationToken cancellationToken = default);

    ValueTask<StoredGoalResponse?> GetResponseAsync(
        Guid tenantId,
        Guid executionId,
        string subjectId,
        CancellationToken cancellationToken = default);

    ValueTask<bool> FailAsync(
        Guid workId,
        Guid leaseToken,
        string errorCode,
        bool uncertain,
        CancellationToken cancellationToken = default);

    ValueTask<bool> ReleaseBeforeDispatchAsync(
        Guid workId,
        Guid leaseToken,
        CancellationToken cancellationToken = default);
}
