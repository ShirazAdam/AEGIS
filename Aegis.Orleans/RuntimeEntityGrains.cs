using Aegis.Audit;
using Aegis.ExecutionGraph;
using Orleans;
using Orleans.Runtime;

namespace Aegis.Orleans;

[GenerateSerializer]
public sealed class RuntimeEntityState
{
    [Id(0)] public Guid TenantId { get; set; }
    [Id(1)] public Guid EntityId { get; set; }
    [Id(2)] public Guid ExecutionId { get; set; }
    [Id(3)] public RuntimeEntityKind Kind { get; set; }
    [Id(4)] public string Name { get; set; } = string.Empty;
    [Id(5)] public RuntimeEntityStatus Status { get; set; }
    [Id(6)] public long Version { get; set; }
    [Id(7)] public DateTimeOffset UpdatedAt { get; set; }
    [Id(8)] public Guid? ParentId { get; set; }
    [Id(9)] public DateTimeOffset? ScheduledAt { get; set; }
    [Id(10)] public string ActorId { get; set; } = string.Empty;
}

public abstract class RuntimeEntityGrainBase : Grain, IRuntimeEntityGrain
{
    private readonly IPersistentState<RuntimeEntityState> _state;
    private readonly IRuntimeOperationAuthorizer _authorizer;
    private readonly IExecutionGraph _graph;
    private readonly IAuditEventStore _auditStore;
    private readonly RuntimeEntityKind _kind;

