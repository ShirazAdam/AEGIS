using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Aegis.Audit.AuditEventAttributes;

namespace Aegis.Audit;

public enum AuditEventKind
{
    Goal,
    Task,
    Agent,
    Governance,
    Tool,
    Model,
    Validation,
    Decision,
    DataAccess,
    Mcp,
    Provider
}

public enum AuditEventPhase
{
    Observed,
    Started,
    Completed,
    Failed
}

public sealed class AuditEvent
{
    private AuditEvent(
        Guid eventId,
        Guid tenantId,
        Guid executionId,
        AuditEventKind kind,
        string name,
        string actorId,
        Guid? operationId,
        AuditEventPhase phase,
        DateTimeOffset occurredAt,
        IReadOnlyDictionary<string, string> attributes,
        long sequenceNumber,
        DateTimeOffset? recordedAt,
        string? previousHash,
        string? eventHash)
    {
        if (eventId == Guid.Empty || tenantId == Guid.Empty || executionId == Guid.Empty)
        {
            throw new ArgumentException("Audit event, tenant and execution identifiers must not be empty.");
        }

        if (!Enum.IsDefined(kind) || !Enum.IsDefined(phase))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), "Unknown audit event kind or phase.");
        }

        if (operationId == Guid.Empty)
        {
            throw new ArgumentException("An operation identifier must not be empty.", nameof(operationId));
        }

        if (sequenceNumber < 0 || (sequenceNumber == 0) != (recordedAt is null))
        {
            throw new ArgumentOutOfRangeException(nameof(sequenceNumber), "Persisted events require a sequence and recorded time.");
        }

        EventId = eventId;
        TenantId = tenantId;
        ExecutionId = executionId;
        Kind = kind;
        Name = AuditEventValidation.Required(name, nameof(name), 128);
        ActorId = AuditEventValidation.Required(actorId, nameof(actorId), 256);
        OperationId = operationId;
        Phase = phase;
        OccurredAt = occurredAt.ToUniversalTime();
        Attributes = Snapshot(attributes);
        SequenceNumber = sequenceNumber;
        RecordedAt = recordedAt?.ToUniversalTime();
        PreviousHash = previousHash;
        EventHash = eventHash;

        if (sequenceNumber == 0 && (previousHash is not null || eventHash is not null))
        {
            throw new ArgumentException("Unpersisted events cannot contain integrity hashes.");
        }

        if (sequenceNumber > 0 &&
            (!AuditEventIntegrity.IsHash(previousHash) || !AuditEventIntegrity.IsHash(eventHash)))
        {
            throw new ArgumentException("Persisted events require valid SHA-256 integrity hashes.");
        }
    }

    public Guid EventId { get; }
    public Guid TenantId { get; }
    public Guid ExecutionId { get; }
    public AuditEventKind Kind { get; }
    public string Name { get; }
    public string ActorId { get; }
    public Guid? OperationId { get; }
    public AuditEventPhase Phase { get; }
    public DateTimeOffset OccurredAt { get; }
    public IReadOnlyDictionary<string, string> Attributes { get; }
    public long SequenceNumber { get; }
    public DateTimeOffset? RecordedAt { get; }
    public string? PreviousHash { get; }
    public string? EventHash { get; }
    public bool IsPersisted => SequenceNumber > 0;

    public static AuditEvent CreateObserved(
        Guid eventId,
        Guid tenantId,
        Guid executionId,
        AuditEventKind kind,
        string name,
        string actorId,
        DateTimeOffset occurredAt,
        IReadOnlyDictionary<string, string>? attributes = null) =>
        Create(
            tenantId,
            executionId,
            kind,
            name,
            actorId,
            null,
            AuditEventPhase.Observed,
            occurredAt,
            attributes ?? new Dictionary<string, string>(StringComparer.Ordinal),
            eventId);

    public static AuditEvent CreateUnpersisted(
        Guid eventId,
        Guid tenantId,
        Guid executionId,
        AuditEventKind kind,
        string name,
        string actorId,
        Guid? operationId,
        AuditEventPhase phase,
        DateTimeOffset occurredAt,
        IReadOnlyDictionary<string, string>? attributes = null) =>
        Create(
            tenantId,
            executionId,
            kind,
            name,
            actorId,
            operationId,
            phase,
            occurredAt,
            attributes ?? new Dictionary<string, string>(StringComparer.Ordinal),
            eventId);

    internal static AuditEvent Create(
        Guid tenantId,
        Guid executionId,
        AuditEventKind kind,
        string name,
        string actorId,
        Guid? operationId,
        AuditEventPhase phase,
        DateTimeOffset occurredAt,
        IReadOnlyDictionary<string, string> attributes,
        Guid? eventId = null) =>
        new(
            eventId.GetValueOrDefault() == Guid.Empty ? Guid.NewGuid() : eventId!.Value,
            tenantId,
            executionId,
            kind,
            name,
            actorId,
            operationId,
            phase,
            occurredAt,
            attributes,
            0,
            null,
            null,
            null);

    public static AuditEvent Restore(
        Guid eventId,
        Guid tenantId,
        Guid executionId,
        AuditEventKind kind,
        string name,
        string actorId,
        Guid? operationId,
        AuditEventPhase phase,
        DateTimeOffset occurredAt,
        IReadOnlyDictionary<string, string> attributes,
        long sequenceNumber,
        DateTimeOffset recordedAt,
        string previousHash,
        string eventHash) =>
        new(
            eventId,
            tenantId,
            executionId,
            kind,
            name,
            actorId,
            operationId,
            phase,
            occurredAt,
            attributes,
            sequenceNumber,
            recordedAt,
            previousHash,
            eventHash);

    private static IReadOnlyDictionary<string, string> Snapshot(IReadOnlyDictionary<string, string> attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        var copy = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in attributes)
        {
            if (string.IsNullOrWhiteSpace(key) || value is null)
            {
                throw new ArgumentException("Audit metadata keys and values must not be empty.", nameof(attributes));
            }

            copy.Add(key, value);
        }

        return new ReadOnlyDictionary<string, string>(copy);
    }
}

public sealed record GoalEvent
{
    public Guid GoalId { get; }
    public string Status { get; }

