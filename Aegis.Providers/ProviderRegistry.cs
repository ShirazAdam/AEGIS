using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aegis.Agents;
using Aegis.Audit;
using Aegis.DataContext;
using Aegis.Governance;

namespace Aegis.Providers;

public sealed class ProviderRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, RegisteredProvider> _providers = new(StringComparer.Ordinal);

    public ProviderRegistry(IEnumerable<IExecutionProvider>? providers = null)
    {
        foreach (var provider in providers ?? [])
        {
            Register(provider);
        }
    }

    public void Register(IExecutionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var providerId = ValidateIdentifier(provider.ProviderId, 64);
        var capabilities = provider.Capabilities
            ?? throw new ArgumentException("Execution providers must advertise capabilities.", nameof(provider));
        if (!StringComparer.Ordinal.Equals(providerId, capabilities.ProviderId))
        {
            throw new ArgumentException("Provider identity must match its advertised capabilities.", nameof(provider));
        }

        lock (_gate)
        {
            if (!_providers.TryAdd(providerId, new RegisteredProvider(provider, capabilities)))
            {
                throw new InvalidOperationException($"Provider '{providerId}' is already registered.");
            }
        }
    }

    public IReadOnlyList<ProviderCapabilities> Discover() =>
        SnapshotProviders()
            .Select(registration => registration.Capabilities)
            .OrderBy(capabilities => capabilities.ProviderId, StringComparer.Ordinal)
            .ToArray();

    public bool TryGetCapabilities(string providerId, out ProviderCapabilities? capabilities)
    {
        ValidateIdentifier(providerId, 64);
        lock (_gate)
        {
            if (_providers.TryGetValue(providerId, out var registration))
            {
                capabilities = registration.Capabilities;
                return true;
            }
        }

        capabilities = null;
        return false;
    }

    internal RegisteredProvider GetProvider(string providerId)
    {
        ValidateIdentifier(providerId, 64);
        lock (_gate)
        {
            return _providers.TryGetValue(providerId, out var registration)
                ? registration
                : throw new KeyNotFoundException($"Provider '{providerId}' is not registered.");
        }
    }

    private RegisteredProvider[] SnapshotProviders()
    {
        lock (_gate)
        {
            return _providers.Values.ToArray();
        }
    }

    internal static string ValidateIdentifier(
        string providerId,
        int maximumLength,
        bool allowSlash = false)
    {
        if (string.IsNullOrWhiteSpace(providerId) ||
            providerId.Length > maximumLength ||
            providerId.Any(character =>
                !(char.IsAsciiLetterOrDigit(character) ||
                  character is '.' or '_' or '-' or ':' ||
                  allowSlash && character == '/')))
        {
            throw new ArgumentException("The identifier is invalid or exceeds its supported length.", nameof(providerId));
        }

        return providerId;
    }

    internal static string ValidateModelId(string modelId) =>
        ValidateIdentifier(modelId, 191, allowSlash: true);

    internal sealed record RegisteredProvider(
        IExecutionProvider Provider,
        ProviderCapabilities Capabilities);
}

public sealed class ProviderExecutionException : Exception
{
    public Guid OperationId { get; }
    public string ProviderId { get; }
    public ProviderExecutionOutcome Outcome { get; }
    public string ErrorCode { get; }

    public ProviderExecutionException(
        Guid operationId,
        string providerId,
        ProviderExecutionOutcome outcome,
        string errorCode,
        string message,
        Exception? innerException = null)
        : base(message, innerException)
    {
        if (operationId == Guid.Empty)
        {
            throw new ArgumentException("An operation identifier is required.", nameof(operationId));
        }

        if (outcome == ProviderExecutionOutcome.Completed || !Enum.IsDefined(outcome))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome));
        }

        ProviderRegistry.ValidateIdentifier(providerId, 64);
        ProviderRegistry.ValidateIdentifier(errorCode, 128);
        OperationId = operationId;
        ProviderId = providerId;
        Outcome = outcome;
        ErrorCode = errorCode;
    }
}

