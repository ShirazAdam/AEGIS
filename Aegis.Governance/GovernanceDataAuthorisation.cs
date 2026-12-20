using Aegis.DataContext;
using Aegis.Audit;

namespace Aegis.Governance;

public sealed class GovernanceDataAuthorisation : IDataAuthorisation, IExecutionScopedDataAccessAuthoriser
{
    private readonly ICurrentExecutionScopeAccessor _executionScopeAccessor;
    private readonly IAuthorisationService _authorisationService;
    private readonly CapabilityGuard _capabilityGuard;
    private readonly IAuditEventStore _auditEventStore;

    public GovernanceDataAuthorisation(
        ICurrentExecutionScopeAccessor executionScopeAccessor,
        IAuthorisationService authorisationService,
        IAuditEventStore auditEventStore)
    {
        _executionScopeAccessor = executionScopeAccessor ?? throw new ArgumentNullException(nameof(executionScopeAccessor));
        _authorisationService = authorisationService ?? throw new ArgumentNullException(nameof(authorisationService));
        _auditEventStore = auditEventStore ?? throw new ArgumentNullException(nameof(auditEventStore));
        _capabilityGuard = new CapabilityGuard(authorisationService);
    }

    public ValueTask<AuthorisationDecision> AuthoriseResourceAsync(
        ExecutionScope scope,
        GovernanceResource resource,
        string action,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default) =>
        _authorisationService.AuthoriseAsync(
            new AuthorisationRequest(scope, action, resource, executionNodeId),
            cancellationToken);

    public async ValueTask<DataAuthorisationDecision> AuthoriseAsync(
        DataAuthorisationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var currentScope = await _executionScopeAccessor.GetCurrentScopeAsync(cancellationToken);
        var scope = currentScope is not null &&
                    currentScope.TenantId == request.Scope.TenantId &&
                    StringComparer.Ordinal.Equals(currentScope.SubjectId, request.Scope.SubjectId)
            ? currentScope
            : ExecutionScope.Denied(request.Scope.TenantId, request.Scope.SubjectId);

        return await AuthoriseCoreAsync(request, scope, cancellationToken);
    }

    public async ValueTask<DataAuthorisationDecision> AuthoriseAsync(
        DataAuthorisationRequest request,
        ExecutionScope scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();
        if (!scope.IsAuthenticated ||
            scope.TenantId != request.Scope.TenantId ||
            !StringComparer.Ordinal.Equals(scope.SubjectId, request.Scope.SubjectId))
        {
            throw new InvalidOperationException(
                "An authenticated execution scope matching the data request tenant and subject is required.");
        }

        return await AuthoriseCoreAsync(request, scope, cancellationToken);
    }

    private async ValueTask<DataAuthorisationDecision> AuthoriseCoreAsync(
        DataAuthorisationRequest request,
        ExecutionScope scope,
        CancellationToken cancellationToken)
    {
        var allowedSources = new HashSet<DataSourceReference>();
        var allowedAssetIds = new HashSet<Guid>();
        var allowedFields = new HashSet<DataFieldReference>();
        var classificationCeilings = new List<DataClassification>();

        if (request.Operation == DataAccessOperation.Discover)
        {
            foreach (var source in request.Sources)
            {
                var decision = await _capabilityGuard.AuthoriseAsync(
                    scope,
                    Capability.DiscoverDataSources,
                    new GovernanceResource(
                        scope.TenantId,
                        GovernanceResourceKind.DataSource,
                        DataSourceResourceId(source),
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["connectorId"] = source.ConnectorId,
                            ["sourceKind"] = source.Kind.ToString()
                        }),
                    cancellationToken: cancellationToken);
                if (decision.IsAllowed)
                {
                    allowedSources.Add(source);
                    classificationCeilings.Add(decision.MaximumDataClassification);
                }
            }
        }
        else
        {
            foreach (var assetId in request.AssetIds)
            {
                var decision = await _capabilityGuard.AuthoriseAsync(
                    scope,
                    Capability.GenerateDataContext,
                    new GovernanceResource(
                        scope.TenantId,
                        GovernanceResourceKind.DataAsset,
                        assetId.ToString("D")),
                    cancellationToken: cancellationToken);
                if (decision.IsAllowed)
                {
                    allowedAssetIds.Add(assetId);
                    classificationCeilings.Add(decision.MaximumDataClassification);
                }
            }

            foreach (var field in request.Fields)
            {
                if (!allowedAssetIds.Contains(field.AssetId))
                {
                    continue;
                }

                var decision = await _capabilityGuard.AuthoriseAsync(
                    scope,
                    Capability.ReadDataField,
                    new GovernanceResource(
                        scope.TenantId,
                        GovernanceResourceKind.DataField,
                        $"{field.AssetId:D}/{field.FieldId:D}"),
                    cancellationToken: cancellationToken);
                if (decision.IsAllowed)
                {
                    allowedFields.Add(field);
                    classificationCeilings.Add(decision.MaximumDataClassification);
                }
            }
        }