    protected RuntimeEntityGrainBase(
        IPersistentState<RuntimeEntityState> state,
        IRuntimeOperationAuthorizer authorizer,
        IExecutionGraph graph,
        IAuditEventStore auditStore,
        RuntimeEntityKind kind)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _authorizer = authorizer ?? throw new ArgumentNullException(nameof(authorizer));
        _graph = graph ?? throw new ArgumentNullException(nameof(graph));
        _auditStore = auditStore ?? throw new ArgumentNullException(nameof(auditStore));
        _kind = kind;
    }

    public async Task<RuntimeEntitySnapshot?> GetAsync(Guid tenantId, Guid executionId)
    {
        var (keyTenantId, entityId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        ValidateTenant(tenantId, keyTenantId);
        if (executionId == Guid.Empty)
        {
            throw new ArgumentException("An execution identifier is required.", nameof(executionId));
        }

        return await _authorizer.ExecuteAsync(
            tenantId,
            executionId,
            _kind,
            entityId,
            write: false,
            _ =>
            {
                var result = _state.State.EntityId == Guid.Empty
                    ? null
                    : _state.State.ExecutionId == executionId
                        ? Snapshot(_state.State)
                        : throw new InvalidOperationException("The entity belongs to a different execution.");
                return ValueTask.FromResult(result);
            });
    }

    public async Task<RuntimeEntitySnapshot> UpsertAsync(RuntimeEntityUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        ValidateUpdate(update);
        var (keyTenantId, entityId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        ValidateTenant(update.TenantId, keyTenantId);
        var actorId = await _authorizer.GetRequiredActorIdAsync(update.TenantId, update.ExecutionId);

        return await _authorizer.ExecuteAsync(
            update.TenantId,
            update.ExecutionId,
            _kind,
            entityId,
            write: true,
            async cancellationToken =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = _state.State;
                var isNew = current.EntityId == Guid.Empty;
                if (isNew)
                {
                    if (update.ExpectedVersion != 0 || update.Status != RuntimeEntityStatus.Created)
                    {
                        throw new InvalidOperationException(
                            "A runtime entity must be created at version zero with Created status.");
                    }
                }
                else
                {
                    ValidateStoredIdentity(current, update.TenantId, entityId);
                    if (current.ExecutionId != update.ExecutionId)
                    {
                        throw new InvalidOperationException("An entity cannot move between executions.");
                    }

                    if (current.Version == update.ExpectedVersion + 1 &&
                        current.Status == update.Status &&
                        StringComparer.Ordinal.Equals(current.Name, update.Name) &&
                        current.ParentId == update.ParentId &&
                        current.ScheduledAt == update.ScheduledAt?.ToUniversalTime() &&
                        current.UpdatedAt == update.OccurredAt.ToUniversalTime())
                    {
                        return Snapshot(current);
                    }

                    if (update.ExpectedVersion != current.Version)
                    {
                        throw new InvalidOperationException("The runtime entity version has changed.");
                    }

                    if (!CanTransition(current.Status, update.Status))
                    {
                        throw new InvalidOperationException(
                            $"The runtime entity cannot transition from '{current.Status}' to '{update.Status}'.");
                    }
                }

                var nextVersion = isNew ? 1 : checked(current.Version + 1);
                var eventId = StableRuntimeId.Create(
                    update.TenantId,
                    entityId,
                    _kind,
                    nextVersion,
                    update.Status);

                if (_kind is RuntimeEntityKind.Goal or RuntimeEntityKind.Task)
                {
                    if (isNew)
                    {
                        await EnsureEntityNodeAsync(
                            update.TenantId,
                            entityId,
                            update.ExecutionId,
                            update.Name,
                            update.Status,
                            update.OccurredAt,
                            cancellationToken);
                    }
                    else
                    {
                        await EnsureDecisionNodeAsync(
                            update.TenantId,
                            entityId,
                            update.ExecutionId,
                            update.Status,
                            nextVersion,
                            update.OccurredAt,
                            eventId,
                            cancellationToken);
                    }
                }

                await AppendStatusEventAsync(
                    update.TenantId,
                    update.ExecutionId,
                    entityId,
                    update.Status,
                    actorId,
                    update.OccurredAt,
                    eventId,
                    cancellationToken);

                _state.State = new RuntimeEntityState
                {
                    TenantId = update.TenantId,
                    EntityId = entityId,
                    ExecutionId = update.ExecutionId,
                    Kind = _kind,
                    Name = isNew ? ValidateName(update.Name) : current.Name,
                    Status = update.Status,
                    Version = nextVersion,
                    UpdatedAt = update.OccurredAt.ToUniversalTime(),
                    ParentId = isNew ? update.ParentId : current.ParentId,
                    ScheduledAt = update.ScheduledAt?.ToUniversalTime(),
                    ActorId = actorId
                };
                await _state.WriteStateAsync();
                return Snapshot(_state.State);
            });
    }

    protected RuntimeEntityState CurrentState => _state.State;

    protected async Task<RuntimeEntitySnapshot> ScheduleEntityAsync(
        Guid tenantId,
        Guid executionId,
        long expectedVersion,
        DateTimeOffset dueAt,
        DateTimeOffset occurredAt)
    {
        var (keyTenantId, _) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        ValidateTenant(tenantId, keyTenantId);
        var current = await GetAsync(tenantId, executionId)
            ?? throw new InvalidOperationException("A task must be created before it can be scheduled.");
        if (current.ExecutionId != executionId)
        {
            throw new InvalidOperationException("The task belongs to a different execution.");
        }

        return await UpsertAsync(new RuntimeEntityUpdate(
            tenantId,
            executionId,
            current.Name,
            RuntimeEntityStatus.Scheduled,
            expectedVersion,
            current.ParentId,
            occurredAt,
            dueAt));
    }

    protected async Task MarkReadyFromReminderAsync()
    {
        var current = _state.State;
        if (current.EntityId == Guid.Empty ||
            current.Status != RuntimeEntityStatus.Scheduled ||
            current.ScheduledAt is not { } scheduledAt ||
            scheduledAt > DateTimeOffset.UtcNow)
        {
            return;
        }

        var occurredAt = scheduledAt.ToUniversalTime();
        var nextVersion = checked(current.Version + 1);
        var eventId = StableRuntimeId.Create(
            current.TenantId,
            current.EntityId,
            current.Kind,
            nextVersion,
            RuntimeEntityStatus.Ready);

        await EnsureDecisionNodeAsync(
            current.TenantId,
            current.EntityId,
            current.ExecutionId,
            RuntimeEntityStatus.Ready,
            nextVersion,
            occurredAt,
            eventId,
            CancellationToken.None);
        await AppendStatusEventAsync(
            current.TenantId,
            current.ExecutionId,
            current.EntityId,
            RuntimeEntityStatus.Ready,
            current.ActorId,
            occurredAt,
            eventId,
            CancellationToken.None);

        current.Status = RuntimeEntityStatus.Ready;
        current.Version = nextVersion;
        current.UpdatedAt = occurredAt;
        current.ScheduledAt = null;
        await _state.WriteStateAsync();
    }

    private async Task EnsureEntityNodeAsync(
        Guid tenantId,
        Guid entityId,
        Guid executionId,
        string name,
        RuntimeEntityStatus status,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        var nodeType = _kind == RuntimeEntityKind.Goal ? ExecutionNodeType.Goal : ExecutionNodeType.Task;
        var node = new ExecutionNode(
            tenantId,
            entityId,
            nodeType,
            ValidateName(name),
            occurredAt,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["executionId"] = executionId.ToString("D"),
                ["status"] = status.ToString()
            });
        var existing = await _graph.GetNodeAsync(tenantId, entityId, cancellationToken);
        if (existing is null)
        {
            await _graph.AddNodeAsync(node, cancellationToken);
            return;
        }

        if (existing.Type != node.Type ||
            !StringComparer.Ordinal.Equals(existing.Name, node.Name) ||
            existing.Attributes.Count != node.Attributes.Count ||
            existing.Attributes.Any(pair =>
                !node.Attributes.TryGetValue(pair.Key, out var value) ||
                !StringComparer.Ordinal.Equals(pair.Value, value)))
        {
            throw new InvalidOperationException("The graph already contains a conflicting runtime entity.");
        }
    }

    private async Task EnsureDecisionNodeAsync(
        Guid tenantId,
        Guid entityId,
        Guid executionId,
        RuntimeEntityStatus status,
        long version,
        DateTimeOffset occurredAt,
        Guid eventId,
        CancellationToken cancellationToken)
    {
        var node = new ExecutionNode(
            tenantId,
            eventId,
            ExecutionNodeType.Decision,
            $"{_kind} status {status}",
            occurredAt,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["entityId"] = entityId.ToString("D"),
                ["entityKind"] = _kind.ToString(),
                ["executionId"] = executionId.ToString("D"),
                ["status"] = status.ToString(),
                ["version"] = version.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
        var existing = await _graph.GetNodeAsync(tenantId, eventId, cancellationToken);
        if (existing is null)
        {
            await _graph.AddNodeAsync(node, cancellationToken);
        }
        else if (existing.Type != node.Type ||
                 !StringComparer.Ordinal.Equals(existing.Name, node.Name) ||
                 existing.Attributes.Count != node.Attributes.Count ||
                 existing.Attributes.Any(pair =>
                     !node.Attributes.TryGetValue(pair.Key, out var value) ||
                     !StringComparer.Ordinal.Equals(pair.Value, value)))
        {
            throw new InvalidOperationException("The graph already contains a conflicting runtime transition.");
        }

        var relationshipId = StableRuntimeId.Relationship(eventId, entityId);
        var outgoing = await _graph.GetRelationshipsAsync(
            tenantId,
            eventId,
            ExecutionGraphDirection.Outgoing,
            cancellationToken: cancellationToken);
        if (outgoing.Any(relationship => relationship.Id == relationshipId))
        {
            return;
        }

        await _graph.AddRelationshipAsync(
            new ExecutionRelationship(
                tenantId,
                relationshipId,
                eventId,
                entityId,
                ExecutionRelationshipType.GeneratedBy,
                occurredAt),
            cancellationToken);
    }

    private async Task AppendStatusEventAsync(
        Guid tenantId,
        Guid executionId,
        Guid entityId,
        RuntimeEntityStatus status,
        string actorId,
        DateTimeOffset occurredAt,
        Guid eventId,
        CancellationToken cancellationToken)
    {
        var auditEvent = _kind switch
        {
            RuntimeEntityKind.Goal => new GoalEvent(entityId, status.ToString())
                .ToAuditEvent(tenantId, executionId, actorId, occurredAt, eventId),
            RuntimeEntityKind.Task => new TaskEvent(entityId, status.ToString())
                .ToAuditEvent(tenantId, executionId, actorId, occurredAt, eventId),
            _ => null
        };
        if (auditEvent is not null)
        {
            await _auditStore.AppendAsync(auditEvent, cancellationToken);
        }
    }

    private static bool CanTransition(RuntimeEntityStatus current, RuntimeEntityStatus next) =>
        current switch
        {
            RuntimeEntityStatus.Created => next is RuntimeEntityStatus.Scheduled or RuntimeEntityStatus.Running
                or RuntimeEntityStatus.Cancelled or RuntimeEntityStatus.Failed,
            RuntimeEntityStatus.Scheduled => next is RuntimeEntityStatus.Ready or RuntimeEntityStatus.Cancelled
                or RuntimeEntityStatus.Failed,
            RuntimeEntityStatus.Ready => next is RuntimeEntityStatus.Running or RuntimeEntityStatus.Cancelled,
            RuntimeEntityStatus.Running => next is RuntimeEntityStatus.Succeeded or RuntimeEntityStatus.Failed
                or RuntimeEntityStatus.Cancelled,
            _ => false
        };

    private void ValidateUpdate(RuntimeEntityUpdate update)
    {
        if (update.TenantId == Guid.Empty || update.ExecutionId == Guid.Empty ||
            update.ExpectedVersion < 0 || !Enum.IsDefined(update.Status) ||
            update.OccurredAt == default ||
            update.ParentId == Guid.Empty ||
            update.ScheduledAt == DateTimeOffset.MinValue)
        {
            throw new ArgumentException("The runtime entity update contains invalid identity or state.", nameof(update));
        }

        _ = ValidateName(update.Name);
        if (_kind is RuntimeEntityKind.Task &&
            (update.Status == RuntimeEntityStatus.Scheduled) != update.ScheduledAt.HasValue)
        {
            throw new ArgumentException("Scheduled tasks require a due time and other task states must not have one.", nameof(update));
        }
    }

    private static string ValidateName(string name) =>
        string.IsNullOrWhiteSpace(name) || name.Length > 256
            ? throw new ArgumentException("A runtime entity name must contain between 1 and 256 characters.", nameof(name))
            : name;

    private static void ValidateTenant(Guid requestedTenant, Guid keyTenant)
    {
        if (requestedTenant == Guid.Empty || requestedTenant != keyTenant)
        {
            throw new InvalidOperationException("The request tenant does not match the tenant-scoped grain key.");
        }
    }

    private void ValidateStoredIdentity(RuntimeEntityState state, Guid tenantId, Guid entityId)
    {
        if (state.TenantId != tenantId || state.EntityId != entityId || state.Kind != _kind)
        {
            throw new InvalidOperationException("Persisted runtime state does not match its grain identity.");
        }
    }

    private static RuntimeEntitySnapshot Snapshot(RuntimeEntityState state) =>
        new(
            state.TenantId,
            state.EntityId,
            state.ExecutionId,
            state.Kind,
            state.Name,
            state.Status,
            state.Version,
            state.UpdatedAt,
            state.ParentId,
            state.ScheduledAt);
}