    public GoalEvent(Guid goalId, string status)
    {
        GoalId = AuditEventValidation.Required(goalId, nameof(goalId));
        Status = AuditEventValidation.Code(status, nameof(status));
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset? occurredAt = null,
        Guid? eventId = null) =>
        AuditEvent.Create(
            tenantId,
            executionId,
            AuditEventKind.Goal,
            "GoalStatusChanged",
            actorId,
            null,
            AuditEventPhase.Observed,
            occurredAt ?? DateTimeOffset.UtcNow,
            new Dictionary<string, string> { ["goalId"] = GoalId.ToString("D"), ["status"] = Status },
            eventId);
}

public sealed record TaskEvent
{
    public Guid TaskId { get; }
    public string Status { get; }

    public TaskEvent(Guid taskId, string status)
    {
        TaskId = AuditEventValidation.Required(taskId, nameof(taskId));
        Status = AuditEventValidation.Code(status, nameof(status));
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset? occurredAt = null,
        Guid? eventId = null) =>
        AuditEvent.Create(
            tenantId,
            executionId,
            AuditEventKind.Task,
            "TaskStatusChanged",
            actorId,
            null,
            AuditEventPhase.Observed,
            occurredAt ?? DateTimeOffset.UtcNow,
            new Dictionary<string, string> { ["taskId"] = TaskId.ToString("D"), ["status"] = Status },
            eventId);
}

public sealed record AgentEvent
{
    public string AgentId { get; }
    public Guid OperationId { get; }
    public AuditEventPhase Phase { get; }
    public string? OutcomeCode { get; }

    public AgentEvent(string agentId, Guid operationId, AuditEventPhase phase, string? outcomeCode = null)
    {
        AgentId = AuditEventValidation.Required(agentId, nameof(agentId), 256);
        OperationId = AuditEventValidation.Required(operationId, nameof(operationId));
        Phase = AuditEventValidation.OperationPhase(phase);
        OutcomeCode = outcomeCode is null ? null : AuditEventValidation.Code(outcomeCode, nameof(outcomeCode));
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset? occurredAt = null) =>
        AuditEvent.Create(
            tenantId,
            executionId,
            AuditEventKind.Agent,
            "AgentInvocation",
            actorId,
            OperationId,
            Phase,
            occurredAt ?? DateTimeOffset.UtcNow,
            Optional(new Dictionary<string, string> { ["agentId"] = AgentId }, ("outcomeCode", OutcomeCode)));
}

public sealed record GovernanceEvent
{
    public Guid DecisionId { get; }
    public Guid ScopeId { get; }
    public string SubjectId { get; }
    public string Action { get; }
    public string ResourceKind { get; }
    public string ResourceId { get; }
    public bool Allowed { get; }
    public string ReasonCode { get; }
    public string? PolicyId { get; }

    public GovernanceEvent(
        Guid decisionId,
        Guid scopeId,
        string subjectId,
        string action,
        string resourceKind,
        string resourceId,
        bool allowed,
        string reasonCode,
        string? policyId = null)
    {
        DecisionId = AuditEventValidation.Required(decisionId, nameof(decisionId));
        ScopeId = AuditEventValidation.Required(scopeId, nameof(scopeId));
        SubjectId = AuditEventValidation.Required(subjectId, nameof(subjectId), 256);
        Action = AuditEventValidation.Code(action, nameof(action));
        ResourceKind = AuditEventValidation.Code(resourceKind, nameof(resourceKind));
        ResourceId = AuditEventValidation.Required(resourceId, nameof(resourceId), 512);
        Allowed = allowed;
        ReasonCode = AuditEventValidation.Code(reasonCode, nameof(reasonCode));
        PolicyId = policyId is null ? null : AuditEventValidation.Required(policyId, nameof(policyId), 128);
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset occurredAt) =>
        AuditEvent.Create(
            tenantId,
            executionId,
            AuditEventKind.Governance,
            "AuthorisationDecision",
            actorId,
            DecisionId,
            AuditEventPhase.Observed,
            occurredAt,
            Optional(
                new Dictionary<string, string>
                {
                    ["decisionId"] = DecisionId.ToString("D"),
                    ["scopeId"] = ScopeId.ToString("D"),
                    ["subjectId"] = SubjectId,
                    ["action"] = Action,
                    ["resourceKind"] = ResourceKind,
                    ["resourceId"] = ResourceId,
                    ["allowed"] = Allowed.ToString(),
                    ["reasonCode"] = ReasonCode
                },
                ("policyId", PolicyId)),
            DecisionId);
}

public sealed record ToolEvent
{
    public string ToolId { get; }
    public Guid OperationId { get; }
    public AuditEventPhase Phase { get; }
    public string? InputHash { get; }
    public string? OutputHash { get; }
    public string? OutcomeCode { get; }

    public ToolEvent(
        string toolId,
        Guid operationId,
        AuditEventPhase phase,
        string? inputHash = null,
        string? outputHash = null,
        string? outcomeCode = null)
    {
        ToolId = AuditEventValidation.Required(toolId, nameof(toolId), 256);
        OperationId = AuditEventValidation.Required(operationId, nameof(operationId));
        Phase = AuditEventValidation.OperationPhase(phase);
        InputHash = AuditEventValidation.OptionalHash(inputHash, nameof(inputHash));
        OutputHash = AuditEventValidation.OptionalHash(outputHash, nameof(outputHash));
        OutcomeCode = outcomeCode is null ? null : AuditEventValidation.Code(outcomeCode, nameof(outcomeCode));
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset? occurredAt = null) =>
        AuditEvent.Create(
            tenantId,
            executionId,
            AuditEventKind.Tool,
            "ToolInvocation",
            actorId,
            OperationId,
            Phase,
            occurredAt ?? DateTimeOffset.UtcNow,
            Optional(new Dictionary<string, string> { ["toolId"] = ToolId },
                ("inputHash", InputHash), ("outputHash", OutputHash), ("outcomeCode", OutcomeCode)));
}

public sealed record ModelEvent
{
    public string ModelId { get; }
    public string? ProviderId { get; }
    public Guid OperationId { get; }
    public AuditEventPhase Phase { get; }
    public string? PromptHash { get; }
    public string? ResponseHash { get; }
    public long? InputTokens { get; }
    public long? OutputTokens { get; }