        var isAllowed = allowedSources.Count > 0 || allowedAssetIds.Count > 0 || allowedFields.Count > 0;
        var maximumClassification = classificationCeilings.Count == 0
            ? DataClassification.Public
            : classificationCeilings.Min();

        var result = new DataAuthorisationDecision(
            request.Scope,
            request.Operation,
            isAllowed,
            allowedSources,
            allowedAssetIds,
            allowedFields,
            maximumClassification);
        await AuditDataRequestAsync(request, scope, result, cancellationToken);
        return result;
    }

    private async ValueTask AuditDataRequestAsync(
        DataAuthorisationRequest request,
        ExecutionScope scope,
        DataAuthorisationDecision decision,
        CancellationToken cancellationToken)
    {
        var anyResource = false;
        foreach (var source in request.Sources)
        {
            anyResource = true;
            await AppendDataAccessEventAsync(
                request.Operation,
                "DataSource",
                DataSourceResourceId(source),
                decision.AllowedSources.Contains(source),
                scope,
                cancellationToken);
        }

        foreach (var assetId in request.AssetIds)
        {
            anyResource = true;
            await AppendDataAccessEventAsync(
                request.Operation,
                "DataAsset",
                assetId.ToString("D"),
                decision.AllowedAssetIds.Contains(assetId),
                scope,
                cancellationToken);
        }

        foreach (var field in request.Fields)
        {
            anyResource = true;
            await AppendDataAccessEventAsync(
                request.Operation,
                "DataField",
                $"{field.AssetId:D}/{field.FieldId:D}",
                decision.AllowedFields.Contains(field),
                scope,
                cancellationToken);
        }

        if (!anyResource)
        {
            await AppendDataAccessEventAsync(
                request.Operation,
                "DataContextRequest",
                request.Operation.ToString(),
                decision.IsAllowed,
                scope,
                cancellationToken);
        }
    }

    private ValueTask<AuditEvent> AppendDataAccessEventAsync(
        DataAccessOperation operation,
        string resourceKind,
        string resourceId,
        bool allowed,
        ExecutionScope scope,
        CancellationToken cancellationToken)
    {
        var operationId = Guid.NewGuid();
        var auditEvent = new DataAccessEvent(
            operation.ToString(),
            resourceKind,
            resourceId,
            allowed,
            allowed ? "Allowed" : "Denied",
            operationId).ToAuditEvent(
                scope.TenantId,
                scope.ExecutionId,
                scope.ActorId);
        return _auditEventStore.AppendAsync(auditEvent, cancellationToken);
    }

    private static string DataSourceResourceId(DataSourceReference source) =>
        $"{source.Kind}:{source.ConnectorId.Length}:{source.ConnectorId}:{source.SourceId.Length}:{source.SourceId}";
}
