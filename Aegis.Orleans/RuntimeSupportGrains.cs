using Aegis.Audit;
using Aegis.DataContext;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Orleans;
using Orleans.Runtime;

namespace Aegis.Orleans;

public sealed class DomainGrain(
    [PersistentState("domain", "AegisRuntime")] IPersistentState<RuntimeEntityState> state,
    IRuntimeOperationAuthorizer authorizer,
    IExecutionGraph graph,
    IAuditEventStore auditStore)
    : RuntimeEntityGrainBase(state, authorizer, graph, auditStore, RuntimeEntityKind.Domain), IDomainGrain
{
}

public sealed class SmeAgentGrain(
    [PersistentState("agent", "AegisRuntime")] IPersistentState<RuntimeEntityState> state,
    IRuntimeOperationAuthorizer authorizer,
    IExecutionGraph graph,
    IAuditEventStore auditStore)
    : RuntimeEntityGrainBase(state, authorizer, graph, auditStore, RuntimeEntityKind.SmeAgent), ISmeAgentGrain
{
}

[GenerateSerializer]
public sealed class ConversationState
{
    [Id(0)] public Guid TenantId { get; set; }
    [Id(1)] public Guid ConversationId { get; set; }
    [Id(2)] public Guid ExecutionId { get; set; }
    [Id(3)] public long Version { get; set; }
    [Id(4)] public long TurnCount { get; set; }
    [Id(5)] public Dictionary<string, RuntimeAgentSessionSnapshot> AgentSessions { get; set; } =
        new(StringComparer.Ordinal);
    [Id(6)] public ProtectedConversationTurn[] History { get; set; } = [];
}

