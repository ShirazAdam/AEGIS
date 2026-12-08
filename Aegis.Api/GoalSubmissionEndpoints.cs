using Aegis.Governance;
using Aegis.Orchestration;
using Microsoft.AspNetCore.Authorization;

namespace Aegis.Api;

public sealed record SubmitGoalRequest(string Goal);

public static class GoalSubmissionEndpoints
{
    public static void MapGoalSubmission(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapPost(
                "/api/goals",
                async (
                    SubmitGoalRequest request,
                    HttpContext httpContext,
                    ITrustedExecutionIdentityAccessor identityAccessor,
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

                    var identity = await identityAccessor.GetCurrentIdentityAsync(cancellationToken);
                    if (identity is null)
                    {
                        return Results.Unauthorized();
                    }

                    var idempotencyHeader = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault();
                    var operationId = Guid.NewGuid();
                    if (idempotencyHeader is not null &&
                        (!Guid.TryParse(idempotencyHeader, out operationId) || operationId == Guid.Empty))
                    {
                        return Results.BadRequest(new { error = "Idempotency-Key must be a non-empty GUID." });
                    }

                    var scope = await scopeManager.ResolveForExecutionAsync(
                        identity.TenantId,
                        identity.SubjectId,
                        operationId,
                        cancellationToken);
                    using var scopeLease = scopeContext.Enter(scope);
                    try
                    {
                        var result = await submissions.SubmitAsync(
                            request.Goal,
                            operationId,
                            cancellationToken);
                        return Results.Accepted(value: result);
                    }
                    catch (AuthorisationDeniedException)
                    {
                        return Results.Forbid();
                    }
                })
            .RequireAuthorization();
    }
}
