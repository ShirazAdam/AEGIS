using System.Security.Cryptography;
using System.Text;
using Aegis.Governance;

namespace Aegis.Orchestration;

public sealed class GoalResponseService(
    ICurrentExecutionScopeAccessor scopes,
    IGovernedOperationExecutor operations,
    IGoalWorkStore store,
    IGoalResponseProtector protector)
{
    public async ValueTask<string?> GetAsync(Guid executionId, CancellationToken cancellationToken = default)
    {
        if (executionId == Guid.Empty)
        {
            throw new ArgumentException("An execution identifier is required.", nameof(executionId));
        }

        var scope = await scopes.GetCurrentScopeAsync(cancellationToken);
        if (scope is null || scope.ExecutionId != executionId ||
            scope.IsAuthenticated && scope.ActorKind != GovernanceActorKind.Human)
        {
            throw new InvalidOperationException("An authenticated human execution scope is required.");
        }

        return await operations.ExecuteDataAsync(
            scope,
            new GovernanceResource(scope.TenantId, GovernanceResourceKind.ExecutionEntity, "goal.response"),
            async token =>
            {
                var stored = await store.GetResponseAsync(scope.TenantId, executionId, scope.SubjectId, token);
                if (stored is null)
                {
                    return null;
                }

                if (stored.ExecutionId != executionId)
                {
                    throw new InvalidOperationException("The response does not belong to the requested execution.");
                }

                var plaintext = protector.Unprotect(scope.TenantId, executionId, stored.WorkId, stored.Response);
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plaintext)));
                if (!StringComparer.OrdinalIgnoreCase.Equals(hash, stored.ResponseSha256))
                {
                    throw new InvalidOperationException("The response does not match its recorded digest.");
                }

                return plaintext;
            },
            cancellationToken: cancellationToken);
    }
}