public sealed class ProviderAgentDelegation(IScopeManager scopeManager)
{
    internal IScopeManager ScopeManager { get; } =
        scopeManager ?? throw new ArgumentNullException(nameof(scopeManager));
}

public sealed class ProviderExecutionService
{
    private const int MaximumRetainedOperations = 100_000;
    private readonly object _operationGate = new();
    private readonly HashSet<ProviderOperationKey> _operations = [];
    private readonly ProviderRegistry _registry;
    private readonly ICurrentExecutionScopeAccessor _scopeAccessor;
    private readonly IGovernedOperationExecutor _operationExecutor;
    private readonly IAuditEventStore _auditEventStore;
    private readonly IDataContextProvider? _dataContextProvider;
    private readonly IScopeManager? _scopeManager;

    public ProviderExecutionService(
        ProviderRegistry registry,
        ICurrentExecutionScopeAccessor scopeAccessor,
        IGovernedOperationExecutor operationExecutor,
        IAuditEventStore auditEventStore,
        IDataContextProvider? dataContextProvider = null,
        ProviderAgentDelegation? delegation = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _scopeAccessor = scopeAccessor ?? throw new ArgumentNullException(nameof(scopeAccessor));
        _operationExecutor = operationExecutor ?? throw new ArgumentNullException(nameof(operationExecutor));
        _auditEventStore = auditEventStore ?? throw new ArgumentNullException(nameof(auditEventStore));
        _dataContextProvider = dataContextProvider;
        _scopeManager = delegation?.ScopeManager;
    }

