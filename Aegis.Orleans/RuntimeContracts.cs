using Aegis.DataContext;
using Orleans;

namespace Aegis.Orleans;

public enum RuntimeEntityKind
{
    Goal,
    Task,
    Conversation,
    Plan,
    Domain,
    SmeAgent,
    Validation,
    DataAsset,
    Policy,
    ExecutionGraph,
    Audit,
    GoalDispatch
}

public enum RuntimeEntityStatus
{
    Created,
    Scheduled,
    Ready,
    Running,
    Succeeded,
    Failed,
    Cancelled
}

[GenerateSerializer]
public sealed record RuntimeEntityUpdate(
    [property: Id(0)] Guid TenantId,
    [property: Id(1)] Guid ExecutionId,
    [property: Id(2)] string Name,
    [property: Id(3)] RuntimeEntityStatus Status,
    [property: Id(4)] long ExpectedVersion,
    [property: Id(5)] Guid? ParentId,
    [property: Id(6)] DateTimeOffset OccurredAt,
    [property: Id(7)] DateTimeOffset? ScheduledAt = null);

[GenerateSerializer]
public sealed record RuntimeEntitySnapshot(
    [property: Id(0)] Guid TenantId,
    [property: Id(1)] Guid EntityId,
    [property: Id(2)] Guid ExecutionId,
    [property: Id(3)] RuntimeEntityKind Kind,
    [property: Id(4)] string Name,
    [property: Id(5)] RuntimeEntityStatus Status,
    [property: Id(6)] long Version,
    [property: Id(7)] DateTimeOffset UpdatedAt,
    [property: Id(8)] Guid? ParentId,
    [property: Id(9)] DateTimeOffset? ScheduledAt);

[GenerateSerializer]
public sealed record RuntimePlanStep(
    [property: Id(0)] Guid TaskId,
    [property: Id(1)] IReadOnlyList<Guid> DependsOn);

[GenerateSerializer]
public sealed record RuntimePlan(
    [property: Id(0)] Guid TenantId,
    [property: Id(1)] Guid ExecutionId,
    [property: Id(2)] long ExpectedVersion,
    [property: Id(3)] IReadOnlyList<RuntimePlanStep> Steps,
    [property: Id(4)] DateTimeOffset OccurredAt);

[GenerateSerializer]
public sealed record ConversationTurnReference(
    [property: Id(0)] Guid EventId,
    [property: Id(1)] string ContentSha256,
    [property: Id(2)] DateTimeOffset RecordedAt);

[GenerateSerializer]
public sealed record ConversationSnapshot(
    [property: Id(0)] Guid TenantId,
    [property: Id(1)] Guid ConversationId,
    [property: Id(2)] Guid ExecutionId,
    [property: Id(3)] long Version,
    [property: Id(4)] IReadOnlyList<ConversationTurnReference> Turns);

[GenerateSerializer]
public enum ConversationTurnRole
{
    User,
    Assistant
}

[GenerateSerializer]
public sealed record ConversationHistoryTurn(
    [property: Id(0)] Guid OperationId,
    [property: Id(1)] string ProviderId,
    [property: Id(2)] string ModelId,
    [property: Id(3)] DataClassification Classification,
    [property: Id(4)] ConversationTurnRole Role,
    [property: Id(5)] string Text,
    [property: Id(6)] DateTimeOffset RecordedAt);

[GenerateSerializer]
public sealed record ConversationExchange(
    [property: Id(0)] Guid OperationId,
    [property: Id(1)] string ProviderId,
    [property: Id(2)] string ModelId,
    [property: Id(3)] DataClassification Classification,
    [property: Id(4)] string UserText,
    [property: Id(5)] DateTimeOffset RequestedAt,
    [property: Id(6)] string AssistantText,
    [property: Id(7)] DateTimeOffset CompletedAt);

[GenerateSerializer]
public sealed record ProtectedConversationTurn(
    [property: Id(0)] Guid OperationId,
    [property: Id(1)] ConversationTurnRole Role,
    [property: Id(2)] string Envelope);

public interface IConversationHistoryStore
{
    Task<ConversationHistoryTurn[]> ReadAsync(Guid tenantId, Guid conversationId, Guid executionId);

    Task AppendAsync(
        Guid tenantId, Guid conversationId, Guid executionId, int expectedVersion, ConversationExchange exchange);
}

[GenerateSerializer]
public sealed record RuntimeAgentSessionSnapshot(
    [property: Id(0)] Guid TenantId,
    [property: Id(1)] Guid ConversationId,
    [property: Id(2)] Guid ExecutionId,
    [property: Id(3)] string AgentId,
    [property: Id(4)] long Version,
    [property: Id(5)] string SerialisedState,
    [property: Id(6)] DateTimeOffset OccurredAt);

[GenerateSerializer]
public sealed record DataAssetMetadata(
    [property: Id(0)] Guid TenantId,
    [property: Id(1)] Guid AssetId,
    [property: Id(2)] string Name,
    [property: Id(3)] string Description,
    [property: Id(4)] DataClassification Classification,
    [property: Id(5)] string SourceReference,
    [property: Id(6)] DateTimeOffset ObservedAt,
    [property: Id(7)] long ExpectedVersion = 0,
    [property: Id(8)] long Version = 0);

[GenerateSerializer]
public sealed record RuntimeValidationResult(
    [property: Id(0)] bool IsValid,
    [property: Id(1)] IReadOnlyList<string> IssueCodes,
    [property: Id(2)] DateTimeOffset ValidatedAt);

[GenerateSerializer]
public sealed record RuntimeAuthorisationResult(
    [property: Id(0)] Guid DecisionId,
    [property: Id(1)] bool IsAllowed,
    [property: Id(2)] string ReasonCode,
    [property: Id(3)] DateTimeOffset EvaluatedAt);

