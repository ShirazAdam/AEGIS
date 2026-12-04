# AEGIS
Agent Execution Graph Interconnected System Aegis is an Agent Operating System built on Microsoft Agent Framework and Microsoft Orleans, providing goal-driven execution, hierarchical orchestration, capability-governed agents, execution graphs, and full auditability across heterogeneous AI models, data and tools.

## Solution structure

The solution targets .NET 11 (`net11.0`) and keeps application hosts at the outer edge. `Aegis.Api` composes the application and infrastructure projects; `Aegis.Web` depends only on the core and shared abstractions. Production libraries do not reference either host, and the project-reference graph is checked for cycles by `Aegis.ArchitectureTests`.

- **Core:** `Aegis.Abstractions`, `Aegis.Core`, `Aegis.Models`
- **Application:** `Aegis.DataContext`, `Aegis.ExecutionGraph`, `Aegis.Governance`, `Aegis.Agents`, `Aegis.Orchestration`
- **Adapters and infrastructure:** `Aegis.DataDiscovery`, `Aegis.Providers`, `Aegis.Tools`, `Aegis.Mcp`, `Aegis.Orleans`, `Aegis.Audit`, `Aegis.Observability`, `Aegis.Persistence`, `Aegis.Security`
- **Hosts:** `Aegis.Api`, `Aegis.Web`
- **Tests:** `Aegis.UnitTests`, `Aegis.IntegrationTests`, `Aegis.ArchitectureTests`

Beyond the execution graph and Data Context Plane contracts, the project boundaries remain scaffolding. Orleans, Agent Framework and MCP packages or integrations should be introduced with the features that need them.

## Execution graph

`Aegis.ExecutionGraph` defines the graph as the conceptual system of record for execution entities and their provenance. `ExecutionNodeType` covers Goal, Task, Agent, Model, Provider, Fact, Source, Evidence, Decision, Validation, ToolInvocation, DataAsset, PolicyDecision and Artifact. `ExecutionRelationshipType` covers the directed relationships below; arrows show stored source-to-target direction (`Task → Goal` means the task depends on that goal). The graph validator rejects endpoint types outside these declared roles.

| Relationship | Direction and allowed endpoint roles |
| --- | --- |
| `DependsOn` | Goal/Task → Goal/Task |
| `AssignedTo` | Goal/Task → Agent |
| `GeneratedBy` | Generated Fact/Evidence/Decision/Validation/ToolInvocation/DataAsset/PolicyDecision/Artifact → Goal/Task/Agent/Model/Provider/ToolInvocation |
| `ValidatedBy` | Goal/Task/Fact/Evidence/Decision/ToolInvocation/DataAsset/Artifact → Validation |
| `DerivedFrom` | Derived Fact/Evidence/Decision/DataAsset/Artifact → Fact/Source/Evidence/DataAsset/Artifact |
| `Supports`, `Contradicts` | Evidence/Fact/Source/Validation/PolicyDecision → Goal/Task/Fact/Decision |
| `Invoked` | Agent/Task/ToolInvocation → ToolInvocation/Model/Provider |
| `RetrievedFrom` | Fact/Evidence/Artifact/DataAsset → Source/DataAsset |
| `GovernedBy` | Goal/Task/Agent/Decision/ToolInvocation/DataAsset/Artifact → PolicyDecision |

Every node and relationship carries a non-empty tenant GUID. Node and relationship identifiers are caller-supplied, non-empty GUIDs, unique within their respective tenant-scoped namespaces. `Create` helpers generate GUIDs and UTC timestamps. Records and string-valued attributes are immutable snapshots. Numeric node and relationship type values are persisted schema values; add future enum members without renumbering existing ones and update the database checks through a new migration. The graph is append-only: duplicate identifiers fail, and updates/deletes are not part of `IExecutionGraph`. Relationships must point to existing nodes in the same tenant, obey the endpoint-role rules, and cannot be self-links; `DependsOn` edges must also remain acyclic.

`SqlServerExecutionGraph` is the API host's durable `IExecutionGraph` implementation. Its migration creates tenant-composite node/relationship keys and endpoint foreign keys. All graph queries include a tenant predicate; endpoint checks require the relationship and both nodes to share a tenant. Relationship writes are serialised per tenant with transaction-owned SQL application locks and serializable transactions. A dependency-closure table makes cycle checks and closure updates part of the same transaction as the relationship, audit and outbox inserts. `InMemoryExecutionGraph` remains available for tests and local use; its data is process-local and volatile.

