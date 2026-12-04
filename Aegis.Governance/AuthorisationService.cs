using Aegis.DataContext;

namespace Aegis.Governance;

public sealed class AuthorisationService : IAuthorisationService
{
    private readonly IPolicyEngine _policyEngine;
    private readonly IAuthorisationAuditSink _auditSink;
    private readonly ScopeGuard _scopeGuard;

    public AuthorisationService(
        IPolicyEngine policyEngine,
        IAuthorisationAuditSink auditSink,
        ScopeGuard? scopeGuard = null)
    {
        _policyEngine = policyEngine ?? throw new ArgumentNullException(nameof(policyEngine));
        _auditSink = auditSink ?? throw new ArgumentNullException(nameof(auditSink));
        _scopeGuard = scopeGuard ?? new ScopeGuard();
    }

    public async ValueTask<AuthorisationDecision> AuthoriseAsync(
        AuthorisationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        PolicyEvaluationResult? evaluation = null;
        var deniedReason = _scopeGuard.GetDenialReason(request);
        if (deniedReason is null)
        {
            try
            {
                evaluation = await _policyEngine.EvaluateAsync(
                    new PolicyEvaluationRequest(request),
                    cancellationToken);
                ArgumentNullException.ThrowIfNull(evaluation);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                evaluation = new PolicyEvaluationResult(PolicyEffect.Deny, "PolicyEvaluationFailed");
            }
        }

        var allowed = deniedReason is null && evaluation!.Effect == PolicyEffect.Allow;
        var reasonCode = deniedReason ?? evaluation!.ReasonCode;
        var maximumClassification = evaluation?.MaximumDataClassification is { } policyCeiling
            ? (DataClassification)Math.Min(
                (int)request.Scope.MaximumDataClassification,
                (int)policyCeiling)
            : request.Scope.MaximumDataClassification;
        var decision = new AuthorisationDecision(
            Guid.NewGuid(),
            request,
            allowed,
            evaluation?.PolicyId,
            reasonCode,
            DateTimeOffset.UtcNow,
            maximumClassification);

        try
        {
            await _auditSink.WriteAsync(decision, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new AuthorisationAuditException(exception);
        }

        return decision;
    }
}
