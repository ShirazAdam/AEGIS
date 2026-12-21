using Aegis.Persistence;

namespace Aegis.Api;

public sealed record GraphOutboxRequeueRequest(Guid DeadLetterToken);
public sealed record GraphOutboxRetentionRequest(int MinimumAgeDays, int BatchSize);

internal static class GraphOutboxOperatorEndpoints
{
    public static void MapGraphOutboxOperators(this WebApplication app)
    {
        var tenants = GraphOutboxBackgroundService.ReadTenantAllowlist(app.Configuration).ToHashSet();
        var group = app.MapGroup("/api/operator/outbox").RequireAuthorization();
        group.MapGet("/dead-letters", (int? limit, HttpContext context, OperatorAuthorisation authorised,
            SqlServerGraphOutboxOperations store, CancellationToken token) =>
        {
            if (limit is < 1 or > 100)
            {
                return ValueTask.FromResult(Results.BadRequest(new { error = "Limit must be between 1 and 100." }));
            }
            return authorised.RunAsync("outbox.inspect", Guid.NewGuid(), context, async (identity, ct) =>
                !tenants.Contains(identity.TenantId) ? Results.Forbid() :
                    Results.Ok(await store.ListAsync(identity.TenantId, limit ?? 50, ct)), token);
        });
        group.MapPost("/{outboxId:guid}/requeue", (Guid outboxId, GraphOutboxRequeueRequest request,
            HttpContext context, OperatorAuthorisation authorised, SqlServerGraphOutboxOperations store,
            CancellationToken token) =>
        {
            if (outboxId == Guid.Empty || request.DeadLetterToken == Guid.Empty)
            {
                return ValueTask.FromResult(Results.BadRequest(new { error = "Provide an outbox ID and dead-letter token." }));
            }
            return authorised.RunAsync("outbox.requeue", outboxId, context, async (identity, ct) =>
            {
                if (!tenants.Contains(identity.TenantId))
                {
                    return Results.Forbid();
                }
                return await store.RequeueAsync(identity.TenantId, outboxId, request.DeadLetterToken, identity.ActorId, ct)
                    ? Results.Ok() : Results.Conflict(new { error = "The dead-letter token is no longer current." });
            }, token);
        });
        if (app.Configuration.GetValue<bool>("Aegis:GraphOutbox:RetentionEnabled"))
        {
            group.MapPost("/retention", (GraphOutboxRetentionRequest request, HttpContext context,
                OperatorAuthorisation authorised, SqlServerGraphOutboxOperations store, CancellationToken token) =>
            {
                if (request.MinimumAgeDays is < 7 or > 3650 || request.BatchSize is < 1 or > 100)
                {
                    return ValueTask.FromResult(Results.BadRequest(new { error = "Set an age of 7 to 3650 days and a batch of 1 to 100." }));
                }
                return authorised.RunAsync("outbox.retention", Guid.NewGuid(), context, async (identity, ct) =>
                    !tenants.Contains(identity.TenantId) ? Results.Forbid() :
                        Results.Ok(new { removed = await store.PruneDeliveredAsync(
                            identity.TenantId, request.MinimumAgeDays, request.BatchSize, identity.ActorId, ct) }), token);
            });
        }
    }
}