    public ValueTask<ProviderExecutionResponse> ExecuteAsync(
        string providerId,
        string modelId,
        string agentId,
        AegisAgentRole agentRole,
        string instructions,
        AgentInvocationRequest invocation,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(
            providerId,
            modelId,
            agentId,
            agentRole,
            instructions,
            invocation,
            ProviderConversationHistory.Empty,
            cancellationToken);

    /// <summary>
    /// Executes one provider request with prior conversation turns already selected for this route. The history is
    /// covered by the audited input hash, and its turn count and content hash (never its content) are audited.
    /// </summary>
    public async ValueTask<ProviderExecutionResponse> ExecuteAsync(
        string providerId,
        string modelId,
        string agentId,
        AegisAgentRole agentRole,
        string instructions,
        AgentInvocationRequest invocation,
        ProviderConversationHistory history,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(history);
        cancellationToken.ThrowIfCancellationRequested();
        var scope = await _scopeAccessor.GetCurrentScopeAsync(cancellationToken);
        if (scope is null ||
            !scope.IsAuthenticated ||
            scope.TenantId != invocation.TenantId ||
            scope.ExecutionId != invocation.ExecutionId)
        {
            throw new InvalidOperationException(
                "A trusted, authenticated execution scope matching the provider request is required.");
        }

        var registration = _registry.GetProvider(providerId);
        var provider = registration.Provider;
        var capabilities = registration.Capabilities;
        if (!capabilities.ModelIds.Contains(modelId))
        {
            throw new InvalidOperationException(
                $"Model '{modelId}' is not advertised by provider '{providerId}'.");
        }

        var providerModelId = $"{providerId}/{modelId}";
        var providerReturnedResponse = false;
        try
        {
            return await _operationExecutor.ExecuteAgentAsync(
                scope,
                agentId,
                async agentToken =>
                {
                    var requestedAssetIds = invocation.ContextRequest?.AssetIds.ToHashSet() ?? [];
                    var isDelegated = _scopeManager is not null;
                    var agentScope = _scopeManager is null
                        ? scope
                        : _scopeManager.CreateAgentScope(scope, new AgentScopeDelegationRequest(
                            agentId,
                            permissions: scope.Permissions.Where(permission =>
                                (permission.Action == GovernanceActions.InvokeAgent &&
                                 permission.ResourceKind == GovernanceResourceKind.Agent &&
                                 StringComparer.Ordinal.Equals(permission.ResourceId, agentId)) ||
                                (permission.Action == GovernanceActions.SelectModel &&
                                 permission.ResourceKind == GovernanceResourceKind.Model &&
                                 StringComparer.Ordinal.Equals(permission.ResourceId, providerModelId)) ||
                                IsRequestedDataContextPermission(permission, requestedAssetIds)),
                            resourceBoundaries: scope.ResourceBoundaries.Where(boundary =>
                                (boundary.Kind == GovernanceResourceKind.Agent &&
                                 StringComparer.Ordinal.Equals(boundary.ResourceId, agentId)) ||
                                (boundary.Kind == GovernanceResourceKind.Model &&
                                 StringComparer.Ordinal.Equals(boundary.ResourceId, providerModelId)) ||
                                IsRequestedDataContextBoundary(boundary, requestedAssetIds)),
                            maximumDataClassification: invocation.ContextRequest is null
                                ? DataClassification.Public
                                : scope.MaximumDataClassification));
                    var context = await CreateContextAsync(
                        invocation.ContextRequest, agentScope, isDelegated, agentToken);
                    var providerRequest = new ProviderExecutionRequest(
                        scope.TenantId,
                        scope.ExecutionId,
                        invocation.OperationId,
                        providerId,
                        modelId,
                        agentId,
                        agentRole,
                        instructions,
                        invocation.Input,
                        context,
                        history);
                    var inputHash = HashInput(providerRequest);
                    var key = new ProviderOperationKey(scope.TenantId, scope.ExecutionId, invocation.OperationId);

                    return await _operationExecutor.ExecuteModelSelectionAsync(
                        agentScope,
                        providerModelId,
                        async token =>
                        {
                            var response = await ExecuteRegisteredProviderAsync(
                                provider,
                                capabilities,
                                providerRequest,
                                inputHash,
                                key,
                                agentScope,
                                token);
                            if (response.Outcome != ProviderExecutionOutcome.Completed)
                            {
                                throw new ProviderExecutionException(
                                    response.OperationId,
                                    response.ProviderId,
                                    response.Outcome,
                                    response.ErrorCode ?? "ProviderExecutionFailed",
                                    $"Provider execution ended with outcome '{response.Outcome}'.");
                            }

                            providerReturnedResponse = true;
                            return response;
                        },
                        cancellationToken: agentToken);
                },
                cancellationToken: cancellationToken);
        }
        catch (ProviderExecutionException)
        {
            throw;
        }
        catch (Exception exception) when (providerReturnedResponse)
        {
            throw new ProviderExecutionException(
                invocation.OperationId,
                providerId,
                ProviderExecutionOutcome.Uncertain,
                "ProviderOutcomeUnknown",
                "The provider returned, but a required terminal Aegis audit event could not be confirmed.",
                exception);
        }
    }

    private async ValueTask<DataContextDocument?> CreateContextAsync(
        DataContextRequest? contextRequest,
        ExecutionScope scope,
        bool isDelegated,
        CancellationToken cancellationToken)
    {
        if (contextRequest is null)
        {
            return null;
        }

        if (_dataContextProvider is null)
        {
            throw new InvalidOperationException(
                "A data context provider must be registered before requesting contextual metadata.");
        }

        if (!scope.IsAuthenticated ||
            contextRequest.Scope.TenantId != scope.TenantId ||
            !StringComparer.Ordinal.Equals(contextRequest.Scope.SubjectId, scope.SubjectId))
        {
            throw new InvalidOperationException(
                "The data context request scope must match the authenticated execution subject and tenant.");
        }

        if (isDelegated)
        {
            if (_dataContextProvider is not IExecutionScopedDataContextProvider scopedProvider)
            {
                throw new InvalidOperationException(
                    "An execution-scoped data context provider is required for delegated context requests.");
            }

            return await scopedProvider.CreateContextAsync(contextRequest, scope, cancellationToken);
        }

        return await _dataContextProvider.CreateContextAsync(contextRequest, cancellationToken);
    }

    private static bool IsRequestedDataContextPermission(
        GovernancePermission permission,
        IReadOnlySet<Guid> requestedAssetIds) =>
        requestedAssetIds.Count > 0 &&
        ((permission.Action == GovernanceActions.GenerateDataContext &&
          permission.ResourceKind == GovernanceResourceKind.DataAsset &&
          IsRequestedAssetId(permission.ResourceId, requestedAssetIds)) ||
         (permission.Action == GovernanceActions.ReadDataField &&
          permission.ResourceKind == GovernanceResourceKind.DataField &&
          IsRequestedFieldId(permission.ResourceId, requestedAssetIds)));

    private static bool IsRequestedDataContextBoundary(
        GovernanceResourceBoundary boundary,
        IReadOnlySet<Guid> requestedAssetIds) =>
        requestedAssetIds.Count > 0 &&
        ((boundary.Kind == GovernanceResourceKind.DataAsset &&
          IsRequestedAssetId(boundary.ResourceId, requestedAssetIds)) ||
         (boundary.Kind == GovernanceResourceKind.DataField &&
          IsRequestedFieldId(boundary.ResourceId, requestedAssetIds)));

    private static bool IsRequestedAssetId(string? resourceId, IReadOnlySet<Guid> requestedAssetIds) =>
        resourceId is not null &&
        Guid.TryParseExact(resourceId, "D", out var assetId) &&
        assetId != Guid.Empty &&
        requestedAssetIds.Contains(assetId) &&
        StringComparer.Ordinal.Equals(resourceId, assetId.ToString("D"));

    private static bool IsRequestedFieldId(string? resourceId, IReadOnlySet<Guid> requestedAssetIds)
    {
        if (resourceId is null)
        {
            return false;
        }

        var separator = resourceId.IndexOf('/');
        if (separator <= 0 ||
            !Guid.TryParseExact(resourceId.AsSpan(0, separator), "D", out var assetId) ||
            assetId == Guid.Empty ||
            !requestedAssetIds.Contains(assetId) ||
            !StringComparer.Ordinal.Equals(resourceId[..separator], assetId.ToString("D")) ||
            !Guid.TryParseExact(resourceId.AsSpan(separator + 1), "D", out var fieldId) ||
            fieldId == Guid.Empty)
        {
            return false;
        }

        return StringComparer.Ordinal.Equals(resourceId[(separator + 1)..], fieldId.ToString("D"));
    }

    private async ValueTask<ProviderExecutionResponse> ExecuteRegisteredProviderAsync(
        IExecutionProvider provider,
        ProviderCapabilities capabilities,
        ProviderExecutionRequest request,
        string inputHash,
        ProviderOperationKey key,
        ExecutionScope scope,
        CancellationToken cancellationToken)
    {
        Reserve(key, request);
        var startPersisted = false;
        var providerInvoked = false;
        try
        {
            await AppendEventAsync(
                request,
                scope,
                AuditEventPhase.Started,
                "Started",
                inputHash,
                null,
                null,
                null,
                null,
                null,
                ProviderCost.Unknown,
                cancellationToken);
            startPersisted = true;
            cancellationToken.ThrowIfCancellationRequested();

            providerInvoked = true;
            var response = await provider.ExecuteAsync(request, cancellationToken);
            ValidateResponse(capabilities, request, response);
            var phase = response.Outcome == ProviderExecutionOutcome.Completed
                ? AuditEventPhase.Completed
                : AuditEventPhase.Failed;
            await AppendResponseEventAsync(request, scope, inputHash, response, phase, CancellationToken.None);
            return response;
        }
        catch (Exception exception) when (!providerInvoked)
        {
            Release(key);
            if (startPersisted)
            {
                try
                {
                    await AppendEventAsync(
                        request,
                        scope,
                        AuditEventPhase.Failed,
                        "Rejected",
                        inputHash,
                        null,
                        null,
                        "NotSubmitted",
                        null,
                        null,
                        ProviderCost.Unknown,
                        CancellationToken.None);
                }
                catch (Exception auditException)
                {
                    throw new AggregateException(
                        "The provider was not invoked and its terminal audit event could not be persisted.",
                        exception,
                        auditException);
                }
            }

            throw;
        }
        catch (Exception exception)
        {
            var unknown = new ProviderExecutionResponse(
                request.OperationId,
                request.ProviderId,
                ProviderExecutionOutcome.Uncertain,
                ProviderCost.Unknown,
                errorCode: "ProviderOutcomeUnknown");
            try
            {
                await AppendResponseEventAsync(
                    request,
                    scope,
                    inputHash,
                    unknown,
                    AuditEventPhase.Failed,
                    CancellationToken.None);
            }
            catch (Exception auditException)
            {
                throw new ProviderExecutionException(
                    request.OperationId,
                    request.ProviderId,
                    ProviderExecutionOutcome.Uncertain,
                    "ProviderOutcomeUnknown",
                    "The provider may have executed, and the uncertain outcome could not be audited.",
                    new AggregateException(exception, auditException));
            }

            throw new ProviderExecutionException(
                request.OperationId,
                request.ProviderId,
                ProviderExecutionOutcome.Uncertain,
                "ProviderOutcomeUnknown",
                "The provider may have executed; do not retry this operation identifier without provider-side idempotency.",
                exception);
        }
    }

    private void Reserve(ProviderOperationKey key, ProviderExecutionRequest request)
    {
        lock (_operationGate)
        {
            if (_operations.Contains(key))
            {
                throw new ProviderExecutionException(
                    request.OperationId,
                    request.ProviderId,
                    ProviderExecutionOutcome.Rejected,
                    "DuplicateOperation",
                    "This operation identifier has already been submitted in this process.");
            }

            if (_operations.Count >= MaximumRetainedOperations)
            {
                throw new ProviderExecutionException(
                    request.OperationId,
                    request.ProviderId,
                    ProviderExecutionOutcome.Rejected,
                    "OperationLedgerFull",
                    "The process-local operation ledger is full; provider execution was not attempted.");
            }

            _operations.Add(key);
        }
    }

    private void Release(ProviderOperationKey key)
    {
        lock (_operationGate)
        {
            _operations.Remove(key);
        }
    }

    private async ValueTask AppendResponseEventAsync(
        ProviderExecutionRequest request,
        ExecutionScope scope,
        string inputHash,
        ProviderExecutionResponse response,
        AuditEventPhase phase,
        CancellationToken cancellationToken) =>
        await AppendEventAsync(
            request,
            scope,
            phase,
            response.Outcome.ToString(),
            inputHash,
            response.ProviderRequestId,
            response.Output is null ? null : Hash(response.Output),
            response.ErrorCode,
            response.Usage?.InputTokens,
            response.Usage?.OutputTokens,
            response.Cost,
            cancellationToken);

    private async ValueTask AppendEventAsync(
        ProviderExecutionRequest request,
        ExecutionScope scope,
        AuditEventPhase phase,
        string outcome,
        string inputHash,
        string? providerRequestId,
        string? outputHash,
        string? errorCode,
        long? inputTokens,
        long? outputTokens,
        ProviderCost cost,
        CancellationToken cancellationToken)
    {
        var auditEvent = new ProviderExecutionEvent(
            request.ProviderId,
            request.ModelId,
            request.AgentId,
            request.AgentRole.ToString(),
            request.OperationId,
            phase,
            outcome,
            inputHash,
            providerRequestId,
            outputHash,
            errorCode,
            inputTokens,
            outputTokens,
            cost.Knowledge.ToString(),
            cost.Amount,
            cost.Currency,
            request.History.IsEmpty ? null : request.History.Turns.Count,
            request.History.IsEmpty ? null : request.History.OmittedTurnCount,
            request.History.IsEmpty ? null : HashHistory(request.History))
            .ToAuditEvent(scope.TenantId, scope.ExecutionId, scope.ActorId);
        await _auditEventStore.AppendAsync(auditEvent, cancellationToken);
    }

    private static string HashInput(ProviderExecutionRequest request)
    {
        // Requests without history keep their established input hash.
        var bytes = request.History.IsEmpty
            ? JsonSerializer.SerializeToUtf8Bytes(new
            {
                request.Input,
                request.Instructions,
                request.Context
            })
            : JsonSerializer.SerializeToUtf8Bytes(new
            {
                request.Input,
                request.Instructions,
                request.Context,
                History = HistoryPayload(request.History)
            });
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static string HashHistory(ProviderConversationHistory history) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(HistoryPayload(history))));

