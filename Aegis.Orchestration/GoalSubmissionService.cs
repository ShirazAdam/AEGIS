using System.Security.Cryptography;
using System.Text;
using Aegis.ExecutionGraph;
using Aegis.Governance;

namespace Aegis.Orchestration;

public sealed record GoalSubmissionResult(
    Guid ExecutionId,
    Guid GoalId,
    Guid TaskId,
    GoalWorkStatus Status,
    DateTimeOffset SubmittedAt);

public sealed class GoalSubmissionService
{
    public const string SubmissionResourceId = "goal.submit";
    private readonly ICurrentExecutionScopeAccessor _scopeAccessor;
    private readonly IGovernedOperationExecutor _operationExecutor;
    private readonly IGoalWorkStore _workStore;

    public GoalSubmissionService(
        ICurrentExecutionScopeAccessor scopeAccessor,
        IGovernedOperationExecutor operationExecutor,
        IGoalWorkStore workStore)
    {
        _scopeAccessor = scopeAccessor ?? throw new ArgumentNullException(nameof(scopeAccessor));
        _operationExecutor = operationExecutor ?? throw new ArgumentNullException(nameof(operationExecutor));
        _workStore = workStore ?? throw new ArgumentNullException(nameof(workStore));
    }

    public async ValueTask<GoalSubmissionResult> SubmitAsync(
        string goalText,
        Guid operationId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(goalText) || goalText.Length > 16_384)
        {
            throw new ArgumentException("Goal text must contain between 1 and 16384 characters.", nameof(goalText));
        }

        if (operationId == Guid.Empty)
        {
            throw new ArgumentException("An idempotency operation identifier is required.", nameof(operationId));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var scope = await _scopeAccessor.GetCurrentScopeAsync(cancellationToken);
        if (scope is null)
        {
            throw new InvalidOperationException("A trusted execution scope is required to submit a goal.");
        }

        var contentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(goalText)));
        var goalId = StableId(scope.TenantId, operationId, "goal");
        var taskId = StableId(scope.TenantId, operationId, "goal-task");
        var submittedAt = DateTimeOffset.UtcNow;
        var submission = new GoalSubmissionRecord(
            scope.TenantId,
            scope.ExecutionId,
            operationId,
            goalId,
            taskId,
            scope.SubjectId,
            scope.ActorId,
            goalText,
            contentHash,
            submittedAt);
        var resource = new GovernanceResource(
            scope.TenantId,
            GovernanceResourceKind.ExecutionEntity,
            SubmissionResourceId);
        var work = await _operationExecutor.ExecuteCapabilityAsync(
            scope,
            Capability.ManageExecution,
            resource,
            token => _workStore.SubmitAsync(submission, token),
            cancellationToken: cancellationToken);
        return new GoalSubmissionResult(
            work.ExecutionId,
            work.GoalId,
            work.TaskId,
            work.Status,
            work.SubmittedAt);
    }

    public static Guid StableId(Guid tenantId, Guid operationId, string purpose)
    {
        if (tenantId == Guid.Empty || operationId == Guid.Empty || string.IsNullOrWhiteSpace(purpose))
        {
            throw new ArgumentException("Stable identifiers require a tenant, operation and purpose.");
        }

        var input = Encoding.UTF8.GetBytes($"{tenantId:N}:{operationId:N}:{purpose}");
        var hash = SHA256.HashData(input);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16));
    }
}