public sealed class GoalGrain(
    [PersistentState("goal", "AegisRuntime")] IPersistentState<RuntimeEntityState> state,
    IRuntimeOperationAuthorizer authorizer,
    IExecutionGraph graph,
    IAuditEventStore auditStore)
    : RuntimeEntityGrainBase(state, authorizer, graph, auditStore, RuntimeEntityKind.Goal), IGoalGrain
{
}

public sealed class TaskGrain(
    [PersistentState("task", "AegisRuntime")] IPersistentState<RuntimeEntityState> state,
    IRuntimeOperationAuthorizer authorizer,
    IExecutionGraph graph,
    IAuditEventStore auditStore)
    : RuntimeEntityGrainBase(state, authorizer, graph, auditStore, RuntimeEntityKind.Task), ITaskGrain, IRemindable
{
    private const string ReminderName = "aegis-task-schedule";
    private static readonly TimeSpan ReminderPeriod = TimeSpan.FromDays(365);
    private static readonly TimeSpan MinimumReminderDelay = TimeSpan.FromMinutes(1);

    public async Task<RuntimeEntitySnapshot> ScheduleAsync(
        Guid tenantId,
        Guid executionId,
        long expectedVersion,
        DateTimeOffset dueAt,
        DateTimeOffset occurredAt)
    {
        if (dueAt == default)
        {
            throw new ArgumentException("A task due time is required.", nameof(dueAt));
        }

        var snapshot = await ScheduleEntityAsync(
            tenantId,
            executionId,
            expectedVersion,
            dueAt.ToUniversalTime(),
            occurredAt);
        await EnsureReminderAsync();
        return snapshot;
    }

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        await base.OnActivateAsync(cancellationToken);
        await EnsureReminderAsync();
    }

    public async Task ReceiveReminder(string reminderName, TickStatus status)
    {
        if (!StringComparer.Ordinal.Equals(reminderName, ReminderName))
        {
            return;
        }

        await MarkReadyFromReminderAsync();
        var reminder = await GrainReminderExtensions.GetReminder(this, ReminderName);
        if (reminder is not null && CurrentState.Status != RuntimeEntityStatus.Scheduled)
        {
            await GrainReminderExtensions.UnregisterReminder(this, reminder);
        }
    }

    private async Task EnsureReminderAsync()
    {
        if (CurrentState.EntityId == Guid.Empty ||
            CurrentState.Status != RuntimeEntityStatus.Scheduled ||
            CurrentState.ScheduledAt is not { } dueAt)
        {
            return;
        }

        var delay = dueAt - DateTimeOffset.UtcNow;
        if (delay < MinimumReminderDelay)
        {
            delay = MinimumReminderDelay;
        }

        var reminder = await GrainReminderExtensions.GetReminder(this, ReminderName);
        if (reminder is null)
        {
            await GrainReminderExtensions.RegisterOrUpdateReminder(this, ReminderName, delay, ReminderPeriod);
        }
    }
}

