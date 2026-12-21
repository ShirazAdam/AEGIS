using Aegis.Audit;
using Aegis.Governance;
using Aegis.Observability;
using Aegis.Orchestration;
using Microsoft.AspNetCore.Authorization;

namespace Aegis.Api;

public sealed record SubmitGoalRequest(string Goal);

public static class GoalSubmissionEndpoints
{
    // Rejections occur before a tenant, execution or actor can be trusted.
    private static readonly Guid RejectionAuditTenantId = new("acdf0d2b-6e9a-4bfc-a0aa-cab9fcbaa541");
    private static readonly Guid RejectionAuditExecutionId = new("6aa4b6d6-14e9-4c15-850c-ad435a9ac876");

    public static void MapGoalSubmission(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapPost(
                "/api/goals",
                async (
                    SubmitGoalRequest request,
                    HttpContext httpContext,
                    ExecutionIdentityAccessor identityAccessor,
                    IAuditEventStore audit,
                    IScopeManager scopeManager,
                    ExecutionScopeContext scopeContext,
                    GoalSubmissionService submissions,
                    CancellationToken cancellationToken) =>
                {
                    if (request is null ||
                        string.IsNullOrWhiteSpace(request.Goal) ||
                        request.Goal.Length > 16_384)
                    {
                        return Results.BadRequest(new { error = "Goal text must contain between 1 and 16384 characters." });
                    }

                    var identity = await ResolveIdentityAsync(identityAccessor, audit, "goal.submit", cancellationToken);
                    if (identity is null)
                    {
                        return Results.Unauthorized();
                    }

                    var idempotencyHeader = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault();
                    if (httpContext.Request.Headers["Idempotency-Key"].Count != 1 ||
                        !Guid.TryParse(idempotencyHeader, out var operationId) ||
                        operationId == Guid.Empty)
                    {
                        return Results.BadRequest(new { error = "Provide one Idempotency-Key header containing a non-empty GUID." });
                    }

                    var scope = await scopeManager.ResolveForExecutionAsync(
                        identity.TenantId,
                        identity.SubjectId,
                        operationId,
                        cancellationToken);
                    using var scopeLease = scopeContext.Enter(scope);
                    try
                    {
                        using var telemetry = OperationalTelemetry.Start("goal.queue.submit");
                        var result = await submissions.SubmitAsync(
                            request.Goal,
                            operationId,
                            cancellationToken);
                        telemetry.Complete("accepted");
                        return Results.Accepted(value: result);
                    }
                    catch (AuthorisationDeniedException)
                    {
                        return Results.Forbid();
                    }
                })
            .RequireAuthorization();

        app.MapGet(
                "/api/goals/{executionId:guid}/response",
                async (
                    Guid executionId,
                    HttpContext httpContext,
                    ExecutionIdentityAccessor identityAccessor,
                    IAuditEventStore audit,
                    IScopeManager scopeManager,
                    ExecutionScopeContext scopeContext,
                    GoalResponseService responses,
                    CancellationToken cancellationToken) =>
                {
                    if (executionId == Guid.Empty)
                    {
                        return Results.BadRequest();
                    }

                    var identity = await ResolveIdentityAsync(identityAccessor, audit, "goal.response", cancellationToken);
                    if (identity is null)
                    {
                        return Results.Unauthorized();
                    }

                    var scope = await scopeManager.ResolveForExecutionAsync(
                        identity.TenantId, identity.SubjectId, executionId, cancellationToken);
                    using var scopeLease = scopeContext.Enter(scope);
                    try
                    {
                        var response = await responses.GetAsync(executionId, cancellationToken);
                        httpContext.Response.Headers.CacheControl = "no-store";
                        return response is null ? Results.NotFound() : Results.Ok(new { response });
                    }
                    catch (AuthorisationDeniedException)
                    {
                        return Results.Forbid();
                    }
                })
            .RequireAuthorization();
    }

    internal static async ValueTask<ExecutionIdentity?> ResolveIdentityAsync(
        ExecutionIdentityAccessor identityAccessor,
        IAuditEventStore audit,
        string operation,
        CancellationToken cancellationToken)
    {
        var (identity, rejection) = identityAccessor.GetCurrentIdentity(cancellationToken);
        if (rejection is { } reason)
        {
            await audit.AppendAsync(AuditEvent.CreateObserved(
                Guid.NewGuid(),
                RejectionAuditTenantId,
                RejectionAuditExecutionId,
                AuditEventKind.Governance,
                "ExecutionIdentityRejected",
                "unverified",
                DateTimeOffset.UtcNow,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["operation"] = operation,
                    ["reasonCode"] = reason.ToString()
                }), cancellationToken);
        }

        return identity;
    }
}