    public ModelEvent(
        string modelId,
        Guid operationId,
        AuditEventPhase phase,
        string? providerId = null,
        string? promptHash = null,
        string? responseHash = null,
        long? inputTokens = null,
        long? outputTokens = null)
    {
        ModelId = AuditEventValidation.Required(modelId, nameof(modelId), 256);
        ProviderId = providerId is null ? null : AuditEventValidation.Required(providerId, nameof(providerId), 256);
        OperationId = AuditEventValidation.Required(operationId, nameof(operationId));
        Phase = AuditEventValidation.OperationPhase(phase);
        PromptHash = AuditEventValidation.OptionalHash(promptHash, nameof(promptHash));
        ResponseHash = AuditEventValidation.OptionalHash(responseHash, nameof(responseHash));
        if (inputTokens < 0 || outputTokens < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(inputTokens), "Token counts must not be negative.");
        }

        InputTokens = inputTokens;
        OutputTokens = outputTokens;
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset? occurredAt = null) =>
        AuditEvent.Create(
            tenantId,
            executionId,
            AuditEventKind.Model,
            "ModelExecution",
            actorId,
            OperationId,
            Phase,
            occurredAt ?? DateTimeOffset.UtcNow,
            Optional(
                new Dictionary<string, string> { ["modelId"] = ModelId },
                ("providerId", ProviderId),
                ("promptHash", PromptHash),
                ("responseHash", ResponseHash),
                ("inputTokens", InputTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("outputTokens", OutputTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture))));
}

public sealed record ModelRoutingEvent
{
    public Guid SelectionId { get; }
    public string PolicyId { get; }
    public string Outcome { get; }
    public string ReasonCode { get; }
    public int ConfiguredCandidateCount { get; }
    public int EligibleCandidateCount { get; }
    public int UnauthorisedCandidateCount { get; }
    public int UnavailableProviderCount { get; }
    public int UnadvertisedModelCount { get; }
    public int PolicyRejectedCandidateCount { get; }
    public string RankingOrder { get; }
    public string? ProviderId { get; }
    public string? ModelId { get; }
    public string UnavailableCriteria { get; }

    public ModelRoutingEvent(
        Guid selectionId,
        string policyId,
        string outcome,
        string reasonCode,
        int configuredCandidateCount,
        int eligibleCandidateCount,
        int unauthorisedCandidateCount,
        int unavailableProviderCount,
        int unadvertisedModelCount,
        int policyRejectedCandidateCount,
        string rankingOrder,
        string? providerId = null,
        string? modelId = null,
        string unavailableCriteria = "")
    {
        SelectionId = AuditEventValidation.Required(selectionId, nameof(selectionId));
        PolicyId = AuditEventValidation.Code(policyId, nameof(policyId));
        Outcome = AuditEventValidation.Code(outcome, nameof(outcome));
        if (outcome is not ("Selected" or "NoEligibleRoute"))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome));
        }

        ReasonCode = AuditEventValidation.Code(reasonCode, nameof(reasonCode));
        if (configuredCandidateCount < 0 ||
            eligibleCandidateCount < 0 ||
            unauthorisedCandidateCount < 0 ||
            unavailableProviderCount < 0 ||
            unadvertisedModelCount < 0 ||
            policyRejectedCandidateCount < 0 ||
            eligibleCandidateCount +
            unauthorisedCandidateCount +
            unavailableProviderCount +
            unadvertisedModelCount +
            policyRejectedCandidateCount > configuredCandidateCount)
        {
            throw new ArgumentOutOfRangeException(nameof(configuredCandidateCount));
        }

        ConfiguredCandidateCount = configuredCandidateCount;
        EligibleCandidateCount = eligibleCandidateCount;
        UnauthorisedCandidateCount = unauthorisedCandidateCount;
        UnavailableProviderCount = unavailableProviderCount;
        UnadvertisedModelCount = unadvertisedModelCount;
        PolicyRejectedCandidateCount = policyRejectedCandidateCount;
        RankingOrder = AuditEventValidation.Required(rankingOrder, nameof(rankingOrder), 256);
        ProviderId = providerId is null ? null : AuditEventValidation.Required(providerId, nameof(providerId), 64);
        ModelId = modelId is null ? null : AuditEventValidation.Required(modelId, nameof(modelId), 191);
        ArgumentNullException.ThrowIfNull(unavailableCriteria);
        UnavailableCriteria = unavailableCriteria.Length == 0
            ? string.Empty
            : AuditEventValidation.Required(unavailableCriteria, nameof(unavailableCriteria), 256);
        if ((outcome == "Selected") != (ProviderId is not null && ModelId is not null))
        {
            throw new ArgumentException("Selected outcomes require a provider and model; no-selection outcomes must omit them.");
        }

        if ((outcome == "Selected" && eligibleCandidateCount == 0) ||
            (outcome == "NoEligibleRoute" && eligibleCandidateCount != 0))
        {
            throw new ArgumentException("Outcome and eligible-candidate count must agree.", nameof(eligibleCandidateCount));
        }
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset? occurredAt = null) =>
        AuditEvent.CreateUnpersisted(
            Guid.NewGuid(),
            tenantId,
            executionId,
            AuditEventKind.Model,
            "ModelRoutingSelection",
            actorId,
            SelectionId,
            AuditEventPhase.Observed,
            occurredAt ?? DateTimeOffset.UtcNow,
            Optional(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["selectionId"] = SelectionId.ToString("D"),
                    ["policyId"] = PolicyId,
                    ["outcome"] = Outcome,
                    ["reasonCode"] = ReasonCode,
                    ["configuredCandidateCount"] = ConfiguredCandidateCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["eligibleCandidateCount"] = EligibleCandidateCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["unauthorisedCandidateCount"] = UnauthorisedCandidateCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["unavailableProviderCount"] = UnavailableProviderCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["unadvertisedModelCount"] = UnadvertisedModelCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["policyRejectedCandidateCount"] = PolicyRejectedCandidateCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["rankingOrder"] = RankingOrder
                },
                ("providerId", ProviderId),
                ("modelId", ModelId),
                ("unavailableCriteria", UnavailableCriteria.Length == 0 ? null : UnavailableCriteria)));
}

/// <summary>
/// Role-based routing decision. Candidates are recorded in operator priority order as
/// <c>position:providerId/modelId:outcome</c> entries separated by ';'. No prompts or secrets are recorded.
/// </summary>
public sealed record ModelRoleRoutingEvent
{
    public Guid SelectionId { get; }
    public string Role { get; }
    public string DataClassification { get; }
    public string? PolicyId { get; }
    public string Outcome { get; }
    public string ReasonCode { get; }
    public int CandidateCount { get; }
    public int EligibleCandidateCount { get; }
    public string Candidates { get; }
    public string? ProviderId { get; }
    public string? ModelId { get; }
    public int? PriorityPosition { get; }

