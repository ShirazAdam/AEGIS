using Aegis.Audit;
using Aegis.Orchestration;
using Orleans;
using Orleans.Runtime;

namespace Aegis.Orleans;

[GenerateSerializer]
public sealed class GoalDispatchState
{
    [Id(0)] public Guid TenantId { get; set; }
    [Id(1)] public Guid ExecutionId { get; set; }
    [Id(2)] public Guid WorkId { get; set; }
    [Id(3)] public Guid GoalId { get; set; }
    [Id(4)] public Guid TaskId { get; set; }
    [Id(5)] public Guid LeaseToken { get; set; }
    [Id(6)] public int Attempt { get; set; }
    [Id(7)] public DateTimeOffset RecordedAt { get; set; }
}

public sealed class GoalDispatchGrain(
    [PersistentState("goalDispatch", "AegisRuntime")] IPersistentState<GoalDispatchState> state,
    IRuntimeOperationAuthorizer authorizer,
    IGoalWorkStore workStore) : Grain, IGoalDispatchGrain
{
    public async Task RecordClaimedWorkAsync(
        Guid tenantId,
        Guid executionId,
        Guid workId,
        Guid leaseToken)
    {
        var (keyTenantId, keyWorkId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        if (tenantId == Guid.Empty || tenantId != keyTenantId ||
            executionId == Guid.Empty || workId == Guid.Empty || workId != keyWorkId ||
            leaseToken == Guid.Empty)
        {
            throw new InvalidOperationException("The goal dispatch request does not match its tenant-scoped grain key.");
        }

        await authorizer.ExecuteAsync(
            tenantId,
            executionId,
            RuntimeEntityKind.GoalDispatch,
            workId,
            write: true,
            async cancellationToken =>
            {
                var work = await workStore.GetAsync(tenantId, workId, cancellationToken);
                if (work is null ||
                    work.ExecutionId != executionId ||
                    work.Status != GoalWorkStatus.Leased ||
                    work.LeaseToken != leaseToken ||
                    work.LeaseUntil is not { } leaseUntil ||
                    leaseUntil <= DateTimeOffset.UtcNow)
                {
                    throw new InvalidOperationException("The claimed goal work lease is missing, expired or no longer current.");
                }

                var current = state.State;
                if (current.WorkId == workId && current.LeaseToken == leaseToken)
                {
                    return true;
                }

                state.State.TenantId = tenantId;
                state.State.ExecutionId = executionId;
                state.State.WorkId = workId;
                state.State.GoalId = work.GoalId;
                state.State.TaskId = work.TaskId;
                state.State.LeaseToken = leaseToken;
                state.State.Attempt = work.Attempt;
                state.State.RecordedAt = DateTimeOffset.UtcNow;
                await state.WriteStateAsync();
                return true;
            });
    }
}
