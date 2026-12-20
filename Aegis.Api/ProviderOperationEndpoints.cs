using Aegis.Agents;
using Aegis.Audit;
using Aegis.Governance;
using Aegis.Persistence;

namespace Aegis.Api;

public sealed record ResolveProviderOperationRequest(string Disposition, string EvidenceSha256);
public sealed record ProviderRetentionRequest(int MinimumAgeDays, int BatchSize);

internal sealed class OperatorAuthorisation(
    ExecutionIdentityAccessor identities, IAuditEventStore audit, IScopeManager scopes,
    IAuthorisationService authorisation)
{
    public async ValueTask<IResult> RunAsync(string resource, Guid executionId, HttpContext context,
        Func<ExecutionIdentity, CancellationToken, ValueTask<IResult>> operation, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        var identity = await GoalSubmissionEndpoints.ResolveIdentityAsync(identities, audit, resource, token);
        if (identity is null)
        {
            return Results.Unauthorized();
        }

        var scope = await scopes.ResolveForExecutionAsync(identity.TenantId, identity.SubjectId, executionId, token);
        var decision = await authorisation.AuthoriseAsync(new(scope, "operations.admin",
            new GovernanceResource(identity.TenantId, GovernanceResourceKind.ExecutionEntity, resource)), token);
        return decision.IsAllowed ? await operation(identity, token) : Results.Forbid();
    }
}

internal static class ProviderOperationEndpoints
{
    public static void MapProviderOperations(this WebApplication app)
    {
        var group = app.MapGroup("/api/operator/provider").RequireAuthorization();
        const string operation = "/{executionId:guid}/{operationId:guid}";
        group.MapGet(operation, (Guid executionId, Guid operationId, HttpContext context,
            OperatorAuthorisation authorisation, SqlServerProviderOperations store, CancellationToken token) =>
        {
            if (executionId == Guid.Empty || operationId == Guid.Empty)
            {
                return ValueTask.FromResult(Results.BadRequest());
            }
            return authorisation.RunAsync("provider.inspect", executionId, context, async (identity, ct) =>
            {
                var result = await store.InspectAsync(new(identity.TenantId, executionId, operationId), ct);
                return result is null ? Results.NotFound() : Results.Ok(result);
            }, token);
        });

        group.MapPost(operation + "/resolution", (Guid executionId, Guid operationId,
            ResolveProviderOperationRequest request, HttpContext context, OperatorAuthorisation authorisation,
            SqlServerProviderOperations store, CancellationToken token) =>
        {
            if (executionId == Guid.Empty || operationId == Guid.Empty ||
                !Enum.TryParse<ProviderOperatorDisposition>(request.Disposition, out var disposition) ||
                disposition.ToString() != request.Disposition || !AuditEventIntegrity.IsHash(request.EvidenceSha256))
            {
                return ValueTask.FromResult(Results.BadRequest(new { error = "Provide a named disposition and SHA-256 evidence digest." }));
            }
            return authorisation.RunAsync("provider.resolve", executionId, context, async (identity, ct) =>
            {
                var result = await store.ResolveAsync(new(identity.TenantId, executionId, operationId), disposition,
                    request.EvidenceSha256, identity.ActorId, ct);
                return result switch
                {
                    ProviderResolutionResult.Recorded or ProviderResolutionResult.AlreadyRecorded =>
                        Results.Ok(new { outcome = result.ToString() }),
                    ProviderResolutionResult.NotFound => Results.NotFound(),
                    _ => Results.Conflict(new { error = "The operation is not parked, is leased, or conflicts with recorded evidence." })
                };
            }, token);
        });

        if (app.Configuration.GetValue<bool>("Aegis:ProviderOperations:RetentionEnabled"))
        {
            group.MapPost("/retention", (ProviderRetentionRequest request, HttpContext context,
                OperatorAuthorisation authorisation, SqlServerProviderOperations store, CancellationToken token) =>
            {
                if (request.MinimumAgeDays is < 30 or > 3650 || request.BatchSize is < 1 or > 100)
                {
                    return ValueTask.FromResult(Results.BadRequest(new { error = "Set an age of 30 to 3650 days and a batch of 1 to 100." }));
                }
                return authorisation.RunAsync("provider.retention", Guid.NewGuid(), context, async (identity, ct) =>
                    Results.Ok(new { removed = await store.PruneCompletedAsync(
                        identity.TenantId, request.MinimumAgeDays, request.BatchSize, identity.ActorId, ct) }), token);
            });
        }
    }
}