[GenerateSerializer]
public sealed record RuntimeAuditEvent(
    [property: Id(0)] Guid EventId,
    [property: Id(1)] Guid TenantId,
    [property: Id(2)] Guid ExecutionId,
    [property: Id(3)] int Kind,
    [property: Id(4)] string Name,
    [property: Id(5)] string ActorId,
    [property: Id(6)] Guid? OperationId,
    [property: Id(7)] int Phase,
    [property: Id(8)] DateTimeOffset OccurredAt,
    [property: Id(9)] IReadOnlyDictionary<string, string> Attributes,
    [property: Id(10)] long SequenceNumber,
    [property: Id(11)] DateTimeOffset? RecordedAt = null,
    [property: Id(12)] string? PreviousHash = null,
    [property: Id(13)] string? EventHash = null);

public interface IRuntimeOperationAuthorizer
{
    ValueTask<string> GetRequiredActorIdAsync(
        Guid tenantId,
        Guid executionId,
        CancellationToken cancellationToken = default);

    ValueTask<TResult> ExecuteAsync<TResult>(
        Guid tenantId,
        Guid executionId,
        RuntimeEntityKind entityKind,
        Guid entityId,
        bool write,
        Func<CancellationToken, ValueTask<TResult>> operation,
        CancellationToken cancellationToken = default);
}

public interface IRuntimeEntityGrain : IGrainWithStringKey
{
    Task<RuntimeEntitySnapshot?> GetAsync(Guid tenantId, Guid executionId);
    Task<RuntimeEntitySnapshot> UpsertAsync(RuntimeEntityUpdate update);
}

public interface IGoalGrain : IRuntimeEntityGrain
{
}

public interface IGoalDispatchGrain : IGrainWithStringKey
{
    Task RecordClaimedWorkAsync(
        Guid tenantId,
        Guid executionId,
        Guid workId,
        Guid leaseToken);
}

public interface ITaskGrain : IRuntimeEntityGrain
{
    Task<RuntimeEntitySnapshot> ScheduleAsync(
        Guid tenantId,
        Guid executionId,
        long expectedVersion,
        DateTimeOffset dueAt,
        DateTimeOffset occurredAt);
}

public interface IConversationGrain : IGrainWithStringKey
{
    Task<ConversationHistoryTurn[]> GetHistoryAsync(Guid tenantId, Guid executionId);

    Task AppendExchangeAsync(Guid tenantId, Guid executionId, int expectedVersion, ConversationExchange exchange);

    Task<ConversationSnapshot> AppendTurnReferenceAsync(
        Guid tenantId,
        Guid executionId,
        ConversationTurnReference turn);

    Task<ConversationSnapshot> GetConversationAsync(Guid tenantId, Guid executionId);

    Task<RuntimeAgentSessionSnapshot?> GetAgentSessionAsync(
        Guid tenantId,
        Guid executionId,
        string agentId);

    Task<RuntimeAgentSessionSnapshot> SaveAgentSessionAsync(
        Guid tenantId,
        Guid executionId,
        string agentId,
        long expectedVersion,
        string serialisedState,
        DateTimeOffset occurredAt);
}

public interface IPlannerGrain : IGrainWithStringKey
{
    Task<RuntimePlan> SavePlanAsync(RuntimePlan plan);
    Task<RuntimePlan?> GetPlanAsync(Guid tenantId, Guid executionId);
}

public interface IDomainGrain : IRuntimeEntityGrain
{
}

public interface ISmeAgentGrain : IRuntimeEntityGrain
{
}

public interface IValidatorGrain : IGrainWithStringKey
{
    Task<RuntimeValidationResult> ValidatePlanAsync(
        Guid validationId,
        DateTimeOffset validatedAt,
        RuntimePlan plan);
}

public interface IExecutionGraphGrain : IGrainWithStringKey
{
    Task AppendNodeAsync(Guid tenantId, Guid executionId, RuntimeGraphNode node);
    Task<RuntimeGraphNode?> GetNodeAsync(Guid tenantId, Guid executionId, Guid nodeId);
    Task AppendRelationshipAsync(Guid tenantId, Guid executionId, RuntimeGraphRelationship relationship);
}

[GenerateSerializer]
public sealed record RuntimeGraphNode(
    [property: Id(0)] Guid NodeId,
    [property: Id(1)] int NodeType,
    [property: Id(2)] string Name,
    [property: Id(3)] DateTimeOffset CreatedAt,
    [property: Id(4)] IReadOnlyDictionary<string, string> Attributes);

[GenerateSerializer]
public sealed record RuntimeGraphRelationship(
    [property: Id(0)] Guid RelationshipId,
    [property: Id(1)] Guid SourceId,
    [property: Id(2)] Guid TargetId,
    [property: Id(3)] int RelationshipType,
    [property: Id(4)] DateTimeOffset CreatedAt,
    [property: Id(5)] IReadOnlyDictionary<string, string> Attributes);

public interface IDataCatalogueGrain : IGrainWithStringKey
{
    Task UpsertAssetAsync(Guid executionId, DataAssetMetadata asset);
    Task<DataAssetMetadata?> GetAssetAsync(Guid tenantId, Guid executionId, Guid assetId);
}

public interface IPolicyGrain : IGrainWithStringKey
{
    Task<RuntimeAuthorisationResult> AuthoriseAsync(
        Guid tenantId,
        Guid executionId,
        string action,
        int resourceKind,
        string resourceId);
}

public interface IAuditGrain : IGrainWithStringKey
{
    Task<RuntimeAuditEvent> AppendAsync(RuntimeAuditEvent auditEvent);
    Task<IReadOnlyList<RuntimeAuditEvent>> GetExecutionEventsAsync(Guid tenantId, Guid executionId);
}