public sealed class ConversationGrain(
    [PersistentState("conversation", "AegisRuntime")] IPersistentState<ConversationState> state,
    IRuntimeOperationAuthorizer authorizer,
    IAuditEventStore auditStore,
    ICurrentExecutionScopeAccessor scopeAccessor,
    IAgentSessionStateProtector sessionStateProtector) : Grain, IConversationGrain
{
    public async Task<ConversationHistoryTurn[]> GetHistoryAsync(Guid tenantId, Guid executionId)
    {
        var (keyTenantId, conversationId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        ValidateKey(tenantId, executionId, keyTenantId, conversationId);
        return await authorizer.ExecuteAsync(
            tenantId, executionId, RuntimeEntityKind.Conversation, conversationId, write: false,
            async token =>
            {
                ValidateConversationState(state.State, tenantId, executionId, conversationId);
                var scope = await scopeAccessor.GetCurrentScopeAsync(token);
                if (scope is not { IsAuthenticated: true } || scope.TenantId != tenantId || scope.ExecutionId != executionId)
                {
                    throw new InvalidOperationException("A matching authenticated scope is required for conversation history.");
                }

                var history = state.State.History ?? [];
                var result = new ConversationHistoryTurn[history.Length];
                for (var index = 0; index < history.Length; index++)
                {
                    var turn = sessionStateProtector.UnprotectTurn(
                        tenantId, conversationId, executionId, index, history[index]);
                    var classification = turn.Classification == DataClassification.Unknown
                        ? DataClassification.Restricted : turn.Classification;
                    if (!Enum.IsDefined(classification) || classification > scope.MaximumDataClassification)
                    {
                        throw new InvalidOperationException("Conversation history exceeds the execution scope's clearance.");
                    }

                    result[index] = turn;
                }

                return result;
            });
    }

    public async Task AppendExchangeAsync(Guid tenantId, Guid executionId, int expectedVersion, ConversationExchange exchange)
    {
        var (keyTenantId, conversationId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        ValidateKey(tenantId, executionId, keyTenantId, conversationId);
        ArgumentNullException.ThrowIfNull(exchange);
        if (expectedVersion < 0 || exchange.OperationId == Guid.Empty || !Enum.IsDefined(exchange.Classification) ||
            string.IsNullOrWhiteSpace(exchange.ProviderId) || exchange.ProviderId.Length > 64 ||
            string.IsNullOrWhiteSpace(exchange.ModelId) || exchange.ModelId.Length > 191 ||
            string.IsNullOrWhiteSpace(exchange.UserText) || exchange.UserText.Length > 1_048_576 ||
            exchange.AssistantText is null or { Length: > 4_194_304 } ||
            exchange.RequestedAt == default || exchange.CompletedAt == default)
        {
            throw new ArgumentException("Invalid conversation exchange.", nameof(exchange));
        }

        await authorizer.ExecuteAsync(
            tenantId, executionId, RuntimeEntityKind.Conversation, conversationId, write: true,
            async token =>
            {
                var current = state.State;
                ValidateConversationState(current, tenantId, executionId, conversationId);
                var scope = await scopeAccessor.GetCurrentScopeAsync(token);
                if (scope is not { IsAuthenticated: true } ||
                    scope.TenantId != tenantId || scope.ExecutionId != executionId)
                {
                    throw new InvalidOperationException("A matching authenticated scope is required for conversation history.");
                }

                var classification = exchange.Classification == DataClassification.Unknown
                    ? DataClassification.Restricted : exchange.Classification;
                if (!Enum.IsDefined(classification) || classification > scope.MaximumDataClassification)
                {
                    throw new InvalidOperationException("The conversation exchange exceeds the execution scope's clearance.");
                }

                var history = current.History ?? [];
                var indexes = history.Select((item, index) => (item, index))
                    .Where(pair => pair.item.OperationId == exchange.OperationId)
                    .Select(pair => pair.index)
                    .ToArray();
                if (indexes.Length > 0)
                {
                    if (indexes.Length != 2 || indexes[1] != indexes[0] + 1 ||
                        sessionStateProtector.UnprotectExchange(
                            tenantId, conversationId, executionId, indexes[0],
                            [history[indexes[0]], history[indexes[1]]]) != exchange)
                    {
                        throw new InvalidOperationException("A conversation operation identifier cannot be reused.");
                    }

                    return false;
                }

                if (history.Length != expectedVersion)
                {
                    throw new InvalidOperationException("The conversation history has changed.");
                }

                var stored = sessionStateProtector.ProtectExchange(
                    tenantId, conversationId, executionId, expectedVersion, exchange);
                state.State = new ConversationState
                {
                    TenantId = tenantId,
                    ConversationId = conversationId,
                    ExecutionId = executionId,
                    TurnCount = current.TurnCount,
                    Version = current.Version,
                    AgentSessions = ProtectAgentSessionsForStorage(current.AgentSessions, tenantId, conversationId, executionId),
                    History = [.. history, .. stored]
                };
                try
                {
                    await state.WriteStateAsync();
                }
                catch
                {
                    state.State = current;
                    DeactivateOnIdle();
                    throw;
                }

                return true;
            });
    }

    public async Task<ConversationSnapshot> AppendTurnReferenceAsync(
        Guid tenantId,
        Guid executionId,
        ConversationTurnReference turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        var (keyTenantId, conversationId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        ValidateKey(tenantId, executionId, keyTenantId, conversationId);
        if (turn.EventId == Guid.Empty || !IsSha256(turn.ContentSha256) || turn.RecordedAt == default)
        {
            throw new ArgumentException("Conversation turns require an event identifier, SHA-256 hash and timestamp.", nameof(turn));
        }

        return await authorizer.ExecuteAsync(
            tenantId,
            executionId,
            RuntimeEntityKind.Conversation,
            conversationId,
            write: true,
            async cancellationToken =>
            {
                var current = state.State;
                if (current.ConversationId != Guid.Empty &&
                    (current.TenantId != tenantId || current.ConversationId != conversationId ||
                     current.ExecutionId != executionId))
                {
                    throw new InvalidOperationException("Persisted conversation state does not match its grain key.");
                }

                var protectedSessions = ProtectAgentSessionsForStorage(
                    current.AgentSessions,
                    tenantId,
                    conversationId,
                    executionId);
                var actorId = await authorizer.GetRequiredActorIdAsync(tenantId, executionId, cancellationToken);
                var safeTurn = turn with { RecordedAt = turn.RecordedAt.ToUniversalTime() };
                var existing = await FindTurnEventAsync(tenantId, executionId, conversationId, safeTurn.EventId, cancellationToken);
                if (existing is not null)
                {
                    if (!existing.Attributes.TryGetValue("contentSha256", out var hash) ||
                        !StringComparer.OrdinalIgnoreCase.Equals(hash, safeTurn.ContentSha256))
                    {
                        throw new InvalidOperationException("A conversation turn identifier cannot be reused.");
                    }
                }
                else
                {
                    var eventId = StableRuntimeId.ConversationTurn(conversationId, safeTurn.EventId);
                    await auditStore.AppendAsync(
                        AuditEvent.CreateObserved(
                            eventId,
                            tenantId,
                            executionId,
                            AuditEventKind.Decision,
                            "ConversationTurnReferenceAdded",
                            actorId,
                            safeTurn.RecordedAt,
                            new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["conversationId"] = conversationId.ToString("D"),
                                ["turnEventId"] = safeTurn.EventId.ToString("D"),
                                ["contentSha256"] = safeTurn.ContentSha256
                            }),
                        cancellationToken);
                }

                current.TenantId = tenantId;
                current.ConversationId = conversationId;
                current.ExecutionId = executionId;
                current.AgentSessions = protectedSessions;
                current.TurnCount = await CountTurnEventsAsync(tenantId, executionId, conversationId, cancellationToken);
                current.Version = current.TurnCount;
                await state.WriteStateAsync();
                var turns = await ReadTurnsAsync(tenantId, executionId, conversationId, cancellationToken);
                return Snapshot(current, turns);
            });
    }

    public async Task<ConversationSnapshot> GetConversationAsync(Guid tenantId, Guid executionId)
    {
        var (keyTenantId, conversationId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        ValidateKey(tenantId, executionId, keyTenantId, conversationId);
        return await authorizer.ExecuteAsync(
            tenantId,
            executionId,
            RuntimeEntityKind.Conversation,
            conversationId,
            write: false,
            async cancellationToken =>
            {
                var current = state.State;
                if (current.ConversationId != Guid.Empty && current.ExecutionId != executionId)
                {
                    throw new InvalidOperationException("The conversation belongs to a different execution.");
                }

                var turns = await ReadTurnsAsync(tenantId, executionId, conversationId, cancellationToken);
                return Snapshot(current, turns);
            });
    }

    public async Task<RuntimeAgentSessionSnapshot?> GetAgentSessionAsync(
        Guid tenantId,
        Guid executionId,
        string agentId)
    {
        var (keyTenantId, conversationId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        ValidateKey(tenantId, executionId, keyTenantId, conversationId);
        ValidateAgentId(agentId);

        return await authorizer.ExecuteAsync(
            tenantId,
            executionId,
            RuntimeEntityKind.Conversation,
            conversationId,
            write: false,
            _ =>
            {
                var current = state.State;
                ValidateConversationState(current, tenantId, executionId, conversationId);
                var sessions = current.AgentSessions;
                if (sessions is null || !sessions.TryGetValue(agentId, out var session))
                {
                    return ValueTask.FromResult<RuntimeAgentSessionSnapshot?>(null);
                }

                if (session.TenantId != tenantId ||
                    session.ConversationId != conversationId ||
                    session.ExecutionId != executionId ||
                    !StringComparer.Ordinal.Equals(session.AgentId, agentId) ||
                    session.Version <= 0 ||
                    session.OccurredAt == default)
                {
                    throw new InvalidOperationException("Persisted agent session state does not match its tenant-scoped key.");
                }

                var serialisedState = sessionStateProtector.Unprotect(session);
                ValidateAgentSession(serialisedState, session.Version - 1, session.OccurredAt);
                return ValueTask.FromResult<RuntimeAgentSessionSnapshot?>(
                    session with { SerialisedState = serialisedState });
            });
    }

    public async Task<RuntimeAgentSessionSnapshot> SaveAgentSessionAsync(
        Guid tenantId,
        Guid executionId,
        string agentId,
        long expectedVersion,
        string serialisedState,
        DateTimeOffset occurredAt)
    {
        var (keyTenantId, conversationId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        ValidateKey(tenantId, executionId, keyTenantId, conversationId);
        ValidateAgentId(agentId);
        ValidateAgentSession(serialisedState, expectedVersion, occurredAt);

        return await authorizer.ExecuteAsync(
            tenantId,
            executionId,
            RuntimeEntityKind.Conversation,
            conversationId,
            write: true,
            async cancellationToken =>
            {
                var current = state.State;
                ValidateConversationState(current, tenantId, executionId, conversationId);
                var sessions = current.AgentSessions ??
                    new Dictionary<string, RuntimeAgentSessionSnapshot>(StringComparer.Ordinal);
                var currentVersion = sessions.TryGetValue(agentId, out var existing)
                    ? existing.Version
                    : 0;
                var nextVersion = checked(expectedVersion + 1);
                if (existing is not null && existing.Version == nextVersion)
                {
                    ValidateStoredAgentSession(existing, tenantId, conversationId, executionId, agentId);
                    var existingSerialisedState = sessionStateProtector.Unprotect(existing);
                    if (!StringComparer.Ordinal.Equals(existingSerialisedState, serialisedState))
                    {
                        throw new InvalidOperationException("An agent session version cannot be reused with different state.");
                    }

                    var retryOperationId = StableRuntimeId.AgentSessionOperation(conversationId, agentId, nextVersion);
                    var retrySessionHash = Convert.ToHexString(
                        System.Security.Cryptography.SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes(serialisedState)));
                    var retryActorId = await authorizer.GetRequiredActorIdAsync(
                        tenantId,
                        executionId,
                        cancellationToken);
                    await AppendAgentSessionAuditAsync(
                        tenantId,
                        executionId,
                        retryActorId,
                        conversationId,
                        agentId,
                        nextVersion,
                        retryOperationId,
                        retrySessionHash,
                        AuditEventPhase.Started,
                        existing.OccurredAt,
                        cancellationToken);
                    await AppendAgentSessionAuditAsync(
                        tenantId,
                        executionId,
                        retryActorId,
                        conversationId,
                        agentId,
                        nextVersion,
                        retryOperationId,
                        retrySessionHash,
                        AuditEventPhase.Completed,
                        existing.OccurredAt,
                        CancellationToken.None);
                    return existing with { SerialisedState = existingSerialisedState };
                }

                if (currentVersion != expectedVersion)
                {
                    throw new InvalidOperationException("The agent session version has changed.");
                }

                var safeTime = occurredAt.ToUniversalTime();
                var snapshot = new RuntimeAgentSessionSnapshot(
                    tenantId,
                    conversationId,
                    executionId,
                    agentId,
                    nextVersion,
                    serialisedState,
                    safeTime);
                var storedSnapshot = snapshot with
                {
                    SerialisedState = sessionStateProtector.Protect(
                        tenantId,
                        conversationId,
                        executionId,
                        agentId,
                        nextVersion,
                        serialisedState)
                };
                var preservedSessions = sessions
                    .Where(pair => !StringComparer.Ordinal.Equals(pair.Key, agentId))
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                var protectedSessions = ProtectAgentSessionsForStorage(
                    preservedSessions,
                    tenantId,
                    conversationId,
                    executionId);
                protectedSessions[agentId] = storedSnapshot;
                var updated = new ConversationState
                {
                    TenantId = tenantId,
                    ConversationId = conversationId,
                    ExecutionId = executionId,
                    Version = current.Version,
                    TurnCount = current.TurnCount,
                    History = current.History ?? [],
                    AgentSessions = protectedSessions
                };
                var operationId = StableRuntimeId.AgentSessionOperation(conversationId, agentId, nextVersion);
                var sessionHash = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(serialisedState)));
                var actorId = await authorizer.GetRequiredActorIdAsync(tenantId, executionId, cancellationToken);

                await AppendAgentSessionAuditAsync(
                    tenantId,
                    executionId,
                    actorId,
                    conversationId,
                    agentId,
                    nextVersion,
                    operationId,
                    sessionHash,
                    AuditEventPhase.Started,
                    safeTime,
                    cancellationToken);

                state.State = updated;
                try
                {
                    await state.WriteStateAsync();
                }
                catch (Exception persistenceException)
                {
                    state.State = current;
                    try
                    {
                        await AppendAgentSessionAuditAsync(
                            tenantId,
                            executionId,
                            actorId,
                            conversationId,
                            agentId,
                            nextVersion,
                            operationId,
                            sessionHash,
                            AuditEventPhase.Failed,
                            DateTimeOffset.UtcNow,
                            CancellationToken.None);
                    }
                    catch (Exception auditException)
                    {
                        throw new AggregateException(
                            "Agent session persistence failed and its terminal audit event could not be persisted.",
                            persistenceException,
                            auditException);
                    }

                    throw;
                }

                await AppendAgentSessionAuditAsync(
                    tenantId,
                    executionId,
                    actorId,
                    conversationId,
                    agentId,
                    nextVersion,
                    operationId,
                    sessionHash,
                    AuditEventPhase.Completed,
                    safeTime,
                    CancellationToken.None);
                return snapshot;
            });
    }

    private async Task AppendAgentSessionAuditAsync(
        Guid tenantId,
        Guid executionId,
        string actorId,
        Guid conversationId,
        string agentId,
        long version,
        Guid operationId,
        string sessionHash,
        AuditEventPhase phase,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        var eventId = StableRuntimeId.AgentSessionEvent(conversationId, agentId, version, phase);
        await auditStore.AppendAsync(
            AuditEvent.CreateUnpersisted(
                eventId,
                tenantId,
                executionId,
                AuditEventKind.Agent,
                "AgentSessionPersistence",
                actorId,
                operationId,
                phase,
                occurredAt,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["conversationId"] = conversationId.ToString("D"),
                    ["agentId"] = agentId,
                    ["sessionVersion"] = version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["serialisedStateSha256"] = sessionHash
                }),
            cancellationToken);
    }

    private static void ValidateConversationState(
        ConversationState current,
        Guid tenantId,
        Guid executionId,
        Guid conversationId)
    {
        if (current.ConversationId != Guid.Empty &&
            (current.TenantId != tenantId ||
             current.ConversationId != conversationId ||
             current.ExecutionId != executionId))
        {
            throw new InvalidOperationException("Persisted conversation state does not match its tenant-scoped key.");
        }
    }

    private static void ValidateAgentId(string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId) || agentId.Length > 256)
        {
            throw new ArgumentException("Agent identifiers must contain between 1 and 256 characters.", nameof(agentId));
        }
    }

    private static void ValidateAgentSession(string serialisedState, long expectedVersion, DateTimeOffset occurredAt)
    {
        if (string.IsNullOrWhiteSpace(serialisedState) || serialisedState.Length > 4_194_304 ||
            expectedVersion < 0 || occurredAt == default)
        {
            throw new ArgumentException("Agent session state, version or timestamp is invalid.", nameof(serialisedState));
        }

        using var document = System.Text.Json.JsonDocument.Parse(serialisedState);
        if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            throw new ArgumentException("Serialised agent session state must be a JSON object.", nameof(serialisedState));
        }
    }

    private Dictionary<string, RuntimeAgentSessionSnapshot> ProtectAgentSessionsForStorage(
        Dictionary<string, RuntimeAgentSessionSnapshot>? sessions,
        Guid tenantId,
        Guid conversationId,
        Guid executionId)
    {
        var protectedSessions = new Dictionary<string, RuntimeAgentSessionSnapshot>(StringComparer.Ordinal);
        if (sessions is null)
        {
            return protectedSessions;
        }

        foreach (var (agentId, session) in sessions)
        {
            if (session is null)
            {
                throw new InvalidOperationException("Persisted agent session state is missing.");
            }

            ValidateStoredAgentSession(session, tenantId, conversationId, executionId, agentId);
            protectedSessions.Add(
                agentId,
                session with { SerialisedState = sessionStateProtector.ProtectIfLegacy(session) });
        }

        return protectedSessions;
    }

    private static void ValidateStoredAgentSession(
        RuntimeAgentSessionSnapshot session,
        Guid tenantId,
        Guid conversationId,
        Guid executionId,
        string agentId)
    {
        if (session.TenantId != tenantId ||
            session.ConversationId != conversationId ||
            session.ExecutionId != executionId ||
            !StringComparer.Ordinal.Equals(session.AgentId, agentId) ||
            session.Version <= 0 ||
            session.OccurredAt == default)
        {
            throw new InvalidOperationException("Persisted agent session state does not match its tenant-scoped key.");
        }
    }

    private async Task<AuditEvent?> FindTurnEventAsync(
        Guid tenantId,
        Guid executionId,
        Guid conversationId,
        Guid turnEventId,
        CancellationToken cancellationToken)
    {
        var events = await auditStore.GetExecutionEventsAsync(tenantId, executionId, cancellationToken);
        return events.FirstOrDefault(auditEvent =>
            StringComparer.Ordinal.Equals(auditEvent.Name, "ConversationTurnReferenceAdded") &&
            auditEvent.Attributes.TryGetValue("conversationId", out var storedConversationId) &&
            StringComparer.OrdinalIgnoreCase.Equals(storedConversationId, conversationId.ToString("D")) &&
            auditEvent.Attributes.TryGetValue("turnEventId", out var storedTurnId) &&
            StringComparer.OrdinalIgnoreCase.Equals(storedTurnId, turnEventId.ToString("D")));
    }

    private async Task<long> CountTurnEventsAsync(
        Guid tenantId,
        Guid executionId,
        Guid conversationId,
        CancellationToken cancellationToken) =>
        (await ReadTurnsAsync(tenantId, executionId, conversationId, cancellationToken)).Count;

    private async Task<IReadOnlyList<ConversationTurnReference>> ReadTurnsAsync(
        Guid tenantId,
        Guid executionId,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        var events = await auditStore.GetExecutionEventsAsync(tenantId, executionId, cancellationToken);
        return events
            .Where(auditEvent =>
                StringComparer.Ordinal.Equals(auditEvent.Name, "ConversationTurnReferenceAdded") &&
                auditEvent.Attributes.TryGetValue("conversationId", out var storedConversationId) &&
                StringComparer.OrdinalIgnoreCase.Equals(storedConversationId, conversationId.ToString("D")) &&
                auditEvent.Attributes.TryGetValue("turnEventId", out _) &&
                auditEvent.Attributes.TryGetValue("contentSha256", out _))
            .Select(auditEvent => new ConversationTurnReference(
                Guid.Parse(auditEvent.Attributes["turnEventId"]),
                auditEvent.Attributes["contentSha256"],
                auditEvent.OccurredAt))
            .ToArray();
    }

    private static ConversationSnapshot Snapshot(
        ConversationState value,
        IReadOnlyList<ConversationTurnReference> turns) =>
        new(value.TenantId, value.ConversationId, value.ExecutionId, value.Version, turns);

    private static void ValidateKey(Guid tenantId, Guid executionId, Guid keyTenantId, Guid conversationId)
    {
        if (tenantId == Guid.Empty || tenantId != keyTenantId ||
            executionId == Guid.Empty || conversationId == Guid.Empty)
        {
            throw new InvalidOperationException("The conversation request does not match its tenant-scoped key.");
        }
    }

    private static bool IsSha256(string value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);
}

