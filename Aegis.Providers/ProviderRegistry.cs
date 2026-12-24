using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aegis.Agents;
using Aegis.Audit;
using Aegis.Observability;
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
    private readonly IProviderExecutionLedger? _ledger;

    public ProviderExecutionService(
        ProviderRegistry registry,
        ICurrentExecutionScopeAccessor scopeAccessor,
        IGovernedOperationExecutor operationExecutor,
        IAuditEventStore auditEventStore,
        IDataContextProvider? dataContextProvider = null,
        ProviderAgentDelegation? delegation = null,
        IProviderExecutionLedger? ledger = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _scopeAccessor = scopeAccessor ?? throw new ArgumentNullException(nameof(scopeAccessor));
        _operationExecutor = operationExecutor ?? throw new ArgumentNullException(nameof(operationExecutor));
        _auditEventStore = auditEventStore ?? throw new ArgumentNullException(nameof(auditEventStore));
        _dataContextProvider = dataContextProvider;
        _scopeManager = delegation?.ScopeManager;
        _ledger = ledger;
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
    public ValueTask<ProviderExecutionResponse> ExecuteAsync(
        string providerId,
        string modelId,
        string agentId,
        AegisAgentRole agentRole,
        string instructions,
        AgentInvocationRequest invocation,
        ProviderConversationHistory history,
        CancellationToken cancellationToken = default) =>
        ExecuteAttemptAsync(providerId, modelId, agentId, agentRole, instructions, invocation, history, cancellationToken);

    internal async ValueTask<ProviderExecutionResponse> ExecuteAttemptAsync(
        string providerId,
        string modelId,
        string agentId,
        AegisAgentRole agentRole,
        string instructions,
        AgentInvocationRequest invocation,
        ProviderConversationHistory history,
        CancellationToken cancellationToken,
        ProviderGoalLease? goalLease = null,
        bool routedAttempt = false)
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
        ProviderExecutionClaim? startedClaim = null;
        ProviderExecutionResponse? completed = null;
        ProviderExecutionException? reportedFailure = null;
        var definitelyRejected = false;
        try
        {
            completed = await _operationExecutor.ExecuteAgentAsync(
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
                        history) { PreferredDevice = invocation.PreferredDevice };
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
                                invocation.ConversationId,
                                goalLease,
                                routedAttempt,
                                claim => startedClaim = claim,
                                token);
                            if (response.Outcome != ProviderExecutionOutcome.Completed)
                            {
                                reportedFailure = new ProviderExecutionException(
                                    response.OperationId,
                                    response.ProviderId,
                                    response.Outcome,
                                    response.ErrorCode ?? "ProviderExecutionFailed",
                                    $"Provider execution ended with outcome '{response.Outcome}'.");
                                throw reportedFailure;
                            }

                            providerReturnedResponse = true;
                            return response;
                        },
                        cancellationToken: agentToken);
                },
                cancellationToken: cancellationToken);
            return completed;
        }
        catch (ProviderExecutionException exception)
        {
            definitelyRejected = ReferenceEquals(exception, reportedFailure) &&
                ProviderFailureClassifier.Classify(exception) == ProviderFailureClass.NotDelivered;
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
        finally
        {
            // Do not unlock a retry or expose output until the enclosing model and agent audits also succeeded.
            if (startedClaim is not null && _ledger is not null)
            {
                var outcome = completed is not null ? ProviderExecutionOutcome.Completed :
                    definitelyRejected ? ProviderExecutionOutcome.Rejected : ProviderExecutionOutcome.Uncertain;
                await FinishClaimAsync(_ledger, startedClaim, providerId, outcome, completed?.Output);
            }
        }
    }

    private static async ValueTask FinishClaimAsync(
        IProviderExecutionLedger ledger, ProviderExecutionClaim claim, string providerId,
        ProviderExecutionOutcome outcome, string? output)
    {
        try
        {
            if (!await ledger.FinishAsync(claim, outcome, output is null ? null : Hash(output), CancellationToken.None))
            {
                throw new InvalidOperationException("The provider execution lease was lost.");
            }
        }
        catch (Exception exception)
        {
            throw new ProviderExecutionException(claim.Key.OperationId, providerId,
                ProviderExecutionOutcome.Uncertain, "ProviderOutcomeUnknown",
                "The provider execution could not be confirmed durably.", exception);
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
        Guid conversationId,
        ProviderGoalLease? goalLease,
        bool routedAttempt,
        Action<ProviderExecutionClaim> onStarted,
        CancellationToken cancellationToken)
    {
        var reconciler = provider as IProviderOperationReconciler;
        ProviderExecutionClaim? claim = null;
        if (_ledger is null)
        {
            if (goalLease is { ReconciliationOnly: true })
            {
                throw new InvalidOperationException("Goal recovery requires a durable provider ledger.");
            }

            Reserve(key, request);
        }
        else
        {
            var recoveryNamespace = reconciler?.RecoveryNamespace;
            if (reconciler is not null && string.IsNullOrWhiteSpace(recoveryNamespace))
            {
                throw new InvalidOperationException("A provider recovery namespace is required.");
            }

            var requestHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                request.ProviderId, request.ModelId, request.AgentId, request.AgentRole, scope.SubjectId,
                scope.ActorId, conversationId, inputHash, recoveryNamespace, routedAttempt
            })));
            claim = await _ledger.ClaimAsync(key, requestHash, reconciler is not null, goalLease?.Token,
                allowRejectedRetry: !routedAttempt, cancellationToken);
            if (claim is null || claim.Key != key || claim.GoalLeaseToken != goalLease?.Token ||
                (goalLease is not null && goalLease.ReconciliationOnly != claim.ReconciliationOnly) ||
                (claim.ReconciliationOnly && reconciler is null))
            {
                throw new ProviderExecutionException(request.OperationId, request.ProviderId,
                    ProviderExecutionOutcome.Uncertain, "ProviderOperationBlocked",
                    "The operation is already recorded, conflicts with its original request or cannot be safely recovered.");
            }
        }

        var auditOperationId = claim is { Attempt: > 1 } ? Guid.NewGuid() : key.OperationId;
        var lookup = claim is { ReconciliationOnly: true };
        var startPersisted = false;
        var providerInvoked = false;
        try
        {
            await AppendEventAsync(
                request,
                scope,
                auditOperationId,
                lookup,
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

            if (claim is not null)
            {
                if (_ledger is null || !await _ledger.MarkStartedAsync(claim, cancellationToken))
                {
                    throw new ProviderExecutionException(key.OperationId, request.ProviderId,
                        ProviderExecutionOutcome.Uncertain, "ProviderLeaseLost", "The provider lease is no longer current.");
                }

                onStarted(claim);
            }

            providerInvoked = true;
            using var dispatchActivity = AegisTelemetry.ActivitySource.StartActivity("provider.dispatch");
            var response = claim is { ReconciliationOnly: true }
                ? await RetrieveAsync(reconciler ?? throw new InvalidOperationException("Provider lookup is unavailable."),
                    claim, request, cancellationToken)
                : await provider.ExecuteAsync(request, cancellationToken);
            ValidateResponse(capabilities, request, response);
            if (response.LocalDevice is { } local)
            {
                dispatchActivity?.SetTag("aegis.device", local.Device.ToString());
                dispatchActivity?.SetTag("aegis.execution_provider", local.ExecutionProvider);
            }
            var phase = response.Outcome == ProviderExecutionOutcome.Completed
                ? AuditEventPhase.Completed
                : AuditEventPhase.Failed;
            await AppendResponseEventAsync(request, scope, auditOperationId, lookup, inputHash, response, phase, CancellationToken.None);
            return response;
        }
        catch (Exception exception) when (!providerInvoked)
        {
            if (_ledger is null)
            {
                Release(key);
            }
            if (startPersisted)
            {
                try
                {
                    await AppendEventAsync(
                        request,
                        scope,
                        auditOperationId,
                        lookup,
                        AuditEventPhase.Failed,
                        lookup ? "Uncertain" : "Rejected",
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
                    auditOperationId,
                    lookup,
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

    private static async ValueTask<ProviderExecutionResponse> RetrieveAsync(
        IProviderOperationReconciler reconciler,
        ProviderExecutionClaim claim,
        ProviderExecutionRequest request,
        CancellationToken cancellationToken)
    {
        var result = await reconciler.RetrieveAsync(claim.Key, request.ModelId, cancellationToken);
        if (result is null || result.Key != claim.Key ||
            !StringComparer.Ordinal.Equals(result.ModelId, request.ModelId) ||
            result.Response is not { Outcome: ProviderExecutionOutcome.Completed, Output: { } output } ||
            (claim.CompletedOutputHash is not null && !StringComparer.Ordinal.Equals(claim.CompletedOutputHash, Hash(output))))
        {
            throw new InvalidOperationException("The provider could not confirm the original scoped result.");
        }

        return result.Response;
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
        Guid auditOperationId,
        bool lookup,
        string inputHash,
        ProviderExecutionResponse response,
        AuditEventPhase phase,
        CancellationToken cancellationToken) =>
        await AppendEventAsync(
            request,
            scope,
            auditOperationId,
            lookup,
            phase,
            response.Outcome.ToString(),
            inputHash,
            response.ProviderRequestId,
            response.Output is null ? null : Hash(response.Output),
            response.ErrorCode,
            response.Usage?.InputTokens,
            response.Usage?.OutputTokens,
            response.Cost,
            cancellationToken,
            response.LocalDevice);

    private async ValueTask AppendEventAsync(
        ProviderExecutionRequest request,
        ExecutionScope scope,
        Guid auditOperationId,
        bool lookup,
        AuditEventPhase phase,
        string outcome,
        string inputHash,
        string? providerRequestId,
        string? outputHash,
        string? errorCode,
        long? inputTokens,
        long? outputTokens,
        ProviderCost cost,
        CancellationToken cancellationToken,
        LocalExecutionDevice? localDevice = null)
    {
        var auditEvent = new ProviderExecutionEvent(
            request.ProviderId,
            request.ModelId,
            request.AgentId,
            request.AgentRole.ToString(),
            auditOperationId,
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
            request.History.IsEmpty ? null : HashHistory(request.History),
            auditOperationId == request.OperationId ? null : request.OperationId,
            lookup,
            localDevice?.Device.ToString(),
            localDevice?.ExecutionProvider,
            localDevice?.ModelVariant)
            .ToAuditEvent(scope.TenantId, scope.ExecutionId, scope.ActorId);
        await _auditEventStore.AppendAsync(auditEvent, cancellationToken);
    }

    private static string HashInput(ProviderExecutionRequest request)
    {
        if (request.PreferredDevice is { } preferred)
        {
            return HashInputWithDevice(request, preferred);
        }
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

    private static string HashInputWithDevice(ProviderExecutionRequest request, LocalComputeDevice preferred) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            request.Input,
            request.Instructions,
            request.Context,
            History = HistoryPayload(request.History),
            PreferredDevice = preferred.ToString()
        })));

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

}

public sealed record ProviderGoalLease(Guid Token, bool ReconciliationOnly);

public sealed record ProviderBackedAgentOptions(
    string AgentId,
    AegisAgentRole Role,
    string ProviderId,
    string ModelId,
    string Instructions)
{
    public ProviderGoalLease? GoalLease { get; init; }
}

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
        var response = await _executionService.ExecuteAttemptAsync(
            _options.ProviderId,
            _options.ModelId,
            _options.AgentId,
            _options.Role,
            _options.Instructions,
            request,
            ProviderConversationHistory.Empty,
            cancellationToken,
            _options.GoalLease);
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