    public ModelRoleRoutingEvent(
        Guid selectionId,
        string role,
        string dataClassification,
        string? policyId,
        string outcome,
        string reasonCode,
        int candidateCount,
        int eligibleCandidateCount,
        string candidates,
        string? providerId = null,
        string? modelId = null,
        int? priorityPosition = null)
    {
        SelectionId = AuditEventValidation.Required(selectionId, nameof(selectionId));
        Role = AuditEventValidation.Code(role, nameof(role));
        DataClassification = AuditEventValidation.Code(dataClassification, nameof(dataClassification));
        PolicyId = policyId is null ? null : AuditEventValidation.Code(policyId, nameof(policyId));
        Outcome = AuditEventValidation.Code(outcome, nameof(outcome));
        if (outcome is not ("Selected" or "NoEligibleRoute"))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome));
        }

        ReasonCode = AuditEventValidation.Code(reasonCode, nameof(reasonCode));
        if (candidateCount < 0 || eligibleCandidateCount < 0 || eligibleCandidateCount > candidateCount)
        {
            throw new ArgumentOutOfRangeException(nameof(candidateCount));
        }

        CandidateCount = candidateCount;
        EligibleCandidateCount = eligibleCandidateCount;
        ArgumentNullException.ThrowIfNull(candidates);
        Candidates = candidates.Length == 0
            ? string.Empty
            : AuditEventValidation.Required(candidates, nameof(candidates), 16_384);
        ProviderId = providerId is null ? null : AuditEventValidation.Required(providerId, nameof(providerId), 64);
        ModelId = modelId is null ? null : AuditEventValidation.Required(modelId, nameof(modelId), 191);
        if (priorityPosition is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(priorityPosition));
        }

        PriorityPosition = priorityPosition;
        var selected = outcome == "Selected";
        if (selected != (ProviderId is not null && ModelId is not null && PriorityPosition is not null) ||
            selected != (eligibleCandidateCount > 0))
        {
            throw new ArgumentException("Selected outcomes require a route and eligible candidates; no-selection outcomes must omit them.");
        }
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset? occurredAt = null) =>
        AuditEvent.CreateUnpersisted(
            Guid.NewGuid(),
            tenantId,
            executionId,
            AuditEventKind.Model,
            "ModelRoleRoutingSelection",
            actorId,
            SelectionId,
            AuditEventPhase.Observed,
            occurredAt ?? DateTimeOffset.UtcNow,
            Optional(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["selectionId"] = SelectionId.ToString("D"),
                    ["role"] = Role,
                    ["dataClassification"] = DataClassification,
                    ["outcome"] = Outcome,
                    ["reasonCode"] = ReasonCode,
                    ["candidateCount"] = CandidateCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["eligibleCandidateCount"] = EligibleCandidateCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
                },
                ("policyId", PolicyId),
                ("candidates", Candidates.Length == 0 ? null : Candidates),
                ("providerId", ProviderId),
                ("modelId", ModelId),
                ("priorityPosition", PriorityPosition?.ToString(System.Globalization.CultureInfo.InvariantCulture))));
}

/// <summary>
/// One failed attempt on a role route and the fallback decision taken: <c>FallbackToNextRoute</c> only when the
/// failure is definitely not delivered, otherwise <c>FallbackRefused</c>; <c>NoFurtherRoute</c> when exhausted.
/// </summary>
public sealed record ModelRouteFallbackEvent
{
    public Guid SelectionId { get; }
    public Guid OperationId { get; }
    public Guid AttemptOperationId { get; }
    public string Role { get; }
    public int PriorityPosition { get; }
    public string ProviderId { get; }
    public string ModelId { get; }
    public string FailureClass { get; }
    public string ErrorCode { get; }
    public string Decision { get; }
    public int? NextPriorityPosition { get; }

    public ModelRouteFallbackEvent(
        Guid selectionId,
        Guid operationId,
        Guid attemptOperationId,
        string role,
        int priorityPosition,
        string providerId,
        string modelId,
        string failureClass,
        string errorCode,
        string decision,
        int? nextPriorityPosition = null)
    {
        SelectionId = AuditEventValidation.Required(selectionId, nameof(selectionId));
        OperationId = AuditEventValidation.Required(operationId, nameof(operationId));
        AttemptOperationId = AuditEventValidation.Required(attemptOperationId, nameof(attemptOperationId));
        Role = AuditEventValidation.Code(role, nameof(role));
        if (priorityPosition < 1 || nextPriorityPosition <= priorityPosition)
        {
            throw new ArgumentOutOfRangeException(nameof(priorityPosition));
        }

        PriorityPosition = priorityPosition;
        ProviderId = AuditEventValidation.Required(providerId, nameof(providerId), 64);
        ModelId = AuditEventValidation.Required(modelId, nameof(modelId), 191);
        FailureClass = AuditEventValidation.Code(failureClass, nameof(failureClass));
        ErrorCode = AuditEventValidation.Code(errorCode, nameof(errorCode));
        Decision = AuditEventValidation.Code(decision, nameof(decision));
        if (decision is not ("FallbackToNextRoute" or "FallbackRefused" or "NoFurtherRoute") ||
            (decision == "FallbackToNextRoute") != (nextPriorityPosition is not null))
        {
            throw new ArgumentOutOfRangeException(nameof(decision));
        }

        NextPriorityPosition = nextPriorityPosition;
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset? occurredAt = null) =>
        AuditEvent.CreateUnpersisted(
            Guid.NewGuid(),
            tenantId,
            executionId,
            AuditEventKind.Model,
            "ModelRouteFallback",
            actorId,
            OperationId,
            AuditEventPhase.Observed,
            occurredAt ?? DateTimeOffset.UtcNow,
            Optional(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["selectionId"] = SelectionId.ToString("D"),
                    ["attemptOperationId"] = AttemptOperationId.ToString("D"),
                    ["role"] = Role,
                    ["priorityPosition"] = PriorityPosition.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["providerId"] = ProviderId,
                    ["modelId"] = ModelId,
                    ["failureClass"] = FailureClass,
                    ["errorCode"] = ErrorCode,
                    ["decision"] = Decision
                },
                ("nextPriorityPosition", NextPriorityPosition?.ToString(System.Globalization.CultureInfo.InvariantCulture))));
}

