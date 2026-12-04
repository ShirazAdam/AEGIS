using Aegis.DataContext;

namespace Aegis.Governance;

public sealed class GovernanceDataAuthorisation : IDataAuthorisation
{
    private readonly ICurrentExecutionScopeAccessor _executionScopeAccessor;
    private readonly IAuthorisationService _authorisationService;
    private readonly CapabilityGuard _capabilityGuard;

    public GovernanceDataAuthorisation(
        ICurrentExecutionScopeAccessor executionScopeAccessor,
        IAuthorisationService authorisationService)
    {
        _executionScopeAccessor = executionScopeAccessor ?? throw new ArgumentNullException(nameof(executionScopeAccessor));
        _authorisationService = authorisationService ?? throw new ArgumentNullException(nameof(authorisationService));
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

        return new DataAuthorisationDecision(
            request.Scope,
            request.Operation,
            isAllowed,
            allowedSources,
            allowedAssetIds,
            allowedFields,
            maximumClassification);
    }

    private static string DataSourceResourceId(DataSourceReference source) =>
        $"{source.Kind}:{source.ConnectorId.Length}:{source.ConnectorId}:{source.SourceId.Length}:{source.SourceId}";
}