Each successful node or relationship append writes an immutable payload to `ExecutionGraphAuditEvents` and a matching `ExecutionGraphOutbox` row within the same SQL transaction. Triggers reject updates and deletes to graph rows and audit events. The outbox records pending graph changes atomically, but no publisher, consumer, retry worker, or delivery guarantee is implemented; rows accumulate until that work exists. Audit payloads do not yet include authenticated actor or correlation identifiers. Tenant filtering is enforced in this provider's contract and SQL, not by SQL Server row-level security; authentication and authorisation of the caller-supplied tenant ID remain host responsibilities. Direct SQL inserts can bypass relationship type, dependency-closure, audit and outbox validation, so graph writes must go through this provider and database access must be restricted accordingly.

`GraphTraversalEngine.FindPathAsync` uses breadth-first search over directed outgoing relationships to return a shortest simple path, bounded by `maxDepth` (32 by default). A path preserves source-to-target edge order; absent endpoints or no matching path return `null`. `TraceDecisionAsync` captures direct supporting and contradicting inputs, governed policies and validations, then follows outgoing `DerivedFrom`, `RetrievedFrom` and `GeneratedBy` provenance edges up to its configured depth. The trace is an immutable best-effort read assembled from separate graph queries, not a transactionally consistent snapshot.

## Data Context Plane

`Aegis.DataContext` defines storage- and provider-neutral contracts for `IDataConnector`, `IDataCatalogue`, `IDataDiscoveryService`, `IDataContextProvider`, `IDataAsset`, `IDataField` and `IDataLineage`. The source-kind vocabulary includes SQL Server, PostgreSQL, Oracle, MySQL, Microsoft Graph, SharePoint, GitHub, Azure, AWS, Google Cloud, Jira, Confluence and ServiceNow; these are extension points, not implemented connectors.

Discovery requests carry a tenant and subject scope. The host must bind an `IDataAccessAuthoriser` backed by trusted identity and policy data; it must return a decision matching that exact scope and operation. Discovery only calls connectors for explicitly allowed sources. Connector and source identifiers are non-secret aliases, never endpoints or credentials. Connector results are checked for tenant/source consistency before catalogue writes. Per-source `Complete`, `Partial`, `Failed`, `Unsupported` and `NotAuthorised` outcomes make incomplete discovery visible, with safe issue codes instead of connector exception text. Every asset, field and lineage edge carries metadata provenance (source, discovery method, observation time and confidence). Ownership, semantic descriptions, business meanings, classifications and field metadata are retained as metadata, not source row values.

`MetadataDataContextProvider` requires an authorisation decision for requested asset IDs. It includes only explicitly allowed assets and fields up to the granted classification ceiling; `Unknown` classifications are always excluded. Context results are structured metadata, omit raw data values, and report omissions or incomplete discovery. Lineage is included only when its referenced assets and fields are visible in the same context; withheld lineage marks the result incomplete without exposing hidden endpoints. Metadata descriptions are untrusted source text: consumers must keep them separate from system instructions and encode them for their output format. Classification is advisory metadata, not proof that source content has been correctly labelled.

`GovernanceDataAuthorisation` adapts governance decisions to `IDataAccessAuthoriser`; context generation makes a tenant/subject-bound asset decision before catalogue reads and a second asset/field decision before returning metadata, using the host-provided current execution scope rather than rebuilding a broader root grant from tenant/subject identifiers. A missing or mismatched current scope becomes an unauthenticated, audited denial. The catalogue contract is tenant-scoped, but it does not itself authenticate users, and metadata endpoints must not expose it directly. `InMemoryDataCatalogue` is process-local and volatile. No durable metadata store, connector, source credential flow, source-content retrieval, row-level filtering, or agent runtime wiring is implemented. `Aegis.Agents` can depend on the context contract; agent implementations should consume contextualised metadata where appropriate, with source data access separately authorised.

## Governance Plane

`Aegis.Governance` defines policy, permission, capability, role, tenant resource, execution scope, agent boundary and audit contracts. `GovernancePermission` is the action/resource permission model; the `Capability` enum names supported enforcement points, while `CapabilityDefinition` groups permissions into assignable role/scope grants. Root scopes are issued only after `ITrustedExecutionIdentityAccessor` matches the requested tenant and subject and an `IExecutionScopeGrantResolver` returns trusted grants. A missing identity or grant produces an unauthenticated, empty scope. `AgentIdentity` is accepted for child-scope creation only when its tenant, subject and agent ID match the parent scope and requested agent. `CreateAgentScope` can only narrow parent roles, capabilities, permissions, resource boundaries and data-classification ceiling; it preserves tenant and initiating subject and applies an explicit agent/delegation boundary. Agents cannot create a root scope or grant themselves capabilities.