internal static class StableRuntimeId
{
    public static Guid ConversationTurn(Guid conversationId, Guid turnEventId)
    {
        var value = System.Text.Encoding.UTF8.GetBytes($"{conversationId:N}/{turnEventId:N}/ConversationTurn");
        return FromHash(value);
    }

    public static Guid AgentSessionOperation(Guid conversationId, string agentId, long version)
    {
        var value = System.Text.Encoding.UTF8.GetBytes($"{conversationId:N}/{agentId}/{version}/AgentSession");
        return FromHash(value);
    }

    public static Guid ConversationHistoryTurn(Guid conversationId, Guid operationId, int index)
    {
        var value = System.Text.Encoding.UTF8.GetBytes(
            $"{conversationId:N}/{operationId:N}/{index}/ConversationHistoryTurn");
        return FromHash(value);
    }

    public static Guid ConversationHistoryEvent(
        Guid conversationId,
        Guid operationId,
        long version,
        AuditEventPhase phase,
        DateTimeOffset occurredAt)
    {
        var value = System.Text.Encoding.UTF8.GetBytes(
            $"{conversationId:N}/{operationId:N}/{version}/{occurredAt.UtcTicks}/ConversationHistory/{phase}");
        return FromHash(value);
    }

    public static Guid AgentSessionEvent(
        Guid conversationId,
        string agentId,
        long version,
        AuditEventPhase phase)
    {
        var value = System.Text.Encoding.UTF8.GetBytes(
            $"{conversationId:N}/{agentId}/{version}/AgentSession/{phase}");
        return FromHash(value);
    }

    public static Guid Create(
        Guid tenantId,
        Guid entityId,
        RuntimeEntityKind kind,
        long version,
        RuntimeEntityStatus status)
    {
        var value = System.Text.Encoding.UTF8.GetBytes(
            $"{tenantId:N}/{entityId:N}/{kind}/{version}/{status}");
        return FromHash(value);
    }

    public static Guid Relationship(Guid eventId, Guid entityId)
    {
        var value = System.Text.Encoding.UTF8.GetBytes($"{eventId:N}/{entityId:N}/GeneratedBy");
        return FromHash(value);
    }

    private static Guid FromHash(byte[] value)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(value);
        var bytes = hash.AsSpan(0, 16).ToArray();
        if (bytes.All(value => value == 0))
        {
            bytes[0] = 1;
        }

        return new Guid(bytes);
    }
}