    private static object HistoryPayload(ProviderConversationHistory history) =>
        new
        {
            Turns = history.Turns.Select(turn => new { Role = turn.Role.ToString(), turn.Text }).ToArray(),
            history.OmittedTurnCount
        };

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static void ValidateResponse(
        ProviderCapabilities capabilities,
        ProviderExecutionRequest request,
        ProviderExecutionResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.OperationId != request.OperationId ||
            !StringComparer.Ordinal.Equals(response.ProviderId, request.ProviderId))
        {
            throw new InvalidOperationException("The provider response does not match the submitted operation.");
        }

        if (!capabilities.ReportsUsage && response.Usage is not null)
        {
            throw new InvalidOperationException("The provider returned usage it did not advertise.");
        }

        if (!capabilities.SupportsCostKnowledge(response.Cost.Knowledge))
        {
            throw new InvalidOperationException("The provider returned cost data it did not advertise.");
        }
    }

    private readonly record struct ProviderOperationKey(Guid TenantId, Guid ExecutionId, Guid OperationId);
}

public sealed record ProviderBackedAgentOptions(
    string AgentId,
    AegisAgentRole Role,
    string ProviderId,
    string ModelId,
    string Instructions);

public sealed class ProviderBackedAgentFactory(ProviderExecutionService executionService)
{
    private readonly ProviderExecutionService _executionService =
        executionService ?? throw new ArgumentNullException(nameof(executionService));