/// <summary>
/// Conversation history loaded before role routing. Records counts and classifications only, never content. The
/// effective classification is the highest of the requested classification, any projected context ceiling and every
/// turn ever recorded in the conversation.
/// </summary>
public sealed record ConversationHistoryLoadEvent
{
    public Guid OperationId { get; }
    public Guid ConversationId { get; }
    public long Version { get; }
    public int RetainedTurnCount { get; }
    public long EvictedTurnCount { get; }
    public string? HistoryClassification { get; }
    public string RequestClassification { get; }
    public string EffectiveClassification { get; }

    public ConversationHistoryLoadEvent(
        Guid operationId,
        Guid conversationId,
        long version,
        int retainedTurnCount,
        long evictedTurnCount,
        string? historyClassification,
        string requestClassification,
        string effectiveClassification)
    {
        OperationId = AuditEventValidation.Required(operationId, nameof(operationId));
        ConversationId = AuditEventValidation.Required(conversationId, nameof(conversationId));
        if (version < 0 || retainedTurnCount < 0 || evictedTurnCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(version));
        }

        Version = version;
        RetainedTurnCount = retainedTurnCount;
        EvictedTurnCount = evictedTurnCount;
        HistoryClassification = historyClassification is null
            ? null
            : AuditEventValidation.Code(historyClassification, nameof(historyClassification));
        RequestClassification = AuditEventValidation.Code(requestClassification, nameof(requestClassification));
        EffectiveClassification = AuditEventValidation.Code(effectiveClassification, nameof(effectiveClassification));
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset? occurredAt = null) =>
        AuditEvent.CreateUnpersisted(
            Guid.NewGuid(),
            tenantId,
            executionId,
            AuditEventKind.Model,
            "ConversationHistoryLoaded",
            actorId,
            OperationId,
            AuditEventPhase.Observed,
            occurredAt ?? DateTimeOffset.UtcNow,
            Optional(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["conversationId"] = ConversationId.ToString("D"),
                    ["historyVersion"] = Version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["retainedTurnCount"] = RetainedTurnCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["evictedTurnCount"] = EvictedTurnCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["requestClassification"] = RequestClassification,
                    ["effectiveClassification"] = EffectiveClassification
                },
                ("historyClassification", HistoryClassification)));
}

/// <summary>
/// The outcome of recording a completed exchange in conversation history: <c>Appended</c>, <c>AlreadyRecorded</c>,
/// <c>VersionConflict</c>, <c>OperationConflict</c> or <c>Failed</c>. Content is represented only by its SHA-256 digest.
/// </summary>
public sealed record ConversationHistoryAppendEvent
{
    public Guid OperationId { get; }
    public Guid AttemptOperationId { get; }
    public Guid ConversationId { get; }
    public string Outcome { get; }
    public long LoadedVersion { get; }
    public long? RecordedVersion { get; }
    public string ProviderId { get; }
    public string ModelId { get; }
    public string? ErrorCode { get; }
    public string? ExchangeHash { get; }

    public ConversationHistoryAppendEvent(
        Guid operationId,
        Guid attemptOperationId,
        Guid conversationId,
        string outcome,
        long loadedVersion,
        long? recordedVersion,
        string providerId,
        string modelId,
        string? errorCode = null,
        string? exchangeHash = null)
    {
        OperationId = AuditEventValidation.Required(operationId, nameof(operationId));
        AttemptOperationId = AuditEventValidation.Required(attemptOperationId, nameof(attemptOperationId));
        ConversationId = AuditEventValidation.Required(conversationId, nameof(conversationId));
        Outcome = AuditEventValidation.Code(outcome, nameof(outcome));
        if (outcome is not ("Appended" or "AlreadyRecorded" or "VersionConflict" or "OperationConflict" or "Failed") ||
            (outcome is "Appended" or "AlreadyRecorded") != (recordedVersion is not null))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome));
        }

        if (loadedVersion < 0 || recordedVersion < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(loadedVersion));
        }

        LoadedVersion = loadedVersion;
        RecordedVersion = recordedVersion;
        ProviderId = AuditEventValidation.Required(providerId, nameof(providerId), 64);
        ModelId = AuditEventValidation.Required(modelId, nameof(modelId), 191);
        ErrorCode = errorCode is null ? null : AuditEventValidation.Code(errorCode, nameof(errorCode));
        ExchangeHash = AuditEventValidation.OptionalHash(exchangeHash, nameof(exchangeHash));
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset? occurredAt = null) =>
        AuditEvent.CreateUnpersisted(
            Guid.NewGuid(),
            tenantId,
            executionId,
            AuditEventKind.Model,
            "ConversationHistoryAppendOutcome",
            actorId,
            OperationId,
            AuditEventPhase.Observed,
            occurredAt ?? DateTimeOffset.UtcNow,
            Optional(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["conversationId"] = ConversationId.ToString("D"),
                    ["attemptOperationId"] = AttemptOperationId.ToString("D"),
                    ["outcome"] = Outcome,
                    ["loadedVersion"] = LoadedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["providerId"] = ProviderId,
                    ["modelId"] = ModelId
                },
                ("recordedVersion", RecordedVersion?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("errorCode", ErrorCode),
                ("exchangeSha256", ExchangeHash)));
}

public sealed record ProviderExecutionEvent
{
    public string ProviderId { get; }
    public string ModelId { get; }
    public string AgentId { get; }
    public string AgentRole { get; }
    public Guid OperationId { get; }
    public AuditEventPhase Phase { get; }
    public string Outcome { get; }
    public string? ProviderRequestId { get; }
    public string InputHash { get; }
    public string? OutputHash { get; }
    public string? ErrorCode { get; }
    public long? InputTokens { get; }
    public long? OutputTokens { get; }
    public string CostKnowledge { get; }
    public decimal? CostAmount { get; }
    public string? CostCurrency { get; }
    public int? HistoryTurnCount { get; }
    public int? HistoryOmittedTurnCount { get; }
    public string? HistoryHash { get; }
    public Guid? OriginalOperationId { get; }
    public bool ReconciliationOnly { get; }
    public string? LocalDevice { get; }
    public string? ExecutionProvider { get; }
    public string? ModelVariant { get; }

