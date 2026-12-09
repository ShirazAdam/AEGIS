using Aegis.Audit;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Orchestration;

namespace Aegis.IntegrationTests;

public sealed class GoalSubmissionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubmissionRequiresAnExplicitAuditedGrant(bool allowed)
    {
        var tenant = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var identity = new ExecutionIdentity(tenant, "subject", GovernanceActorKind.Human, "subject");
        var permission = new GovernancePermission(
            GovernanceActions.ManageExecution, GovernanceResourceKind.ExecutionEntity, "goal.submit");
        var grant = new ExecutionScopeGrant(identity,
            permissions: allowed ? [permission] : [],
            resourceBoundaries: [new GovernanceResourceBoundary(GovernanceResourceKind.ExecutionEntity, "goal.submit")]);
        var scope = await new ScopeManager(new IdentityAccessor(identity), new GrantResolver(grant))
            .ResolveForExecutionAsync(tenant, "subject", execution);
        var context = new ExecutionScopeContext();
        using var lease = context.Enter(scope);
        var audit = new InMemoryAuditEventStore();
        var engine = new StaticPolicyEngine([], [], [new GovernancePolicy("allow", [
            new GovernancePolicyRule("allow", permission, PolicyEffect.Allow, "Allowed")])]);
        var executor = new GovernedOperationExecutor(
            new AuthorisationService(engine, new ExecutionGraphAuthorisationAuditSink(new InMemoryExecutionGraph(), audit)),
            audit);
        var store = new RecordingStore();
        var service = new GoalSubmissionService(context, executor, store);
        if (allowed)
        {
            var result = await service.SubmitAsync("Prepare a report", execution);
            Assert.Equal(execution, result.ExecutionId);
            Assert.Equal(tenant, store.Submission!.TenantId);
            Assert.Equal("subject", store.Submission.SubjectId);
        }
        else
        {
            await Assert.ThrowsAsync<AuthorisationDeniedException>(async () =>
                await service.SubmitAsync("Prepare a report", execution));
            Assert.Null(store.Submission);
        }

        Assert.NotEmpty(await audit.GetExecutionEventsAsync(tenant, execution));
    }

    [Fact]
    public async Task AuditFailurePreventsSubmission()
    {
        var tenant = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var identity = new ExecutionIdentity(tenant, "subject", GovernanceActorKind.Human, "subject");
        var permission = new GovernancePermission(
            GovernanceActions.ManageExecution, GovernanceResourceKind.ExecutionEntity, "goal.submit");
        var scope = await new ScopeManager(new IdentityAccessor(identity), new GrantResolver(
            new ExecutionScopeGrant(identity, permissions: [permission],
                resourceBoundaries: [new GovernanceResourceBoundary(GovernanceResourceKind.ExecutionEntity, "goal.submit")])))
            .ResolveForExecutionAsync(tenant, "subject", execution);
        var context = new ExecutionScopeContext();
        using var lease = context.Enter(scope);
        var engine = new StaticPolicyEngine([], [], [new GovernancePolicy("allow", [
            new GovernancePolicyRule("allow", permission, PolicyEffect.Allow, "Allowed")])]);
        var store = new RecordingStore();
        var service = new GoalSubmissionService(context,
            new GovernedOperationExecutor(new AuthorisationService(engine, new FailingAuditSink()), new InMemoryAuditEventStore()),
            store);
        await Assert.ThrowsAsync<AuthorisationAuditException>(async () =>
            await service.SubmitAsync("Prepare a report", execution));
        Assert.Null(store.Submission);
    }

    private sealed class IdentityAccessor(ExecutionIdentity identity) : ITrustedExecutionIdentityAccessor
    {
        public ValueTask<ExecutionIdentity?> GetCurrentIdentityAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ExecutionIdentity?>(identity);
    }

    private sealed class GrantResolver(ExecutionScopeGrant grant) : IExecutionScopeGrantResolver
    {
        public ValueTask<ExecutionScopeGrant?> ResolveAsync(ExecutionIdentity identity, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ExecutionScopeGrant?>(grant);
    }

    private sealed class FailingAuditSink : IAuthorisationAuditSink
    {
        public ValueTask WriteAsync(AuthorisationDecision decision, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new InvalidOperationException("Audit unavailable."));
    }

    private sealed class RecordingStore : IGoalWorkStore
    {
        public GoalSubmissionRecord? Submission { get; private set; }
        public ValueTask<GoalWorkItem> SubmitAsync(GoalSubmissionRecord submission, CancellationToken cancellationToken = default)
        {
            Submission = submission;
            return ValueTask.FromResult(new GoalWorkItem(
                Guid.NewGuid(), submission.TenantId, submission.ExecutionId, submission.OperationId, submission.GoalId,
                submission.TaskId, submission.SubjectId, submission.ActorId, submission.ContentSha256,
                submission.SubmittedAt, GoalWorkStatus.Pending, 0, null, null, null, null));
        }

        public ValueTask<GoalWorkItem?> ClaimNextAsync(string workerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<GoalWorkItem?> GetAsync(Guid tenantId, Guid workId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> MarkDispatchStartedAsync(Guid workId, Guid leaseToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> CompleteAsync(Guid workId, Guid leaseToken, string responseSha256, ProtectedGoalResponse response, string providerId, string modelId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<StoredGoalResponse?> GetResponseAsync(Guid tenantId, Guid executionId, string subjectId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> FailAsync(Guid workId, Guid leaseToken, string errorCode, bool uncertain, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> ReleaseBeforeDispatchAsync(Guid workId, Guid leaseToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