    public IReasoningAgent Create(ProviderBackedAgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.AgentId) ||
            !Enum.IsDefined(options.Role) ||
            string.IsNullOrWhiteSpace(options.ProviderId) ||
            string.IsNullOrWhiteSpace(options.ModelId) ||
            string.IsNullOrWhiteSpace(options.Instructions) ||
            options.Instructions.Length > 16_384)
        {
            throw new ArgumentException("Provider-backed agent options are invalid.", nameof(options));
        }

        ProviderRegistry.ValidateIdentifier(options.ProviderId, 64);
        ProviderRegistry.ValidateModelId(options.ModelId);
        ProviderRegistry.ValidateIdentifier(options.AgentId, 256);
        return new ProviderBackedAgent(_executionService, options);
    }
}

public sealed class ProviderBackedAgent : IReasoningAgent
{
    private readonly ProviderExecutionService _executionService;
    private readonly ProviderBackedAgentOptions _options;

    internal ProviderBackedAgent(
        ProviderExecutionService executionService,
        ProviderBackedAgentOptions options)
    {
        _executionService = executionService;
        _options = options;
    }

    public string AgentId => _options.AgentId;
    public AegisAgentRole Role => _options.Role;

    public async ValueTask<AgentInvocationResult> InvokeAsync(
        AgentInvocationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var response = await _executionService.ExecuteAsync(
            _options.ProviderId,
            _options.ModelId,
            _options.AgentId,
            _options.Role,
            _options.Instructions,
            request,
            cancellationToken);
        if (response.Outcome != ProviderExecutionOutcome.Completed || response.Output is null)
        {
            throw new ProviderExecutionException(
                response.OperationId,
                response.ProviderId,
                response.Outcome,
                response.ErrorCode ?? "ProviderExecutionFailed",
                $"Provider-backed agent execution ended with outcome '{response.Outcome}'.");
        }

        return new AgentInvocationResult(
            AgentId,
            Role,
            request.ConversationId,
            response.Output,
            DateTimeOffset.UtcNow);
    }
}