    public ProviderExecutionEvent(
        string providerId,
        string modelId,
        string agentId,
        string agentRole,
        Guid operationId,
        AuditEventPhase phase,
        string outcome,
        string inputHash,
        string? providerRequestId = null,
        string? outputHash = null,
        string? errorCode = null,
        long? inputTokens = null,
        long? outputTokens = null,
        string costKnowledge = "Unknown",
        decimal? costAmount = null,
        string? costCurrency = null,
        int? historyTurnCount = null,
        int? historyOmittedTurnCount = null,
        string? historyHash = null,
        Guid? originalOperationId = null,
        bool reconciliationOnly = false,
        string? localDevice = null,
        string? executionProvider = null,
        string? modelVariant = null)
    {
        ProviderId = AuditEventValidation.Required(providerId, nameof(providerId), 64);
        ModelId = AuditEventValidation.Required(modelId, nameof(modelId), 191);
        AgentId = AuditEventValidation.Required(agentId, nameof(agentId), 256);
        AgentRole = AuditEventValidation.Required(agentRole, nameof(agentRole), 32);
        OperationId = AuditEventValidation.Required(operationId, nameof(operationId));
        Phase = AuditEventValidation.OperationPhase(phase);
        Outcome = AuditEventValidation.Required(outcome, nameof(outcome), 32);
        if (providerRequestId is { Length: > 256 } || providerRequestId?.Any(char.IsControl) == true)
        {
            throw new ArgumentException("Provider request identifiers must be bounded and contain no control characters.", nameof(providerRequestId));
        }

        ProviderRequestId = providerRequestId;
        InputHash = AuditEventValidation.OptionalHash(inputHash, nameof(inputHash))
            ?? throw new ArgumentException("An input hash is required.", nameof(inputHash));
        OutputHash = AuditEventValidation.OptionalHash(outputHash, nameof(outputHash));
        ErrorCode = errorCode is null ? null : AuditEventValidation.Code(errorCode, nameof(errorCode));
        if (inputTokens < 0 || outputTokens < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(inputTokens), "Token counts must not be negative.");
        }

        if (costKnowledge is not ("Unknown" or "Estimated" or "Reported"))
        {
            throw new ArgumentOutOfRangeException(nameof(costKnowledge));
        }

        if (costKnowledge == "Unknown")
        {
            if (costAmount is not null || costCurrency is not null)
            {
                throw new ArgumentException("Unknown costs cannot include an amount or currency.");
            }
        }
        else if (costAmount is null or < 0 ||
                 costCurrency is null ||
                 costCurrency.Length != 3 ||
                 costCurrency.Any(character => character is < 'A' or > 'Z'))
        {
            throw new ArgumentException("Known costs require a non-negative amount and uppercase currency code.");
        }

        InputTokens = inputTokens;
        OutputTokens = outputTokens;
        CostKnowledge = costKnowledge;
        CostAmount = costAmount;
        CostCurrency = costCurrency;
        if (historyTurnCount < 0 || historyOmittedTurnCount < 0 ||
            (historyTurnCount is null) != (historyHash is null) ||
            (historyTurnCount is null) != (historyOmittedTurnCount is null))
        {
            throw new ArgumentException("History audit values must be non-negative and supplied together.");
        }