[GenerateSerializer]
public sealed class PlannerState
{
    [Id(0)] public Guid TenantId { get; set; }
    [Id(1)] public Guid ExecutionId { get; set; }
    [Id(2)] public long Version { get; set; }
    [Id(3)] public List<RuntimePlanStep> Steps { get; set; } = [];
    [Id(4)] public DateTimeOffset OccurredAt { get; set; }
}

public sealed class PlannerGrain(
    [PersistentState("planner", "AegisRuntime")] IPersistentState<PlannerState> state,
    IRuntimeOperationAuthorizer authorizer,
    IExecutionGraph graph,
    IAuditEventStore auditStore) : Grain, IPlannerGrain
{
    public async Task<RuntimePlan> SavePlanAsync(RuntimePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var (keyTenantId, keyExecutionId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        if (plan.TenantId == Guid.Empty || plan.TenantId != keyTenantId ||
            plan.ExecutionId == Guid.Empty || plan.ExecutionId != keyExecutionId ||
            plan.ExpectedVersion < 0 || plan.ExpectedVersion == long.MaxValue ||
            plan.OccurredAt == default)
        {
            throw new InvalidOperationException("The plan does not match its tenant and execution grain key.");
        }

        var steps = ValidatePlanSteps(plan.Steps);
        return await authorizer.ExecuteAsync(
            plan.TenantId,
            plan.ExecutionId,
            RuntimeEntityKind.Plan,
            plan.ExecutionId,
            write: true,
            async cancellationToken =>
            {
                var current = state.State;
                if (current.ExecutionId != Guid.Empty &&
                    (current.TenantId != plan.TenantId || current.ExecutionId != plan.ExecutionId))
                {
                    throw new InvalidOperationException("Persisted plan state does not match its grain key.");
                }

                if (current.Version == plan.ExpectedVersion + 1 && PlansEqual(current.Steps, steps))
                {
                    return new RuntimePlan(
                        current.TenantId,
                        current.ExecutionId,
                        current.Version,
                        current.Steps.ToArray(),
                        current.OccurredAt);
                }

                if (current.Version != plan.ExpectedVersion)
                {
                    throw new InvalidOperationException("The plan version has changed.");
                }

                await RecordDependenciesAsync(plan, steps, cancellationToken);
                var nextVersion = checked(current.Version + 1);
                var eventId = StableRuntimeId.Create(
                    plan.TenantId,
                    plan.ExecutionId,
                    RuntimeEntityKind.Plan,
                    nextVersion,
                    RuntimeEntityStatus.Created);
                var actorId = await authorizer.GetRequiredActorIdAsync(
                    plan.TenantId,
                    plan.ExecutionId,
                    cancellationToken);
                await auditStore.AppendAsync(
                    AuditEvent.CreateObserved(
                        eventId,
                        plan.TenantId,
                        plan.ExecutionId,
                        AuditEventKind.Decision,
                        "ExecutionPlanPersisted",
                        actorId,
                        plan.OccurredAt,
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["version"] = nextVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["stepCount"] = steps.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        }),
                    cancellationToken);

                state.State.TenantId = plan.TenantId;
                state.State.ExecutionId = plan.ExecutionId;
                state.State.Version = nextVersion;
                state.State.Steps = steps.ToList();
                state.State.OccurredAt = plan.OccurredAt.ToUniversalTime();
                await state.WriteStateAsync();
                return new RuntimePlan(
                    plan.TenantId,
                    plan.ExecutionId,
                    nextVersion,
                    steps,
                    state.State.OccurredAt);
            });
    }

    public async Task<RuntimePlan?> GetPlanAsync(Guid tenantId, Guid executionId)
    {
        var (keyTenantId, keyExecutionId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        if (tenantId != keyTenantId || executionId != keyExecutionId)
        {
            throw new InvalidOperationException("The plan read does not match its tenant and execution grain key.");
        }

        return await authorizer.ExecuteAsync(
            tenantId,
            executionId,
            RuntimeEntityKind.Plan,
            executionId,
            write: false,
            _ =>
            {
                var current = state.State;
                return ValueTask.FromResult(current.ExecutionId == Guid.Empty
                    ? null
                    : new RuntimePlan(
                        current.TenantId,
                        current.ExecutionId,
                        current.Version,
                        current.Steps.ToArray(),
                        current.OccurredAt));
            });
    }

    private async Task RecordDependenciesAsync(
        RuntimePlan plan,
        IReadOnlyList<RuntimePlanStep> steps,
        CancellationToken cancellationToken)
    {
        foreach (var taskId in steps.Select(step => step.TaskId).Distinct())
        {
            var task = await graph.GetNodeAsync(plan.TenantId, taskId, cancellationToken);
            if (task is null ||
                task.Type != ExecutionNodeType.Task ||
                !task.Attributes.TryGetValue("executionId", out var executionId) ||
                !StringComparer.OrdinalIgnoreCase.Equals(executionId, plan.ExecutionId.ToString("D")))
            {
                throw new InvalidOperationException("Every planned task must exist in the same tenant and execution graph.");
            }

        }

        foreach (var step in steps)
        {
            foreach (var dependencyId in step.DependsOn)
            {
                var relationshipId = StableRuntimeId.Relationship(step.TaskId, dependencyId);
                var existing = await graph.GetRelationshipsAsync(
                    plan.TenantId,
                    step.TaskId,
                    ExecutionGraphDirection.Outgoing,
                    ExecutionRelationshipType.DependsOn,
                    cancellationToken);
                if (existing.Any(relationship => relationship.Id == relationshipId))
                {
                    continue;
                }

                await graph.AddRelationshipAsync(
                    new ExecutionRelationship(
                        plan.TenantId,
                        relationshipId,
                        step.TaskId,
                        dependencyId,
                        ExecutionRelationshipType.DependsOn,
                        DateTimeOffset.UtcNow),
                    cancellationToken);
            }
        }
    }

    private static bool PlansEqual(
        IReadOnlyList<RuntimePlanStep> left,
        IReadOnlyList<RuntimePlanStep> right) =>
        left.Count == right.Count &&
        left.Zip(right).All(pair =>
            pair.First.TaskId == pair.Second.TaskId &&
            pair.First.DependsOn.SequenceEqual(pair.Second.DependsOn));

    private static IReadOnlyList<RuntimePlanStep> ValidatePlanSteps(IReadOnlyList<RuntimePlanStep> steps)
    {
        if (steps is null || steps.Count == 0)
        {
            throw new ArgumentException("A plan must contain at least one task.", nameof(steps));
        }

        var map = new Dictionary<Guid, RuntimePlanStep>();
        foreach (var step in steps)
        {
            if (step.TaskId == Guid.Empty || !map.TryAdd(step.TaskId, step) ||
                step.DependsOn is null || step.DependsOn.Any(id => id == Guid.Empty || id == step.TaskId))
            {
                throw new ArgumentException("Plan tasks and dependencies must have unique, non-empty identifiers.", nameof(steps));
            }
        }

        if (map.Values.SelectMany(step => step.DependsOn).Any(dependency => !map.ContainsKey(dependency)))
        {
            throw new ArgumentException("Plan dependencies must refer to tasks in the same plan.", nameof(steps));
        }

        var visiting = new HashSet<Guid>();
        var visited = new HashSet<Guid>();
        bool Visit(Guid taskId)
        {
            if (!visiting.Add(taskId))
            {
                return false;
            }

            if (visited.Add(taskId))
            {
                foreach (var dependency in map[taskId].DependsOn)
                {
                    if (!Visit(dependency))
                    {
                        return false;
                    }
                }
            }

            visiting.Remove(taskId);
            return true;
        }

        if (map.Keys.Any(taskId => !Visit(taskId)))
        {
            throw new ArgumentException("Plan dependencies must be acyclic.", nameof(steps));
        }

        return steps.Select(step => step with { DependsOn = step.DependsOn.Distinct().Order().ToArray() }).ToArray();
    }
}

[GenerateSerializer]
public sealed class DataAssetGrainState
{
    [Id(0)] public Guid TenantId { get; set; }
    [Id(1)] public Guid AssetId { get; set; }
    [Id(2)] public Guid ExecutionId { get; set; }
    [Id(3)] public long Version { get; set; }
    [Id(4)] public string Name { get; set; } = string.Empty;
    [Id(5)] public string Description { get; set; } = string.Empty;
    [Id(6)] public DataClassification Classification { get; set; }
    [Id(7)] public string SourceReference { get; set; } = string.Empty;
    [Id(8)] public DateTimeOffset ObservedAt { get; set; }
}

public sealed class DataCatalogueGrain(
    [PersistentState("asset", "AegisRuntime")] IPersistentState<DataAssetGrainState> state,
    IRuntimeOperationAuthorizer authorizer) : Grain, IDataCatalogueGrain
{
    public async Task UpsertAssetAsync(Guid executionId, DataAssetMetadata asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var (keyTenantId, keyAssetId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        if (asset.TenantId != keyTenantId || asset.AssetId != keyAssetId ||
            executionId == Guid.Empty || asset.ExpectedVersion < 0 ||
            !Enum.IsDefined(asset.Classification) || asset.ObservedAt == default ||
            string.IsNullOrWhiteSpace(asset.Name) || asset.Name.Length > 256 ||
            asset.Description is null || asset.Description.Length > 2048 ||
            string.IsNullOrWhiteSpace(asset.SourceReference) || asset.SourceReference.Length > 512)
        {
            throw new ArgumentException("The data asset metadata is incomplete or does not match the tenant-scoped key.", nameof(asset));
        }

        await authorizer.ExecuteAsync(
            asset.TenantId,
            executionId,
            RuntimeEntityKind.DataAsset,
            asset.AssetId,
            write: true,
            async cancellationToken =>
            {
                var current = state.State;
                if (current.AssetId != Guid.Empty &&
                    (current.TenantId != asset.TenantId || current.AssetId != asset.AssetId ||
                     current.ExecutionId != executionId))
                {
                    throw new InvalidOperationException("Persisted data asset metadata does not match its grain key.");
                }

                if (asset.ExpectedVersion < long.MaxValue &&
                    current.Version == asset.ExpectedVersion + 1 &&
                    StringComparer.Ordinal.Equals(current.Name, asset.Name) &&
                    StringComparer.Ordinal.Equals(current.Description, asset.Description) &&
                    current.Classification == asset.Classification &&
                    StringComparer.Ordinal.Equals(current.SourceReference, asset.SourceReference) &&
                    current.ObservedAt == asset.ObservedAt.ToUniversalTime())
                {
                    return true;
                }

                if (current.Version != asset.ExpectedVersion)
                {
                    throw new InvalidOperationException("The data asset metadata version has changed.");
                }

                state.State = new DataAssetGrainState
                {
                    TenantId = asset.TenantId,
                    AssetId = asset.AssetId,
                    ExecutionId = executionId,
                    Version = checked(current.Version + 1),
                    Name = asset.Name,
                    Description = asset.Description,
                    Classification = asset.Classification,
                    SourceReference = asset.SourceReference,
                    ObservedAt = asset.ObservedAt.ToUniversalTime()
                };
                await state.WriteStateAsync();
                return true;
            });
    }

    public async Task<DataAssetMetadata?> GetAssetAsync(Guid tenantId, Guid executionId, Guid assetId)
    {
        var (keyTenantId, keyAssetId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        if (tenantId != keyTenantId || assetId != keyAssetId)
        {
            throw new InvalidOperationException("The asset read does not match its tenant-scoped key.");
        }

        return await authorizer.ExecuteAsync(
            tenantId,
            executionId,
            RuntimeEntityKind.DataAsset,
            assetId,
            write: false,
            _ =>
            {
                var current = state.State;
                return ValueTask.FromResult(current.AssetId == Guid.Empty
                    ? null
                    : new DataAssetMetadata(
                        current.TenantId,
                        current.AssetId,
                        current.Name,
                        current.Description,
                        current.Classification,
                        current.SourceReference,
                        current.ObservedAt,
                        current.Version,
                        current.Version));
            });
    }
}

public sealed class PolicyGrain(
    IRuntimeOperationAuthorizer authorizer,
    ICurrentExecutionScopeAccessor scopeAccessor,
    IAuthorisationService authorisationService) : Grain, IPolicyGrain
{
    public async Task<RuntimeAuthorisationResult> AuthoriseAsync(
        Guid tenantId,
        Guid executionId,
        string action,
        int resourceKind,
        string resourceId)
    {
        var (keyTenantId, keyExecutionId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        if (tenantId != keyTenantId || executionId != keyExecutionId ||
            !Enum.IsDefined((GovernanceResourceKind)resourceKind))
        {
            throw new InvalidOperationException("The policy request does not match its tenant and execution grain key.");
        }

        return await authorizer.ExecuteAsync(
            tenantId,
            executionId,
            RuntimeEntityKind.Policy,
            executionId,
            write: false,
            async cancellationToken =>
            {
                var scope = await scopeAccessor.GetCurrentScopeAsync(cancellationToken)
                    ?? throw new InvalidOperationException("A trusted execution scope is required.");
                var decision = await authorisationService.AuthoriseAsync(
                    new AuthorisationRequest(
                        scope,
                        action,
                        new GovernanceResource(tenantId, (GovernanceResourceKind)resourceKind, resourceId)),
                    cancellationToken);
                return new RuntimeAuthorisationResult(
                    decision.Id,
                    decision.IsAllowed,
                    decision.ReasonCode,
                    decision.EvaluatedAt);
            });
    }
}

public sealed class ExecutionGraphGrain(
    IRuntimeOperationAuthorizer authorizer,
    IExecutionGraph graph) : Grain, IExecutionGraphGrain
{
    public async Task AppendNodeAsync(Guid tenantId, Guid executionId, RuntimeGraphNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var (keyTenantId, keyExecutionId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        ValidateRequest(tenantId, executionId, keyTenantId, keyExecutionId);
        if (node.NodeId == Guid.Empty || !Enum.IsDefined((ExecutionNodeType)node.NodeType) ||
            string.IsNullOrWhiteSpace(node.Name) || node.CreatedAt == default ||
            node.Attributes is null ||
            node.Attributes.TryGetValue("executionId", out var assignedExecutionId) &&
            !StringComparer.OrdinalIgnoreCase.Equals(assignedExecutionId, executionId.ToString("D")))
        {
            throw new ArgumentException("The graph node is invalid or belongs to a different execution.", nameof(node));
        }

        var attributes = new Dictionary<string, string>(node.Attributes, StringComparer.Ordinal)
        {
            ["executionId"] = executionId.ToString("D")
        };
        await authorizer.ExecuteAsync(
            tenantId,
            executionId,
            RuntimeEntityKind.ExecutionGraph,
            executionId,
            write: true,
            async cancellationToken =>
            {
                var existing = await graph.GetNodeAsync(tenantId, node.NodeId, cancellationToken);
                if (existing is not null)
                {
                    if (existing.Type != (ExecutionNodeType)node.NodeType ||
                        !StringComparer.Ordinal.Equals(existing.Name, node.Name) ||
                        existing.Attributes.Count != attributes.Count ||
                        existing.Attributes.Any(pair =>
                            !attributes.TryGetValue(pair.Key, out var value) ||
                            !StringComparer.Ordinal.Equals(pair.Value, value)))
                    {
                        throw new InvalidOperationException("The graph contains a conflicting node identifier.");
                    }

                    return true;
                }

                await graph.AddNodeAsync(new ExecutionNode(
                    tenantId,
                    node.NodeId,
                    (ExecutionNodeType)node.NodeType,
                    node.Name,
                    node.CreatedAt,
                    attributes), cancellationToken);
                return true;
            });
    }

    public async Task<RuntimeGraphNode?> GetNodeAsync(Guid tenantId, Guid executionId, Guid nodeId)
    {
        var (keyTenantId, keyExecutionId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        ValidateRequest(tenantId, executionId, keyTenantId, keyExecutionId);
        return await authorizer.ExecuteAsync(
            tenantId,
            executionId,
            RuntimeEntityKind.ExecutionGraph,
            executionId,
            write: false,
            async cancellationToken =>
            {
                var node = await graph.GetNodeAsync(tenantId, nodeId, cancellationToken);
                if (node is null)
                {
                    return null;
                }

                if (!node.Attributes.TryGetValue("executionId", out var nodeExecutionId) ||
                    !StringComparer.OrdinalIgnoreCase.Equals(nodeExecutionId, executionId.ToString("D")))
                {
                    return null;
                }

                return new RuntimeGraphNode(
                    node.Id,
                    (int)node.Type,
                    node.Name,
                    node.CreatedAt,
                    node.Attributes);
            });
    }

    public async Task AppendRelationshipAsync(
        Guid tenantId,
        Guid executionId,
        RuntimeGraphRelationship relationship)
    {
        ArgumentNullException.ThrowIfNull(relationship);
        var (keyTenantId, keyExecutionId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        ValidateRequest(tenantId, executionId, keyTenantId, keyExecutionId);
        if (!Enum.IsDefined((ExecutionRelationshipType)relationship.RelationshipType))
        {
            throw new ArgumentOutOfRangeException(nameof(relationship), "Unknown graph relationship type.");
        }
        if (relationship.RelationshipId == Guid.Empty ||
            relationship.SourceId == Guid.Empty ||
            relationship.TargetId == Guid.Empty ||
            relationship.CreatedAt == default ||
            relationship.Attributes is null)
        {
            throw new ArgumentException("The graph relationship is incomplete.", nameof(relationship));
        }

        await authorizer.ExecuteAsync(
            tenantId,
            executionId,
            RuntimeEntityKind.ExecutionGraph,
            executionId,
            write: true,
            async cancellationToken =>
            {
                var source = await graph.GetNodeAsync(tenantId, relationship.SourceId, cancellationToken);
                var target = await graph.GetNodeAsync(tenantId, relationship.TargetId, cancellationToken);
                if (!BelongsToExecution(source, executionId) || !BelongsToExecution(target, executionId))
                {
                    throw new InvalidOperationException("Both graph endpoints must belong to this execution.");
                }

                var existing = await graph.GetRelationshipsAsync(
                    tenantId,
                    relationship.SourceId,
                    ExecutionGraphDirection.Outgoing,
                    cancellationToken: cancellationToken);
                var existingRelationship = existing.FirstOrDefault(edge => edge.Id == relationship.RelationshipId);
                if (existingRelationship is not null)
                {
                    if (existingRelationship.TargetId != relationship.TargetId ||
                        existingRelationship.Type != (ExecutionRelationshipType)relationship.RelationshipType ||
                        existingRelationship.Attributes.Count != relationship.Attributes.Count ||
                        existingRelationship.Attributes.Any(pair =>
                            !relationship.Attributes.TryGetValue(pair.Key, out var value) ||
                            !StringComparer.Ordinal.Equals(pair.Value, value)))
                    {
                        throw new InvalidOperationException("The graph contains a conflicting relationship identifier.");
                    }

                    return true;
                }

                await graph.AddRelationshipAsync(
                    new ExecutionRelationship(
                        tenantId,
                        relationship.RelationshipId,
                        relationship.SourceId,
                        relationship.TargetId,
                        (ExecutionRelationshipType)relationship.RelationshipType,
                        relationship.CreatedAt,
                        relationship.Attributes),
                    cancellationToken);
                return true;
            });
    }

    private static bool BelongsToExecution(ExecutionNode? node, Guid executionId) =>
        node is not null &&
        node.Attributes.TryGetValue("executionId", out var value) &&
        StringComparer.OrdinalIgnoreCase.Equals(value, executionId.ToString("D"));

    private static void ValidateRequest(
        Guid tenantId,
        Guid executionId,
        Guid keyTenantId,
        Guid keyExecutionId)
    {
        if (tenantId == Guid.Empty || tenantId != keyTenantId ||
            executionId == Guid.Empty || executionId != keyExecutionId)
        {
            throw new InvalidOperationException("The graph request does not match its tenant and execution grain key.");
        }
    }
}

public sealed class AuditGrain(
    IRuntimeOperationAuthorizer authorizer,
    ICurrentExecutionScopeAccessor scopeAccessor,
    IAuditEventStore auditStore) : Grain, IAuditGrain
{
    public async Task<RuntimeAuditEvent> AppendAsync(RuntimeAuditEvent auditEvent)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        var (keyTenantId, keyExecutionId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        ValidateScope(auditEvent.TenantId, auditEvent.ExecutionId, keyTenantId, keyExecutionId);
        if (auditEvent.EventId == Guid.Empty || auditEvent.SequenceNumber != 0 ||
            !Enum.IsDefined((AuditEventKind)auditEvent.Kind) ||
            !Enum.IsDefined((AuditEventPhase)auditEvent.Phase) ||
            auditEvent.OperationId == Guid.Empty ||
            auditEvent.OccurredAt == default ||
            auditEvent.RecordedAt is not null ||
            auditEvent.PreviousHash is not null ||
            auditEvent.EventHash is not null)
        {
            throw new ArgumentException("Only a new, valid audit event can be appended.", nameof(auditEvent));
        }

        return await authorizer.ExecuteAsync(
            auditEvent.TenantId,
            auditEvent.ExecutionId,
            RuntimeEntityKind.Audit,
            auditEvent.ExecutionId,
            write: true,
            async cancellationToken =>
            {
                var scope = await scopeAccessor.GetCurrentScopeAsync(cancellationToken)
                    ?? throw new InvalidOperationException("A trusted execution scope is required.");
                if (!StringComparer.Ordinal.Equals(auditEvent.ActorId, scope.ActorId))
                {
                    throw new InvalidOperationException("An audit actor must match the trusted execution scope.");
                }

                var persisted = await auditStore.AppendAsync(
                    AuditEvent.CreateUnpersisted(
                        auditEvent.EventId,
                        auditEvent.TenantId,
                        auditEvent.ExecutionId,
                        (AuditEventKind)auditEvent.Kind,
                        auditEvent.Name,
                        scope.ActorId,
                        auditEvent.OperationId,
                        (AuditEventPhase)auditEvent.Phase,
                        auditEvent.OccurredAt,
                        auditEvent.Attributes),
                    cancellationToken);
                return ToRuntimeAuditEvent(persisted);
            });
    }

    public async Task<IReadOnlyList<RuntimeAuditEvent>> GetExecutionEventsAsync(
        Guid tenantId,
        Guid executionId)
    {
        var (keyTenantId, keyExecutionId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        ValidateScope(tenantId, executionId, keyTenantId, keyExecutionId);
        return await authorizer.ExecuteAsync(
            tenantId,
            executionId,
            RuntimeEntityKind.Audit,
            executionId,
            write: false,
            async cancellationToken =>
            {
                var events = await auditStore.GetExecutionEventsAsync(tenantId, executionId, cancellationToken);
                return (IReadOnlyList<RuntimeAuditEvent>)events.Select(ToRuntimeAuditEvent).ToArray();
            });
    }

    private static RuntimeAuditEvent ToRuntimeAuditEvent(AuditEvent auditEvent) =>
        new(
            auditEvent.EventId,
            auditEvent.TenantId,
            auditEvent.ExecutionId,
            (int)auditEvent.Kind,
            auditEvent.Name,
            auditEvent.ActorId,
            auditEvent.OperationId,
            (int)auditEvent.Phase,
            auditEvent.OccurredAt,
            auditEvent.Attributes,
            auditEvent.SequenceNumber,
            auditEvent.RecordedAt,
            auditEvent.PreviousHash,
            auditEvent.EventHash);

    private static void ValidateScope(Guid tenantId, Guid executionId, Guid keyTenantId, Guid keyExecutionId)
    {
        if (tenantId == Guid.Empty || tenantId != keyTenantId ||
            executionId == Guid.Empty || executionId != keyExecutionId)
        {
            throw new InvalidOperationException("The request does not match its tenant and execution grain key.");
        }
    }
}

public sealed class ValidatorGrain(
    IRuntimeOperationAuthorizer authorizer,
    IExecutionGraph graph,
    IAuditEventStore auditStore) : Grain, IValidatorGrain
{
    public async Task<RuntimeValidationResult> ValidatePlanAsync(
        Guid validationId,
        DateTimeOffset validatedAt,
        RuntimePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var (keyTenantId, keyExecutionId) = RuntimeGrainKey.Parse(this.GetPrimaryKeyString());
        if (plan.TenantId != keyTenantId || plan.ExecutionId != keyExecutionId)
        {
            throw new InvalidOperationException("The validation request does not match its tenant and execution grain key.");
        }

        if (validationId == Guid.Empty || validatedAt == default)
        {
            throw new ArgumentException("Validation requires an idempotency identifier and timestamp.");
        }

        return await authorizer.ExecuteAsync(
            plan.TenantId,
            plan.ExecutionId,
            RuntimeEntityKind.Validation,
            plan.ExecutionId,
            write: true,
            async cancellationToken =>
            {
                var issues = new List<string>();
                IReadOnlyList<RuntimePlanStep> steps;
                try
                {
                    steps = ValidatePlan(plan.Steps);
                }
                catch (ArgumentException)
                {
                    steps = Array.Empty<RuntimePlanStep>();
                    issues.Add("InvalidPlanStructure");
                }

                foreach (var taskId in steps.Select(step => step.TaskId).Distinct())
                {
                    var node = await graph.GetNodeAsync(plan.TenantId, taskId, cancellationToken);
                    if (node is null || node.Type != ExecutionNodeType.Task ||
                        !node.Attributes.TryGetValue("executionId", out var value) ||
                        !StringComparer.OrdinalIgnoreCase.Equals(value, plan.ExecutionId.ToString("D")))
                    {
                        issues.Add("TaskMissingOrOutsideExecution");
                        break;
                    }
                }

                var occurredAt = validatedAt.ToUniversalTime();
                var result = new RuntimeValidationResult(
                    issues.Count == 0,
                    issues.AsReadOnly(),
                    occurredAt);
                var actorId = await authorizer.GetRequiredActorIdAsync(plan.TenantId, plan.ExecutionId, cancellationToken);
                await auditStore.AppendAsync(
                    AuditEvent.CreateObserved(
                        validationId,
                        plan.TenantId,
                        plan.ExecutionId,
                        AuditEventKind.Validation,
                        "ExecutionPlanValidated",
                        actorId,
                        occurredAt,
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["isValid"] = result.IsValid.ToString(),
                            ["issueCodes"] = string.Join(",", result.IssueCodes)
                        }),
                    cancellationToken);

                var validationNodeId = validationId;
                var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["executionId"] = plan.ExecutionId.ToString("D"),
                    ["isValid"] = result.IsValid.ToString(),
                    ["issueCodes"] = string.Join(",", result.IssueCodes)
                };
                var existingNode = await graph.GetNodeAsync(
                    plan.TenantId,
                    validationNodeId,
                    cancellationToken);
                if (existingNode is null)
                {
                    await graph.AddNodeAsync(
                        new ExecutionNode(
                            plan.TenantId,
                            validationNodeId,
                            ExecutionNodeType.Validation,
                            "Execution plan validation",
                            occurredAt,
                            attributes),
                        cancellationToken);
                }
                else if (existingNode.Type != ExecutionNodeType.Validation ||
                         existingNode.Attributes.Count != attributes.Count ||
                         existingNode.Attributes.Any(pair =>
                             !attributes.TryGetValue(pair.Key, out var value) ||
                             !StringComparer.Ordinal.Equals(pair.Value, value)))
                {
                    throw new InvalidOperationException("The graph contains a conflicting validation record.");
                }

                if (result.IsValid)
                {
                    foreach (var taskId in steps.Select(step => step.TaskId).Distinct())
                    {
                        var relationshipId = StableRuntimeId.Relationship(taskId, validationNodeId);
                        var existingRelationships = await graph.GetRelationshipsAsync(
                            plan.TenantId,
                            taskId,
                            ExecutionGraphDirection.Outgoing,
                            ExecutionRelationshipType.ValidatedBy,
                            cancellationToken);
                        if (existingRelationships.Any(relationship => relationship.Id == relationshipId))
                        {
                            continue;
                        }

                        await graph.AddRelationshipAsync(new ExecutionRelationship(
                                plan.TenantId,
                                relationshipId,
                                taskId,
                                validationNodeId,
                                ExecutionRelationshipType.ValidatedBy,
                                occurredAt), cancellationToken);
                    }
                }

                return result;
            });
    }

    private static IReadOnlyList<RuntimePlanStep> ValidatePlan(IReadOnlyList<RuntimePlanStep> steps)
    {
        if (steps is null || steps.Count == 0)
        {
            throw new ArgumentException("The plan is empty.", nameof(steps));
        }

        var map = new Dictionary<Guid, RuntimePlanStep>();
        foreach (var step in steps)
        {
            if (step.TaskId == Guid.Empty || !map.TryAdd(step.TaskId, step) ||
                step.DependsOn is null ||
                step.DependsOn.Any(id => id == Guid.Empty || id == step.TaskId))
            {
                throw new ArgumentException("The plan contains invalid task identifiers.", nameof(steps));
            }
        }

        if (map.Values.SelectMany(step => step.DependsOn).Any(id => !map.ContainsKey(id)))
        {
            throw new ArgumentException("The plan contains a dependency outside the plan.", nameof(steps));
        }

        var visited = new HashSet<Guid>();
        var visiting = new HashSet<Guid>();
        bool Visit(Guid taskId)
        {
            if (!visiting.Add(taskId))
            {
                return false;
            }

            if (visited.Add(taskId) &&
                map[taskId].DependsOn.Any(dependency => !Visit(dependency)))
            {
                return false;
            }

            visiting.Remove(taskId);
            return true;
        }

        if (map.Keys.Any(taskId => !Visit(taskId)))
        {
            throw new ArgumentException("The plan contains a dependency cycle.", nameof(steps));
        }

        return steps;
    }
}