Policy flow is **trusted identity → constrained execution scope → typed capability/resource request → `ScopeGuard` tenant and boundary checks → policy/permission evaluation → awaited audit write → operation only on audited Allow**. `StaticPolicyEngine` is the reference static provider: it requires a matching explicit Allow, applies Deny precedence, and returns Deny when permissions or policies do not match. Policy evaluation failures become audited denials; cancellations propagate. `CapabilityGuard` maps each enum capability to its permitted action and resource kind, then uses the policy service; `ScopeGuard` is called by that same service for every request. `IGovernedOperationExecutor.ExecuteCapabilityAsync` and its tool/data/agent/model/MCP methods do not invoke their delegate until authorisation and audit both succeed. `GovernanceDataAuthorisation` uses the capability guard for source discovery, context generation and field access in the existing Data Context path.

An application call site can wrap the real operation rather than relying on prompts:

```csharp
var result = await governedExecutor.ExecuteCapabilityAsync(
    scope,
    Capability.InvokeTool,
    new GovernanceResource(scope.TenantId, GovernanceResourceKind.Tool, "reports.read"),
    cancellationToken => invokeToolAsync(cancellationToken),
    cancellationToken: cancellationToken);
```

An ungranted capability throws `AuthorisationDeniedException` after writing the denial audit event; an audit failure throws `AuthorisationAuditException`. In both cases the delegate is not called. The current tool, agent, model and MCP projects contain no concrete execution implementations, so the executor and typed authorisation APIs are the enforced integration points available to hosts, not evidence that every future runtime is already wired.

`GovernanceDataAuthorisation` is the Data Context authorisation adapter and evaluates assets and fields individually through the same policy service, using the host-provided current execution scope rather than rebuilding a broader root grant from tenant/subject identifiers. A missing or mismatched current scope becomes an unauthenticated, audited denial. Data-source resource boundaries use an unambiguous length-prefixed key containing source kind, connector ID and source ID. `ExecutionGraphAuthorisationAuditSink` writes one `PolicyDecision` node for every Allow or Deny and links it from a supplied execution node with `GovernedBy` where that relationship is valid. Audit writes are awaited before an operation can proceed; sink failure throws `AuthorisationAuditException` and blocks the operation. Graph durability depends on the configured `IExecutionGraph` implementation: the SQL Server graph persists its own append/audit/outbox writes, while the in-memory graph is volatile. A graph node and its optional `GovernedBy` edge are separate writes, so a link failure can leave an orphaned but auditable decision node.

Only the static in-process policy engine and execution-graph audit sink are implemented. Database policy, OPA, OpenFGA and AWS Cedar adapters, production identity/grant resolution, the current execution-scope accessor, application DI/runtime wiring, and authorisation enforcement in absent tool/agent/model/MCP implementations are not implemented. Hosts must bind the trusted identity accessor, grant resolver, current-scope accessor, policy engine, graph-backed audit sink and governed executor; they must not treat caller-supplied tenant or subject strings as authenticated identity.

### SQL Server operations

Set `ConnectionStrings__ExecutionGraph` in the API environment or secret store; do not commit credentials. The API registers the SQL Server provider and does not migrate automatically. Apply the versioned, transactional migration explicitly before serving graph-backed operations:

```powershell
dotnet run --project Aegis.Api\Aegis.Api.csproj -- --migrate-execution-graph
```

The migration runner uses `dbo.AegisSchemaMigrations` to track applied scripts. The migration uses SQL Server's `ISJSON` function and requires SQL Server 2016 or later. The migration identity needs schema-creation permissions; the runtime identity needs access to the graph, audit and outbox tables and permission to acquire SQL application locks. The integration tests use `AEGIS_SQLSERVER_CONNECTION_STRING` and skip when it is unset.

Back up and restore the whole database using the organisation's SQL Server backup policy, including the graph, dependency-closure, audit, outbox and migration-history tables from the same consistent backup. Test restores and rerun the migration command afterwards. Selective table restores and automated dependency-closure repair are not supported. Audit/outbox retention, outbox dispatch, actor attribution, SQL row-level security and migration rollback tooling are also not implemented; audit and outbox storage grows without bound until an operational policy is added.