        HistoryTurnCount = historyTurnCount;
        HistoryOmittedTurnCount = historyOmittedTurnCount;
        HistoryHash = AuditEventValidation.OptionalHash(historyHash, nameof(historyHash));
        OriginalOperationId = originalOperationId;
        ReconciliationOnly = reconciliationOnly;
        LocalDevice = localDevice is null ? null : AuditEventValidation.Required(localDevice, nameof(localDevice), 8);
        ExecutionProvider = executionProvider is null ? null : AuditEventValidation.Required(executionProvider, nameof(executionProvider), 64);
        ModelVariant = modelVariant is null ? null : AuditEventValidation.Required(modelVariant, nameof(modelVariant), 191);
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset? occurredAt = null) =>
        AuditEvent.CreateUnpersisted(
            Guid.NewGuid(),
            tenantId,
            executionId,
            AuditEventKind.Provider,
            "ProviderExecution",
            actorId,
            OperationId,
            Phase,
            occurredAt ?? DateTimeOffset.UtcNow,
            Optional(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["providerId"] = ProviderId,
                    ["modelId"] = ModelId,
                    ["agentId"] = AgentId,
                    ["agentRole"] = AgentRole,
                    ["outcome"] = Outcome,
                    ["inputHash"] = InputHash,
                    ["costKnowledge"] = CostKnowledge
                },
                ("providerRequestId", ProviderRequestId),
                ("outputHash", OutputHash),
                ("errorCode", ErrorCode),
                ("inputTokens", InputTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("outputTokens", OutputTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("costAmount", CostAmount?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("costCurrency", CostCurrency),
                ("historyTurnCount", HistoryTurnCount?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("historyOmittedTurnCount", HistoryOmittedTurnCount?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("historySha256", HistoryHash),
                ("originalOperationId", OriginalOperationId?.ToString("D")),
                ("reconciliationOnly", ReconciliationOnly ? "True" : null),
                ("localDevice", LocalDevice),
                ("executionProvider", ExecutionProvider),
                ("modelVariant", ModelVariant)));
}

public sealed record ValidationEvent
{
    public Guid ValidationId { get; }
    public string SubjectId { get; }
    public bool Passed { get; }
    public string ResultCode { get; }

    public ValidationEvent(Guid validationId, string subjectId, bool passed, string resultCode)
    {
        ValidationId = AuditEventValidation.Required(validationId, nameof(validationId));
        SubjectId = AuditEventValidation.Required(subjectId, nameof(subjectId), 256);
        Passed = passed;
        ResultCode = AuditEventValidation.Code(resultCode, nameof(resultCode));
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset? occurredAt = null) =>
        AuditEvent.Create(
            tenantId,
            executionId,
            AuditEventKind.Validation,
            "ValidationCompleted",
            actorId,
            null,
            AuditEventPhase.Observed,
            occurredAt ?? DateTimeOffset.UtcNow,
            new Dictionary<string, string>
            {
                ["validationId"] = ValidationId.ToString("D"),
                ["subjectId"] = SubjectId,
                ["passed"] = Passed.ToString(),
                ["resultCode"] = ResultCode
            });
}

public sealed record DecisionEvent
{
    public Guid DecisionId { get; }
    public string Outcome { get; }
    public string? RationaleHash { get; }

    public DecisionEvent(Guid decisionId, string outcome, string? rationaleHash = null)
    {
        DecisionId = AuditEventValidation.Required(decisionId, nameof(decisionId));
        Outcome = AuditEventValidation.Code(outcome, nameof(outcome));
        RationaleHash = AuditEventValidation.OptionalHash(rationaleHash, nameof(rationaleHash));
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset? occurredAt = null) =>
        AuditEvent.Create(
            tenantId,
            executionId,
            AuditEventKind.Decision,
            "DecisionRecorded",
            actorId,
            DecisionId,
            AuditEventPhase.Observed,
            occurredAt ?? DateTimeOffset.UtcNow,
            Optional(
                new Dictionary<string, string>
                {
                    ["decisionId"] = DecisionId.ToString("D"),
                    ["outcome"] = Outcome
                },
                ("rationaleHash", RationaleHash)),
            DecisionId);
}

public sealed record DataAccessEvent
{
    public string Operation { get; }
    public string ResourceKind { get; }
    public string ResourceId { get; }
    public bool Allowed { get; }
    public string OutcomeCode { get; }
    public Guid OperationId { get; }

    public DataAccessEvent(
        string operation,
        string resourceKind,
        string resourceId,
        bool allowed,
        string outcomeCode,
        Guid operationId)
    {
        Operation = AuditEventValidation.Code(operation, nameof(operation));
        ResourceKind = AuditEventValidation.Code(resourceKind, nameof(resourceKind));
        ResourceId = AuditEventValidation.Required(resourceId, nameof(resourceId), 512);
        Allowed = allowed;
        OutcomeCode = AuditEventValidation.Code(outcomeCode, nameof(outcomeCode));
        OperationId = AuditEventValidation.Required(operationId, nameof(operationId));
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset? occurredAt = null) =>
        AuditEvent.Create(
            tenantId,
            executionId,
            AuditEventKind.DataAccess,
            "DataAccessDecision",
            actorId,
            OperationId,
            AuditEventPhase.Observed,
            occurredAt ?? DateTimeOffset.UtcNow,
            new Dictionary<string, string>
            {
                ["operation"] = Operation,
                ["resourceKind"] = ResourceKind,
                ["resourceId"] = ResourceId,
                ["allowed"] = Allowed.ToString(),
                ["outcomeCode"] = OutcomeCode
            });
}

public sealed record McpEvent
{
    public string ServerId { get; }
    public string Method { get; }
    public Guid OperationId { get; }
    public AuditEventPhase Phase { get; }
    public string? RequestHash { get; }
    public string? ResponseHash { get; }
    public string? OutcomeCode { get; }
    public string? AgentId { get; }
    public string? ToolId { get; }

    public McpEvent(
        string serverId,
        string method,
        Guid operationId,
        AuditEventPhase phase,
        string? requestHash = null,
        string? responseHash = null,
        string? outcomeCode = null,
        string? agentId = null,
        string? toolId = null)
    {
        ServerId = AuditEventValidation.Required(serverId, nameof(serverId), 256);
        Method = AuditEventValidation.Required(method, nameof(method), 128);
        OperationId = AuditEventValidation.Required(operationId, nameof(operationId));
        Phase = AuditEventValidation.OperationPhase(phase);
        RequestHash = AuditEventValidation.OptionalHash(requestHash, nameof(requestHash));
        ResponseHash = AuditEventValidation.OptionalHash(responseHash, nameof(responseHash));
        OutcomeCode = outcomeCode is null ? null : AuditEventValidation.Code(outcomeCode, nameof(outcomeCode));
        AgentId = agentId is null ? null : AuditEventValidation.Required(agentId, nameof(agentId), 256);
        ToolId = toolId is null ? null : AuditEventValidation.Required(toolId, nameof(toolId), 128);
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset? occurredAt = null) =>
        AuditEvent.Create(
            tenantId,
            executionId,
            AuditEventKind.Mcp,
            "McpInteraction",
            actorId,
            OperationId,
            Phase,
            occurredAt ?? DateTimeOffset.UtcNow,
            Optional(
                new Dictionary<string, string> { ["serverId"] = ServerId, ["method"] = Method },
                ("requestHash", RequestHash),
                ("responseHash", ResponseHash),
                ("outcomeCode", OutcomeCode),
                ("agentId", AgentId),
                ("toolId", ToolId)));
}

public sealed record GovernedOperationEvent
{
    public AuditEventKind Kind { get; }
    public string Action { get; }
    public string ResourceKind { get; }
    public string ResourceId { get; }
    public Guid OperationId { get; }
    public AuditEventPhase Phase { get; }
    public string? OutcomeCode { get; }

    public GovernedOperationEvent(
        AuditEventKind kind,
        string action,
        string resourceKind,
        string resourceId,
        Guid operationId,
        AuditEventPhase phase,
        string? outcomeCode = null)
    {
        if (!Enum.IsDefined(kind) || kind is AuditEventKind.Governance)
        {
            throw new ArgumentOutOfRangeException(nameof(kind), "Governed operation events require a defined action audit kind.");
        }

        Kind = kind;
        Action = AuditEventValidation.Code(action, nameof(action));
        ResourceKind = AuditEventValidation.Code(resourceKind, nameof(resourceKind));
        ResourceId = AuditEventValidation.Required(resourceId, nameof(resourceId), 512);
        OperationId = AuditEventValidation.Required(operationId, nameof(operationId));
        Phase = AuditEventValidation.OperationPhase(phase);
        OutcomeCode = outcomeCode is null ? null : AuditEventValidation.Code(outcomeCode, nameof(outcomeCode));
    }

    public AuditEvent ToAuditEvent(
        Guid tenantId,
        Guid executionId,
        string actorId,
        DateTimeOffset? occurredAt = null) =>
        AuditEvent.Create(
            tenantId,
            executionId,
            Kind,
            "GovernedOperation",
            actorId,
            OperationId,
            Phase,
            occurredAt ?? DateTimeOffset.UtcNow,
            Optional(
                new Dictionary<string, string>
                {
                    ["action"] = Action,
                    ["resourceKind"] = ResourceKind,
                    ["resourceId"] = ResourceId
                },
                ("outcomeCode", OutcomeCode)));
}

internal static class AuditEventValidation
{
    public static Guid Required(Guid value, string parameterName) =>
        value == Guid.Empty ? throw new ArgumentException("A non-empty identifier is required.", parameterName) : value;

    public static string Required(string value, string parameterName, int maxLength) =>
        string.IsNullOrWhiteSpace(value) || value.Length > maxLength || value.Any(char.IsControl)
            ? throw new ArgumentException("A valid non-empty audit identifier is required.", parameterName)
            : value;

    public static string Code(string value, string parameterName)
    {
        Required(value, parameterName, 128);
        if (value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '_' and not '-'))
        {
            throw new ArgumentException("Audit codes may contain only letters, digits, dots, underscores and hyphens.", parameterName);
        }

        return value;
    }

    public static string? OptionalHash(string? value, string parameterName)
    {
        if (value is not null && !AuditEventIntegrity.IsHash(value))
        {
            throw new ArgumentException("Content evidence must be a SHA-256 hexadecimal digest, not raw content.", parameterName);
        }

        return value;
    }

    public static AuditEventPhase OperationPhase(AuditEventPhase phase) =>
        phase is AuditEventPhase.Started or AuditEventPhase.Completed or AuditEventPhase.Failed
            ? phase
            : throw new ArgumentOutOfRangeException(nameof(phase), "Operation events require a Started, Completed or Failed phase.");
}

internal static class AuditEventAttributes
{
    public static IReadOnlyDictionary<string, string> Optional(
        Dictionary<string, string> values,
        params (string Key, string? Value)[] optionalValues)
    {
        foreach (var (key, value) in optionalValues)
        {
            if (value is not null)
            {
                values.Add(key, value);
            }
        }

        return values;
    }
}

public static class AuditEventIntegrity
{
    public const string GenesisHash = "0000000000000000000000000000000000000000000000000000000000000000";

    public static string SerializePayload(AuditEvent auditEvent)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        return JsonSerializer.Serialize(CreatePayload(
            auditEvent.EventId,
            auditEvent.TenantId,
            auditEvent.ExecutionId,
            auditEvent.SequenceNumber,
            auditEvent.Kind,
            auditEvent.Name,
            auditEvent.ActorId,
            auditEvent.OperationId,
            auditEvent.Phase,
            auditEvent.OccurredAt,
            auditEvent.RecordedAt,
            auditEvent.PreviousHash,
            auditEvent.Attributes));
    }

    public static AuditEvent PrepareForStorage(
        AuditEvent auditEvent,
        long sequenceNumber,
        DateTimeOffset recordedAt,
        string previousHash)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        if (auditEvent.IsPersisted)
        {
            throw new ArgumentException("Only a new audit event can be appended.", nameof(auditEvent));
        }

        if (sequenceNumber <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sequenceNumber));
        }

        if (!IsHash(previousHash))
        {
            throw new ArgumentException("The previous hash must be a SHA-256 hexadecimal digest.", nameof(previousHash));
        }

        recordedAt = recordedAt.ToUniversalTime();
        var payload = CreatePayload(
            auditEvent.EventId,
            auditEvent.TenantId,
            auditEvent.ExecutionId,
            sequenceNumber,
            auditEvent.Kind,
            auditEvent.Name,
            auditEvent.ActorId,
            auditEvent.OperationId,
            auditEvent.Phase,
            auditEvent.OccurredAt,
            recordedAt,
            previousHash,
            auditEvent.Attributes);
        var eventHash = ComputeHash(previousHash, JsonSerializer.Serialize(payload));
        return AuditEvent.Restore(
            auditEvent.EventId,
            auditEvent.TenantId,
            auditEvent.ExecutionId,
            auditEvent.Kind,
            auditEvent.Name,
            auditEvent.ActorId,
            auditEvent.OperationId,
            auditEvent.Phase,
            auditEvent.OccurredAt,
            auditEvent.Attributes,
            sequenceNumber,
            recordedAt,
            previousHash,
            eventHash);
    }

    public static string ComputeHash(string previousHash, string payload)
    {
        if (!IsHash(previousHash))
        {
            throw new ArgumentException("The previous hash must be a SHA-256 hexadecimal digest.", nameof(previousHash));
        }

        var bytes = Encoding.UTF8.GetBytes(previousHash + "\n" + payload);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    public static bool IsHash(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    public static bool Verify(AuditEvent auditEvent)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        return auditEvent.IsPersisted &&
               StringComparer.OrdinalIgnoreCase.Equals(
                   auditEvent.EventHash,
                   ComputeHash(auditEvent.PreviousHash!, SerializePayload(auditEvent)));
    }

    public static bool HasSameContent(AuditEvent persisted, AuditEvent incoming)
    {
        ArgumentNullException.ThrowIfNull(persisted);
        ArgumentNullException.ThrowIfNull(incoming);
        return persisted.EventId == incoming.EventId &&
               persisted.TenantId == incoming.TenantId &&
               persisted.ExecutionId == incoming.ExecutionId &&
               persisted.Kind == incoming.Kind &&
               StringComparer.Ordinal.Equals(persisted.Name, incoming.Name) &&
               StringComparer.Ordinal.Equals(persisted.ActorId, incoming.ActorId) &&
               persisted.OperationId == incoming.OperationId &&
               persisted.Phase == incoming.Phase &&
               persisted.OccurredAt == incoming.OccurredAt &&
               persisted.Attributes.Count == incoming.Attributes.Count &&
               persisted.Attributes.All(pair =>
                   incoming.Attributes.TryGetValue(pair.Key, out var value) &&
                   StringComparer.Ordinal.Equals(pair.Value, value));
    }

    private sealed record AuditEventPayload(
        Guid EventId,
        Guid TenantId,
        Guid ExecutionId,
        long SequenceNumber,
        AuditEventKind Kind,
        string Name,
        string ActorId,
        Guid? OperationId,
        AuditEventPhase Phase,
        DateTimeOffset OccurredAt,
        DateTimeOffset? RecordedAt,
        string? PreviousHash,
        IReadOnlyDictionary<string, string> Attributes);

    private static AuditEventPayload CreatePayload(
        Guid eventId,
        Guid tenantId,
        Guid executionId,
        long sequenceNumber,
        AuditEventKind kind,
        string name,
        string actorId,
        Guid? operationId,
        AuditEventPhase phase,
        DateTimeOffset occurredAt,
        DateTimeOffset? recordedAt,
        string? previousHash,
        IReadOnlyDictionary<string, string> attributes) =>
        new(
            eventId,
            tenantId,
            executionId,
            sequenceNumber,
            kind,
            name,
            actorId,
            operationId,
            phase,
            occurredAt,
            recordedAt,
            previousHash,
            attributes);
}
