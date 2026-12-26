# AEGIS
Agent Execution Graph Interconnected System (A.E.G.I.S.) is an Agent Operating System designed for Microsoft Agent Framework and Microsoft Orleans, with goal-driven execution, hierarchical orchestration, capability-governed agents, execution graphs and an auditable execution record across AI models, data and tools.

For a point-in-time project and continuation summary, see the [Aegis handover](docs/AEGIS-HANDOVER.md).

See the [sample applications](samples/README.md) for a local ASP.NET Core API, a Blazor chat and a WPF client, with an offline default and opt-in model provider profiles.

## Solution structure

The solution targets .NET 11 and keeps application hosts at the outer edge. Projects that use the Windows ML bindings target Windows 10 build 18362 or later. `Aegis.Api` composes the application and infrastructure projects; `Aegis.Web` depends only on the core and shared abstractions. Production libraries do not reference either host, and the project-reference graph is checked for cycles by `Aegis.ArchitectureTests`.

- **Core:** `Aegis.Abstractions`, `Aegis.Core`, `Aegis.Models`
- **Application:** `Aegis.DataContext`, `Aegis.ExecutionGraph`, `Aegis.Governance`, `Aegis.Agents`, `Aegis.Orchestration`
- **Adapters and infrastructure:** `Aegis.DataDiscovery`, `Aegis.Providers`, `Aegis.Tools`, `Aegis.Mcp`, `Aegis.Orleans`, `Aegis.Audit`, `Aegis.Observability`, `Aegis.Persistence`, `Aegis.Security`
- **Hosts:** `Aegis.Api`, `Aegis.Web`
- **Tests:** `Aegis.UnitTests`, `Aegis.IntegrationTests`, `Aegis.ArchitectureTests`

The solution includes an Orleans execution-runtime foundation with SQL-backed grain state, membership and reminders, plus a governed Microsoft Agent Framework adapter. Remote MCP servers can be registered explicitly behind the governed MCP registry; no MCP server or further data-source connector is configured by default.

## Goal execution work in progress

The goal-execution vertical slice has implementations for authenticated submission, an Orleans dispatch grain and worker, a governed Microsoft Agent Framework single-turn reasoning adapter, an OpenAI-compatible provider, a governed local metrics tool, encrypted response retention and governed response retrieval. It is **not operational or production-ready**: submission is opt-in and goal-worker activation is deliberately blocked until SQL Server recovery and end-to-end execution are verified. In-memory and controlled-transport tests do not establish production SQL, identity-provider or model-service guarantees.

Configure `Aegis:Authentication:Authority` and `Aegis:Authentication:Audience` to enable OIDC/JWT bearer validation. Tenant and subject come from validated claims; explicit tenant/subject grants are required, and no grants are supplied by default. This identity-provider integration has not been exercised against a live issuer. To expose `POST /api/goals` and `GET /api/goals/{executionId}/response`, set `Aegis:GoalSubmission:Enabled=true`, configure SQL and apply migrations. POST requires a non-empty GUID `Idempotency-Key`; the response is accepted into the durable queue, not proof that it has been dispatched. The host also requires `Aegis:GoalResponses:KeyId`, a base64-encoded 256-bit `Aegis:GoalResponses:Key` and a base64-encoded `Aegis:Internal:ScopeTicketSigningKey` of at least 256 bits. Protect both keys in a secret store; the ticket key must be shared across Orleans silos. Changing the response key without retaining old-key decryption support makes earlier responses unreadable.

When a validated token reaches either goal endpoint but its tenant or subject claim is missing, duplicated or invalid, the API appends an `ExecutionIdentityRejected` governance event before returning the same generic 401. The event records only the operation and a fixed reason code, with an `unverified` actor and no token, claim value or request identifier. Audit operators can read these events using the reserved audit tenant `acdf0d2b-6e9a-4bfc-a0aa-cab9fcbaa541` and stream `6aa4b6d6-14e9-4c15-850c-ad435a9ac876`; do not assign these identifiers to customer tenants or executions. Audit-store errors are surfaced rather than silently dropping the record. Requests rejected by bearer authentication do not enter this stream.

The queue records submission with graph and audit data transactionally. SQL leases fence both goal work and [provider execution](#durable-provider-recovery). Possible delivery permits only a governed result lookup, never blind resubmission. Response bodies are AES-GCM encrypted with tenant, execution and work identifiers as associated data; SQL retains the encrypted envelope and a content digest, and retrieval is exact-subject, tenant-scoped, audited and fail-closed. Audit replay reports recorded evidence but never decrypts responses or reissues external effects.

The model adapter requires an explicit model configuration and secret API key, supports HTTPS (or loopback HTTP for development), and does not provide real pricing or model benchmarks. Provider errors can have uncertain outcomes. The single-turn Agent Framework adapter accepts a Data Context request through the provider path when no agent delegation is configured. The host must supply a governed data context provider that uses the trusted current execution scope; tenant and subject must match. Context is passed as untrusted metadata, not instructions. Delegated provider calls still reject context because the narrower agent scope is not propagated to the context authoriser. The goal worker does not yet request context. Streaming, MCP invocation on the goal path (agents created through the factory can opt in to [approved MCP tools](#agent-framework-mcp-tools)), general-purpose tool selection, data-source retrieval and live provider verification are outside this slice.

Controlled SQL tests use local identities and fake or in-process provider transports. Most simulate lease expiry or restart a test host; API 1.0.13 adds [multi-silo termination tests](#multi-silo-termination-tests) that terminate a separate silo process on one machine. No test covers a network partition, SQL Server failover or a live provider. Keep `Aegis:GoalWorker:Enabled` unset/false: enabling it still stops host startup. No live identity provider or model endpoint has been verified.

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

Each successful node or relationship append writes an immutable payload to `ExecutionGraphAuditEvents` and a matching `ExecutionGraphOutbox` row within the same SQL transaction. Triggers reject updates and deletes to graph rows and graph-mutation audit events. A transport-neutral publisher and SQL lease store support tenant-scoped at-least-once delivery with fenced acknowledgements. A sink must durably deduplicate by `OutboxId`, since acceptance followed by a crash or expired lease can cause redelivery. Ordering is not guaranteed across concurrent claims or retries. The polling worker requires `Aegis:GraphOutbox:Enabled`, a host-registered `IGraphOutboxSink` and explicit `TenantIds` (1 to 128). No sink or broker is bundled. Graph-mutation payloads do not carry the actor and execution correlation of the separate execution audit stream. Tenant filtering is enforced in the provider and SQL, not by SQL Server row-level security. Direct SQL inserts can bypass validation, so graph writes must go through this provider.

API 1.0.9 / migration `014_GraphOutboxPolicies` adds `MaximumAttempts` (default 5, range 1 to 20) per delivery cycle. Failure or lease expiry uses `RetryDelaySeconds` (default 30), doubling per attempt up to a 64-fold multiplier and bounded by `RetryCapSeconds` (default 3,600). The final failed delivery or expired final lease is parked as a dead letter; expiry is processed during polling. Existing rows start a new policy cycle without losing their lifetime attempt count. Stop older workers before migration and keep policy settings consistent across workers.

`Aegis:GraphOutbox:OperatorEnabled` exposes `GET /api/operator/outbox/dead-letters` and `POST /api/operator/outbox/{outboxId}/requeue`, even with delivery disabled. Both require an allowlisted token tenant and independent `operations.admin` / `ExecutionEntity` grants (`outbox.inspect`, `outbox.requeue`). Inspection returns metadata, not payloads. Supply the returned `deadLetterToken` to requeue; stale tokens fail, the delivery cycle resets and `OutboxId` is unchanged. Check sink-side deduplication before requeueing: dead-lettering does not prove non-delivery. `Aegis:GraphOutbox:RetentionEnabled` additionally enables `POST /api/operator/outbox/retention` with the `outbox.retention` grant. It prunes only acknowledged rows aged 7 to 3,650 days, at most 100 per request, and requires SQL `DELETE` on the outbox. Requeue and pruning are audited; graph audit is not pruned. The serial suite against four fresh local databases passed 174 unit, 78 integration and 3 architecture tests, with two standalone restart helpers skipped.

`GraphTraversalEngine.FindPathAsync` uses breadth-first search over directed outgoing relationships to return a shortest simple path, bounded by `maxDepth` (32 by default). A path preserves source-to-target edge order; absent endpoints or no matching path return `null`. `TraceDecisionAsync` captures direct supporting and contradicting inputs, governed policies and validations, then follows outgoing `DerivedFrom`, `RetrievedFrom` and `GeneratedBy` provenance edges up to its configured depth. The trace is an immutable best-effort read assembled from separate graph queries, not a transactionally consistent snapshot.

## Data Context Plane

`Aegis.DataContext` defines storage- and provider-neutral contracts for `IDataConnector`, `IDataCatalogue`, `IDataDiscoveryService`, `IDataContextProvider`, `IDataAsset`, `IDataField` and `IDataLineage`. The source-kind vocabulary includes SQL Server, PostgreSQL, Oracle, MySQL, Microsoft Graph, SharePoint, GitHub, Azure, AWS, Google Cloud, Jira, Confluence and ServiceNow; these are extension points, not implemented connectors.

Discovery requests carry a tenant and subject scope. The host must bind an `IDataAccessAuthoriser` backed by trusted identity and policy data; it must return a decision matching that exact scope and operation. Discovery only calls connectors for explicitly allowed sources. Connector and source identifiers are non-secret aliases, never endpoints or credentials. Connector results are checked for tenant/source consistency before catalogue writes. Per-source `Complete`, `Partial`, `Failed`, `Unsupported` and `NotAuthorised` outcomes make incomplete discovery visible, with safe issue codes instead of connector exception text. Every asset, field and lineage edge carries metadata provenance (source, discovery method, observation time and confidence). Ownership, semantic descriptions, business meanings, classifications and field metadata are retained as metadata, not source row values.

`MetadataDataContextProvider` requires an authorisation decision for requested asset IDs. It includes only explicitly allowed assets and fields up to the granted classification ceiling; `Unknown` classifications are always excluded. Context results are structured metadata, omit raw data values, and report omissions or incomplete discovery. Lineage is included only when its referenced assets and fields are visible in the same context; withheld lineage marks the result incomplete without exposing hidden endpoints. Metadata descriptions are untrusted source text: consumers must keep them separate from system instructions and encode them for their output format. Classification is advisory metadata, not proof that source content has been correctly labelled.

`GovernanceDataAuthorisation` adapts governance decisions to `IDataAccessAuthoriser`; context generation makes a tenant/subject-bound asset decision before catalogue reads and a second asset/field decision before returning metadata, using the host-provided current execution scope rather than rebuilding a broader root grant from tenant/subject identifiers. A missing or mismatched current scope becomes an unauthenticated, audited denial. Each requested source, asset and field also receives a tenant- and execution-scoped `DataAccess` event before the authorisation result is returned. The catalogue contract is tenant-scoped, but it does not itself authenticate users, and metadata endpoints must not expose it directly. `InMemoryDataCatalogue` is process-local and volatile; the durable SQL catalogue is described below. Source-content retrieval, row-level filtering and goal-worker context wiring are not implemented. `Aegis.Agents` can depend on the context contract; agent implementations should consume contextualised metadata where appropriate, with source data access separately authorised.

### Durable catalogue and SQL Server metadata connector

API 1.0.11 / migration `015_DataCatalogue` adds an opt-in, tenant-scoped SQL Server catalogue (`SqlServerDataCatalogue`) for source aliases, assets, fields and lineage. It stores metadata only: no source rows, endpoints or credentials. Connector and source identifiers must be plain aliases (letters, digits, `.`, `_` or `-`, starting with a letter or digit, up to 128 characters), so connection strings and URLs are rejected. Names, types, descriptions and owners are length-bounded, and control characters are rejected (descriptions may contain line breaks and tabs). An asset may have up to 2,000 fields and 1,000 lineage edges. Each asset has an increasing version and an upper-case SHA-256 digest of a canonical projection of its metadata, including observation times. A write returns `Created`, `Updated`, `Unchanged` (identical content, so retries are idempotent), `VersionConflict` (an optional expected version did not match) or `IdentityConflict` (the asset ID already belongs to another source, or the source alias is already registered with another kind). Writes for one source are serialised, and an update replaces the asset's fields and lineage in the same transaction. Every write attempt, including conflicts, appends a `DataCatalogueWrite` `DataAccess` event to the execution's hash-chained audit stream in the same transaction. The event carries identifiers, outcome, version, digest and counts, not names or descriptions. Reads are tenant-filtered, limited to 100 assets per batch and use repeatable-read isolation; source listings use keyset pages of up to 100.

`GovernedDataCatalogue` is the `IDataCatalogue` used by discovery and context generation. Writes and source listings require the trusted current execution scope to match the request's tenant and subject, and an audited `data.discover` decision for that exact source. Write attribution (execution, actor and a new operation ID) comes from that scope, never from connector output. Discovery therefore authorises each source once in `DataDiscoveryService` and again for every catalogued asset; size discovery batches with that audit volume in mind. An asset ID already catalogued under another source fails discovery rather than being skipped. Catalogue reads remain behind `MetadataDataContextProvider`'s asset and field decisions, and no HTTP route exposes the catalogue. A rediscovery replaces the whole asset, including any manually supplied enrichment. Overlays, deletion, retention and stale-asset pruning are not implemented.

`SqlServerMetadataConnector` (connector ID `sqlserver` by default) reads only SQL Server catalogue views (`sys.objects`, `sys.schemas`, `sys.columns`, `sys.types`, `MS_Description` extended properties and `sys.sql_expression_dependencies`) for user tables and views. It never selects from user tables, so its login needs metadata visibility (for example `VIEW DEFINITION`) but no `SELECT` on data. Views receive `DerivedFrom` lineage to discovered tables or views they reference. Identifiers are deterministic, so rediscovery updates the same entries. Each registration is bound to one tenant and source alias, may list up to 32 schemas and caps assets at `MaximumAssets` (default 200, at most 1,000); exceeding the cap returns `Partial` with `AssetLimitReached`. Classification is never inferred. Assets and fields receive the registration's `DefaultClassification`, which defaults to `Unknown`; context generation always withholds `Unknown`, so an operator must choose a classification before this metadata can reach a model. Connections use `ApplicationIntent=ReadOnly`, a 30-second command timeout and the application name `Aegis.DataCatalogue.Metadata`. Unregistered tenants or sources return `Unsupported` with `SourceNotRegistered`. Unresolved or malformed connection references and unavailable sources return fixed issue codes without echoing connection-string or exception text.

Enable the catalogue only after applying migrations through `016_DataDiscoveryRuns`:

```json
"Aegis": {
  "DataCatalogue": { "Enabled": true },
  "DataConnectors": {
    "SqlServer": {
      "Sources": [
        {
          "TenantId": "<tenant GUID>",
          "SourceId": "sales",
          "ConnectionStringReference": "AegisSources:Sales",
          "Schemas": [ "dbo" ],
          "MaximumAssets": 200,
          "DefaultClassification": "Internal"
        }
      ]
    }
  }
}
```

`ConnectionStringReference` names the configuration key that holds the source connection string, for example one supplied by an environment variable or a secret-store configuration provider. Startup fails for inline `ConnectionString` values, unresolved references, numeric or unknown classifications, missing tenant IDs and sources configured while the catalogue is disabled. Enabling the catalogue also registers `IDataContextProvider`, so provider calls that request Data Context read the durable catalogue. No discovery route, schedule or worker is wired. No source, cloud or SaaS connector is configured by default, and the goal worker still does not request context.

### Governed discovery runs

API 1.0.16 adds the host-only `IGovernedDataDiscovery` service to the opt-in catalogue. Bind the authenticated execution scope, then grant **both** `data.discover` and `data.discovery.manage` on the exact `DataSource` resource (`DataCatalogueContent.SourceResourceId(source)`) in the execution grant and policy. `StartAsync` records or reads a run using a caller-generated, non-empty GUID. Reuse that GUID after an uncertain start, with the same tenant, execution, subject, actor and source. `ExecuteAsync` claims the run and performs one bounded enumeration; `CancelAsync` terminates pending or running work and fences any late connector response. No operation runs in the background. Every management action is authorised, and execution is reauthorised before applying results. Policy decisions have the existing graph provenance; run transitions and asset writes carry the run and trusted execution identifiers in the transactional audit stream.

An attempt leases the source for five minutes. Another invocation cannot apply overlapping results; after expiry, retry the same run to enumerate from scratch, or start a new run to supersede the expired attempt. A terminal failed, partial or cancelled run is retained; start a new run to try again. A run accepts up to 100 asset records and can mark at most 1,000 absent assets stale; exceeding either bound never applies a stale sweep. `Complete` requires an issue-free, consistent full snapshot of that exact source and its immutable coverage, with an explicit, non-secret `AuthorityId` supplied by a trusted connector. Keep aliases and authority identities bound to the same database, population and visibility; use a new source alias if any change. An authority mismatch fails closed. The built-in SQL Server metadata connector does not assert authority: login visibility, changing registrations and concurrent DDL make absence uncertain. Its run reports `Partial` and can record sightings but cannot mark assets stale. Legacy `IDataDiscoveryService` remains an explicit metadata-only path with no lifecycle transitions.

Only a committed authoritative run sets the stale watermark for unseen assets, in the same transaction as sightings, audit and completion. Stale assets retain their metadata; there is no automatic deletion of catalogue entries or source rows. `ListStaleAsync` returns governed keyset pages with last-seen and stale run IDs. Stale assets are excluded from normal reads and Data Context; a subsequent authoritative run that sees an asset restores it to active. Failed, partial, aborted or cancelled attempts do not mark assets stale. Audit failures prevent the affected transaction from committing. Apply migration 016 before enabling the catalogue and grant the runtime `SELECT`, `INSERT` and `UPDATE` on `dbo.DataDiscoveryRuns`, and add `UPDATE` on `dbo.DataCatalogueSources`. No connector credentials or source row data are stored by the run lifecycle.

The serial suite against four fresh local databases passed 184 unit, 90 integration and 3 architecture tests, with two standalone restart helpers skipped. The SQL cases cover versioned and idempotent writes, conflicts, tenant isolation, paging, audit replay, and governed discovery of a temporary probe schema; the stored catalogue and audit attributes contained no probe row value or server name.

## Governance Plane

`Aegis.Governance` defines policy, permission, capability, role, tenant resource, execution scope, agent boundary and audit contracts. `GovernancePermission` is the action/resource permission model; the `Capability` enum names supported enforcement points, while `CapabilityDefinition` groups permissions into assignable role/scope grants. Root scopes are issued only after `ITrustedExecutionIdentityAccessor` matches the requested tenant and subject and an `IExecutionScopeGrantResolver` returns trusted grants. A missing identity or grant produces an unauthenticated, empty scope. Each root scope has an execution identifier that delegated scopes inherit, allowing events from a delegated agent to remain in the initiating execution's replay stream. `AgentIdentity` is accepted for child-scope creation only when its tenant, subject and agent ID match the parent scope and requested agent. `CreateAgentScope` can only narrow parent roles, capabilities, permissions, resource boundaries and data-classification ceiling; it preserves tenant and initiating subject and applies an explicit agent/delegation boundary. Agents cannot create a root scope or grant themselves capabilities.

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

An ungranted capability throws `AuthorisationDeniedException` after writing the denial audit event; an audit failure throws `AuthorisationAuditException`. In both cases the delegate is not called. For an allowed operation, `GovernedOperationExecutor` appends a `Started` event before invoking the delegate and appends a `Completed` or `Failed` event afterwards. If the start event cannot be persisted, the delegate is not called. If terminal persistence fails after the delegate returns or throws, that failure is surfaced; the external effect may already have occurred. These APIs enforce only the boundaries explicitly wired through them, not every future runtime.

`GovernanceDataAuthorisation` is the Data Context authorisation adapter and evaluates assets and fields individually through the same policy service, using the host-provided current execution scope rather than rebuilding a broader root grant from tenant/subject identifiers. A missing or mismatched current scope becomes an unauthenticated, audited denial. Data-source resource boundaries use an unambiguous length-prefixed key containing source kind, connector ID and source ID. `ExecutionGraphAuthorisationAuditSink` first appends a general `Governance` event to `IAuditEventStore`, then writes one `PolicyDecision` node for every Allow or Deny and links it from a supplied execution node with `GovernedBy` where that relationship is valid. Audit writes are awaited before an operation can proceed; sink failure blocks the operation. Graph durability depends on the configured `IExecutionGraph` implementation: the SQL Server graph persists its own append/audit/outbox writes, while the in-memory graph is volatile. A graph node and its optional `GovernedBy` edge are separate writes, so a link failure can leave an orphaned graph decision even though the general decision event is persisted.

Only the static in-process policy engine and SQL-backed execution-graph audit sink are implemented. The API has a configuration-based identity and grant foundation, but the goal execution path remains disabled and is not production-verified. Database policy, OPA, OpenFGA and AWS Cedar adapters remain unimplemented, and no MCP server (local or remote) is configured by default. Hosts must bind trusted identity and scope providers and route every available side-effecting call through the governed executor; they must not treat caller-supplied tenant or subject strings as authenticated identity.

## Observability and replay

`Aegis.Audit` defines immutable typed records for goals, tasks, agent invocations, governance decisions, tool invocations, model executions, validations, decisions, data access and MCP interactions. `IAuditEventStore` provides tenant- and execution-scoped append and read operations. The in-memory implementation is for tests and is volatile. The SQL Server implementation stores a per-execution sequence and SHA-256 hash chain in `ExecutionAuditEvents`, rejects duplicate event IDs with different content and uses a transaction-owned application lock to serialise appends. Since API 1.0.13 the append reads that table under read-committed locking rather than serializable key-range locks, so appends for different executions of one tenant no longer deadlock on a shared index gap; event-ID uniqueness remains enforced by the unique constraint. Tenant IDs are part of the read and uniqueness keys. Database triggers reject row updates and deletes; this is tamper-evident under the configured database permissions, not protection against a database owner disabling triggers or rewriting the database.

`ExecutionReplayService` returns the recorded events and operation lifecycle without invoking tools, models, MCP servers or other external effects. It reports empty streams, sequence gaps, hash or chain mismatches, duplicate IDs, operations missing a start or terminal event, and inconsistent operation kinds. A verified chain proves only the integrity of the stored stream under the hash/permissions trust model; it does not prove that every runtime action was instrumented or make nondeterministic external effects reproducible. Event ordering is the persisted sequence, not a reconstruction of wall-clock causality across separate systems.

Governance decisions are appended to the general audit stream before graph decision nodes are written. Governed operations record their start before invoking the side effect and their terminal result afterwards. Data Context access decisions are recorded before metadata is returned. Failure to write a required event prevents the operation or result from proceeding; a terminal write failure can occur after an external side effect, which cannot be rolled back. Event contracts alone do not establish complete coverage of every future runtime.

Typed audit events record identifiers, outcome codes, token counts and SHA-256 hashes for content evidence rather than prompt, response, tool payload or data-row bodies. Keep identifiers free of personal or secret material, restrict audit-table access and define retention through the deployment's operational policy.

API 1.0.10 exposes the `Aegis.Observability` `ActivitySource` and `Meter` through `System.Diagnostics`. Operation counts, durations and record counts cover goal queue submission and claims, provider ledger claims and transitions, outbox publishing and transitions, shared history reads and appends, and offline key maintenance. Telemetry uses fixed operation, outcome and state labels without tenant, work, actor, key or payload identifiers. Exports are off by default. `Aegis:Telemetry:ConsoleExporterEnabled` opts into OpenTelemetry console export for these instruments only; no external exporter endpoint is configured.

`Aegis:Telemetry:SnapshotsEnabled` opts into read-only SQL sampling for `aegis.goal.queue.rows`, `aegis.provider.ledger.rows` and `aegis.outbox.rows`, grouped by state. `SnapshotIntervalSeconds` defaults to 30 (15 to 300). The outbox includes only the configured tenant allowlist and is omitted when it is absent. Failed or stale samples are omitted rather than reported as zero. Sampling is not a transactionally consistent snapshot or alerting policy; size the interval for database load.

`GET /health/live` checks only that the API can respond. `GET /health/ready` requires SQL connectivity, an exact match to the API's migration catalogue and an active local Orleans membership entry. The runtime identity needs `SELECT` on `dbo.AegisSchemaMigrations`. Both endpoints return only a status; restrict access at the deployment boundary if needed. If SQL or Orleans cannot start, the host may not serve either endpoint. Readiness does not enable the goal worker, test a sink or contact a provider. No migration is added in this slice. The serial suite against four fresh local databases passed 174 unit, 79 integration and 3 architecture tests, with two standalone restart helpers skipped.

### SQL Server operations

Set `ConnectionStrings__ExecutionGraph` in the API environment or secret store; do not commit credentials. The API registers the SQL Server provider and does not migrate automatically. Apply the versioned, transactional migration explicitly before serving graph-backed operations:

```powershell
dotnet run --project Aegis.Api\Aegis.Api.csproj -- --migrate-execution-graph
```

The migration runner uses `dbo.AegisSchemaMigrations` to track and apply all pending versioned scripts through `016_DataDiscoveryRuns`. The migrations use SQL Server's `ISJSON` function and require SQL Server 2016 or later. The migration identity needs schema-creation permissions; the runtime identity needs access to graph, audit, goal-work and response tables, Orleans state/membership/reminder tables, `SELECT`, `INSERT` and `UPDATE` on `dbo.ProviderExecutions`, `SELECT` on `dbo.ProviderOperationSeals` and `dbo.AegisRetiredEncryptionKeys`, and permission to acquire SQL application locks. When the data catalogue is enabled, it also needs `SELECT`, `INSERT` and `UPDATE` on `dbo.DataCatalogueSources`, `dbo.DataDiscoveryRuns` and `dbo.DataCatalogueAssets`, plus `SELECT`, `INSERT`, `UPDATE` and `DELETE` on `dbo.DataCatalogueFields` and `dbo.DataCatalogueLineage` for metadata replacement. Upgrade all catalogue writers before invoking governed runs; old binaries do not honour the discovery lease. Stop older dispatchers before migration; do not mix workers that ignore recovery-only work, operator seals or dead letters with upgraded workers.

Use four **separate, fresh disposable databases** for `AEGIS_SQLSERVER_CONNECTION_STRING`, `AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING`, `AEGIS_OUTBOX_TEST_SQLSERVER_CONNECTION_STRING` and `AEGIS_GOAL_E2E_TEST_SQLSERVER_CONNECTION_STRING`. The last database must be named `AegisGoalE2E_<32 lowercase hex digits>`. Tests create schema objects and triggers and modify leases; the data catalogue tests also create and drop a uniquely named probe schema, table and view in the `AEGIS_SQLSERVER_CONNECTION_STRING` database. Groups skip when their variable is unset. See [validation](docs/AEGIS-HANDOVER.md#build-migrations-and-validation).

Back up and restore the whole database using the organisation's SQL Server backup policy, including the graph, dependency-closure, audit tables, outbox, Orleans state, membership, reminder and migration-history tables from the same consistent backup. Test restores and rerun the migration command afterwards; see the [backup and restore runbook](docs/BACKUP-RESTORE-RUNBOOK.md) and its opt-in local rehearsal (`tools/backup-restore-rehearsal.ps1`). Selective table restores and automated dependency-closure repair are not supported. Audit retention, a configured outbox sink, SQL row-level security and migration rollback tooling are not implemented. Graph and execution audit continue to grow; outbox retention is opt-in and acknowledged-only.

### Encryption key lifecycle

API 1.0.8 / migration `013_EncryptionKeyLifecycle` adds offline maintenance for `responses`, `sessions` and `history`. Each store has an independent active key and previous keys. Back up the entire database and key material, stop **all** hosts, silos and direct writers (including older binaries), and configure the new active key with every still-needed previous key. The command uses an exclusive database lock; upgraded API hosts hold a shared lock while running and reject a retired active key at startup. Do not rely on the lock instead of stopping all writers.

Use a dedicated authenticated SQL identity in the `AegisKeyMaintainer` database role, not the API runtime identity. Temporarily set `Aegis__KeyMaintenance__Enabled=true` and `Aegis__KeyMaintenance__Store` to the store name. Run:

```powershell
dotnet run --project Aegis.Api\Aegis.Api.csproj -- --key-maintenance migrate
dotnet run --project Aegis.Api\Aegis.Api.csproj -- --key-maintenance usage
dotnet run --project Aegis.Api\Aegis.Api.csproj -- --key-maintenance retire
```

`migrate` rewrites previous-key envelopes and legacy session JSON in transactions of 1 to 20 storage rows (`Aegis__KeyMaintenance__BatchSize`, default 8). Start with `Aegis__KeyMaintenance__After` unset or zero and use the returned `After` while `More` is true. Repeating an earlier cursor is safe; keep writers stopped across batches. `usage` and `retire` both require `Aegis__KeyMaintenance__KeyId` (a key identifier, not key bytes), an unset/zero `After` and scan all relevant records in the database, including every Orleans service ID. `usage` is read-only. `retire` reruns the scan and refuses an active key, remaining references, legacy state or unreadable records. Remove the retired key from runtime configuration only after success, and keep it securely available for backups that still require it.

Only envelope fields and the Orleans storage version change; goal response digests and logical conversation/session versions are preserved. Migration and retirement append hash-chained audit events under tenant `dd7eb155-9608-4a2d-b825-2d12e79516ea` and execution `5e402b12-a486-41cc-b4be-d3b1077a4366` with the SQL login, store and counts, never plaintext. The report covers the live database and the configured Aegis SQL storage format only, not copies, backups or other serialisers. The serial suite against four fresh local databases passed 174 unit, 76 integration and 3 architecture tests, with two standalone restart helpers skipped.

## Orleans execution runtime

`Aegis.Orleans` uses Microsoft Orleans 10.4.2 (compatible with the solution's `net11.0` target) and provides the requested grain types: `GoalGrain`, `TaskGrain`, `ConversationGrain`, `PlannerGrain`, `DomainGrain`, `SmeAgentGrain`, `ValidatorGrain`, `ExecutionGraphGrain`, `DataCatalogueGrain`, `PolicyGrain` and `AuditGrain`. Grain keys use the canonical tenant/entity form `<tenant-guid-N>/<entity-guid-N>`; every call verifies that request tenant and execution IDs match the key and stored state.

Goal and task lifecycle changes use optimistic version numbers, the `ManageExecution` governance capability, awaited audit writes and append-only graph records. Goals/tasks are graph nodes; each later state transition is a `Decision` node linked to its entity. Planner commits verify task nodes in the same tenant/execution and append `DependsOn` graph relationships; the plan snapshot is stored in Orleans state. Stable event/relationship identifiers allow the same request to be retried after partial cross-store failure. Orleans grain state, the execution graph and the audit stream do not share a transaction: a graph or audit append can persist before a later grain-state write fails. The grain state is a recoverable projection, not a replacement for the graph record, and these operations do not provide exactly-once delivery.

`TaskGrain` persists scheduled state before registering an Orleans reminder and repairs a missing reminder on activation. Reminder callbacks only move due tasks to `Ready` and record that transition; they do not execute agents, tools or models. Reminders are durable scheduling signals which can be redelivered, not exactly-once work items. The implementation uses a one-minute minimum delay and a long reminder period, then unregisters after the task is marked ready. No worker queue or retry policy for external execution exists yet; the Agent Framework adapter described below can be called by application code but is not automatically dispatched by reminders.

`ConversationGrain` appends content hashes and turn references to the audit stream. It stores versioned, encrypted Agent Framework session state so conversations can resume; historical plaintext snapshots require explicit migration or a subsequent successful state write. Protect the SQL database, backups and access accordingly. Session state and audit writes are separate operations, so a failed terminal audit write can occur after the state has persisted. `DataCatalogueGrain` stores versioned asset metadata only, not source rows or credentials. `DomainGrain` and `SmeAgentGrain` persist metadata records but do not themselves implement domain reasoning or agent execution. `ValidatorGrain` performs deterministic plan/dependency checks and records graph/audit evidence. `ExecutionGraphGrain` enforces tenant/execution checks while proxying the graph contract; `PolicyGrain` delegates to the configured authorisation service; `AuditGrain` delegates to the audit event store.

The API hosts an Orleans silo only when `ConnectionStrings:ExecutionGraph` is configured. It uses SQL Server ADO.NET clustering, grain storage named `AegisRuntime`, and SQL-backed reminders; `Orleans:ClusterId` and `Orleans:ServiceId` can be set for deployments. Apply the migration command above before starting the silo. The API's default `MissingExecutionScopeAccessor` and empty policy engine deny runtime operations; hosts must replace them with trusted identity/scope resolution and explicit policy grants. No authentication endpoint, production policy provider or execution worker is implemented.

### Deployment (API 1.0.25)

[`deploy/`](deploy/README.md) holds untested templates for Windows Server (service installer), Azure Windows VMs (Bicep), AKS Windows node pools (manifests with workload identity, pod-IP advertising and health probes), Azure App Service on Windows (Bicep with virtual network integration and two private ports) and Azure Container Instances on Windows (Bicep), plus Windows container Dockerfiles. Every artefact keeps `Aegis:GoalWorker:Enabled` false, holds placeholders only and leaves the outbox sink undecided. .NET 11 Windows images exist only for Windows Server 2025, so App Service and ACI use a self-contained publish on older Server Core images (unverified for .NET 11). Two opt-in host settings support these targets: `Aegis:KeyVault:Uri` (with optional `Aegis:KeyVault:ManagedIdentityClientId`) adds Key Vault as a configuration source, and `Orleans:Endpoints:*` sets advertised address and ports, including `UseAppServicePrivateNetwork`. With neither set, behaviour is unchanged. `Microsoft.Data.SqlClient.Extensions.Azure` enables password-less Entra authentication in SQL connection strings. The [failure-testing runbook](docs/FAILURE-TESTING-RUNBOOK.md) lists partition, SQL failover, silo kill and scale tests per target with the recovery-ledger outcomes each must preserve.

Migrations `003`–`006` install the Orleans query catalogue, grain-state storage, cluster membership and reminders tables. The provider schema is based on the MIT-licensed Orleans v10.4.2 SQL Server scripts. Orleans' optional database-wide `READ_COMMITTED_SNAPSHOT` and `ALLOW_SNAPSHOT_ISOLATION` changes are intentionally not applied by this transactional migration; evaluate and configure those database settings separately with the database operator.

## Microsoft Agent Framework integration

`Aegis.Agents` defines the framework-neutral `IAegisAgent`, `IReasoningAgent`, invocation request/result contracts and agent roles. `Aegis.Providers` uses [Microsoft Agent Framework 1.28.0](https://www.nuget.org/packages/Microsoft.Agents.AI/1.28.0) (the current stable NuGet release checked for this integration) to create `ConversationAgent`, `PlannerAgent`, `DomainAgent`, `SmeAgent` and `ValidatorAgent` wrappers. The adapter accepts `Microsoft.Extensions.AI.IChatClient` and local `AIFunction` tools, keeping the inference provider abstract. The API registers `AgentFrameworkAgentFactory` through `AddAegisAgentFramework`; hosts supply configured chat clients, agent instructions and optional tools. No model provider or tool implementation is registered by default.

Each invocation requires an authenticated current execution scope matching its tenant and execution IDs. The wrapper routes agent invocation through `IGovernedOperationExecutor.ExecuteAgentAsync`; the chat-client adapter governs each inference request with `SelectModel` and records `ModelEvent` start/completion/failure records containing hashes rather than prompt or response text. Agent Framework function-invocation middleware routes local function calls through `ExecuteToolAsync`; denied tools are not invoked. The factory accepts local `AIFunction` instances and, from API 1.0.15, opt-in [approved MCP tool mappings](#agent-framework-mcp-tools); provider-hosted, remote and hosted-MCP tools are not accepted, so they cannot bypass this middleware or the MCP registry. Missing scope, failed governance audit or failed model audit blocks the corresponding operation.

Conversation state is restored and saved through the tenant-scoped `ConversationGrain`, with optimistic per-agent session versions. Prompt and response references are audited as hashes. An invocation may request context by asset IDs; the adapter checks the request's tenant and subject against the current trusted scope, then obtains metadata through `IDataContextProvider`, which performs data authorisation before catalogue access. The resulting document contains metadata, not source rows. Its descriptive values remain untrusted content, and the adapter's fixed system guidance is only defence in depth—the runtime governance checks are the security boundary. Requesting context without a configured provider fails closed.

Limitations: the API still defaults to a missing trusted-scope accessor and an empty deny-by-default policy, and no real `IChatClient` provider or tool function is wired. The adapter does not enqueue reasoning runs through an Orleans worker; Orleans currently persists conversation sessions and provides task scheduling separately. Agent Framework session JSON contains sensitive conversation state; migrate legacy plaintext and protect the database and backups. Agent/model/tool effects, session persistence and audit storage do not share a transaction and do not provide exactly-once execution. Streaming chat responses are buffered by the adapter; the framework-neutral Aegis agent contract currently exposes non-streaming invocation only.

The integration follows the official [Agent Framework agent](https://learn.microsoft.com/agent-framework/concepts/agents/) and [middleware](https://learn.microsoft.com/agent-framework/concepts/agents/middleware/) APIs. Package compatibility was checked against the NuGet release metadata; version 1.28.0 supports .NET 8 and later target frameworks.

### Agent Framework MCP tools

From API 1.0.15 a host can expose registered MCP tools to a factory-created agent. Nothing is exposed by default: the host must pass explicit `AgentFrameworkMcpToolMapping` approvals, and the factory must have the governed `IMcpRegistry` (`AddAegisMcp()`; the API passes it automatically). Supplying mappings without a registry fails at agent creation.

```csharp
var mapping = new AgentFrameworkMcpToolMapping(
    functionName: "remote_search",
    serverId: "example-remote",
    toolId: "search",
    description: "Searches the operator-approved index.",
    inputSchemaJson: """{"type":"object","properties":{"query":{"type":"string","maxLength":256}},"required":["query"],"additionalProperties":false}""");
var agent = factory.CreateSmeAgent(chatClient, options, localTools, mcpTools: [mapping]);
```

Each mapping:

- names a registered server and tool, never an endpoint, credential or URL;
- has an operator-pinned function name (1-64 ASCII letters, digits, `_` or `-`), description and input schema in the [supported subset](#remote-mcp-servers). Pin the same schema as the server registration, because arguments must satisfy both; nothing is taken from the MCP server or the model;
- must not collide (case-insensitively) with a local tool or another mapping on that agent, and a tool may be mapped only once. At most 32 mappings are allowed per agent.

Every call is dispatched only through `IMcpRegistry.InvokeToolAsync`. The registry, not the function-invocation middleware, then authorises the agent, `UseMcpServer` and `InvokeTool` (`serverId/toolId`), and records audit and graph provenance. Local tools keep their existing middleware governance. Before the registry is called, the adapter:

1. re-reads the ambient agent scope and agent identity together with the host's `ICurrentExecutionScopeAccessor`. It refuses the call (`ScopeUnavailable` or `ScopeMismatch`) unless they are present, authenticated and have the same scope, tenant, execution and subject, and unless the agent identity belongs to the agent that owns the mapping. Delegated agent scopes stay narrowed, and there is no fallback to a root or wider scope.
2. serialises the model's arguments (at most 64 KiB) and validates them against the pinned schema. With `additionalProperties: false`, extra keys such as a model-supplied `tenantId` or `endpoint` are rejected (`ArgumentsRejected.<reason>`). Identity always comes from the trusted scope, never from arguments.
3. applies a limit of 32 MCP calls per agent invocation (`CallLimitReached`). After an `Uncertain` outcome, the same function with identical arguments is refused for the rest of that invocation (`PreviousOutcomeUncertain`). Each call uses a fresh operation ID, and nothing is retried automatically.

Unknown function names never reach the adapter: Agent Framework reports them to the model as not found. Unauthorised or unregistered tools, refused drift checks and other failures are returned to the model as a fixed-code envelope without exception text or remote content:

```json
{"trust":"untrusted","source":"mcp","function":"remote_search","serverId":"example-remote","toolId":"search","status":"denied","code":"AuthorisationDenied","retry":false}
```

`status` is `completed`, `denied`, `rejected` (refused before the registry), `failed` (definite) or `uncertain` (the tool may have run). A completed call wraps the registry result in the same envelope under `result`. If the serialised result exceeds 32 KiB, it is replaced by `"resultOmitted":"TooLarge"` and its size. Results are tool messages, never system instructions. Agents with mappings also receive a fixed instruction to treat MCP results as untrusted data. Caller cancellation propagates.

Limitations: the adapter covers MCP tools only, not resources, prompts, sampling or elicitation. It adds no `Invoked` edge from an agent graph node because factory agents do not create one. Uncertainty tracking lasts only for one agent invocation. The goal worker does not use MCP tools. No live MCP server or model provider has been exercised. The tests drive real Agent Framework `ChatClientAgent` function invocation with a scripted `IChatClient`, in-process MCP servers, a fake remote transport and an in-process Orleans test cluster. With them, the serial suite against four fresh local databases passed 340 unit, 113 integration and 3 architecture tests, with three standalone helpers skipped.

## Provider execution framework

`Aegis.Agents` defines the provider-neutral `IExecutionProvider`, `ProviderExecutionRequest`, `ProviderExecutionResponse` and `ProviderCapabilities` contracts. Implementations are registered with `ProviderRegistry` and are discoverable through their advertised model IDs, idempotency support, usage reporting and cost reporting. Hosts register their own adapters with dependency injection before calling `AddAegisProviderFramework`. This is configured-provider discovery only; it does not scan or connect to external ecosystems. `ProviderBackedAgentFactory` adapts a registered provider to the existing `IReasoningAgent` contract. The API registers the framework, but no provider is registered by default.

`ProviderExecutionService` obtains the trusted scope and rejects missing, unauthenticated, tenant-mismatched or execution-mismatched requests. It authorises the agent and the qualified model identifier `providerId/modelId` before invoking a provider. Configured agent instructions and user input are passed separately. Requested data context is resolved through the configured `IDataContextProvider` under the matching tenant and subject scope; the provider receives contextual metadata, not source rows. Provider start and terminal events record input/output hashes, usage, outcome and cost; provider start-audit failure prevents dispatch, and a terminal-audit failure after dispatch is reported as an uncertain outcome.

Usage token counts are optional and non-negative. Costs are explicitly `Unknown`, `Estimated` or `Reported`; known amounts require an uppercase three-letter currency code. These events provide an auditable cost record, not a billing ledger or reconciliation with provider invoices.

### Durable provider recovery

With `ConnectionStrings:ExecutionGraph`, the API registers `SqlServerProviderExecutionLedger` automatically. A failed SQL operation does not fall back to memory. Hosts without a ledger retain only a process-local guard (100,000 keys, fail closed at capacity); it cannot protect a restart. Callers must preserve `AgentInvocationRequest.OperationId` across retries: omitting it generates a new ID. The SQL key is **tenant + execution + operation**. The OpenAI-compatible HTTP `Idempotency-Key` is now a digest of that triple rather than the caller's bare GUID. Sending it does not establish provider support.

| Durable state | Permitted next action |
| --- | --- |
| Goal `Pending` / `Leased`, provider `NotStarted` | No model call yet on an ordinary attempt. A worker needs a current lease, authorisation, mandatory start audit and a committed provider start before calling. An expired pre-start reservation can be reclaimed. |
| `Dispatching` | The request may have been delivered. No second submission while leased. Expiry, missing confirmation, unclassified failure or terminal audit failure means `Uncertain`, not permission to repeat. |
| `Rejected` | Only proven non-delivery permits an identical retry: fenced pre-start abandonment or an audited `Rejected` with `ProviderUnreachable` or `ProviderAuthenticationRejected`. A previously rejected routed attempt is not replayed because a later route may have run. |
| `Uncertain` | With the original adapter's explicit `IProviderOperationReconciler`, look up the same scoped key without submitting a prompt. Without it, park the goal. Missing, conflicting or refused lookups do not prove non-delivery. |
| `Completed` | Block repeat execution. If goal completion was interrupted, only a fresh, audited lookup matching the recorded output digest can recover the answer. Otherwise the goal remains uncertain. |

The ledger retains identifiers, flags, attempts, lease metadata, timestamps and hashes, not prompts, credentials or answers. A changed request fingerprint cannot take over an operation. Goal retries share the five-claim limit and SQL backoff. `Pending` with `ProviderRecoveryOnly=1` can **only** retrieve a result, even after another restart. SQL goal completion requires the current attempt's confirmed digest and commits the encrypted response, graph evidence and goal audit together.

Since API 1.0.22 an `OpenAiCompatible` or `Foundry` roster entry on an OpenAI v1 Chat Completions endpoint can opt in to lookup with `RecoveryLookup: StoredCompletions` and a non-secret `RecoveryNamespace` (letters, digits, `.`, `_`, `-`, `:`; up to 128 characters). Requests then carry `store: true` and metadata `aegis_operation` (the same SHA-256 digest as the `Idempotency-Key`) and `aegis_model`. Recovery issues only a filtered `GET` list of stored completions for that tag and model: exactly one matching stored completion is returned to the registry, which still checks it against the ledger; no match returns nothing (which never proves non-execution, since storage may lag or have expired), and duplicates, more pages, HTTP errors or malformed lists fail the lookup. The effective namespace is a SHA-256 digest of the operator namespace, provider ID, endpoint, authentication mode, credential reference name, token scope and managed identity, never the secret; change `RecoveryNamespace` whenever the account, project or key domain changes. Opting in means the provider retains prompts and outputs under its stored-completion retention, so treat it as a data-handling decision. The Anthropic Messages, Bedrock Converse, Responses API, classic Azure `api-version`, local and Windows ML routes have no scoped lookup and remain operator-resolved. `SupportsIdempotency` alone is not a recovery protocol. **Distributed exactly-once execution is not guaranteed**: SQL cannot atomically commit a remote effect or revoke a request in flight. Do not clear the ledger or substitute a new operation ID to bypass uncertainty. See the [recovery runbook](docs/AEGIS-HANDOVER.md#provider-recovery).

API 1.0.7 adds migration `012_ProviderOperationSeals` and opt-in operator routes (`Aegis:ProviderOperations:Enabled`). The validated caller's tenant scopes every request. Grant `operations.admin` / `ExecutionEntity` for each exact resource independently: `provider.inspect` for `GET /api/operator/provider/{executionId}/{operationId}`, `provider.resolve` for `POST` to the same path with `/resolution`, and `provider.retention` for `POST /api/operator/provider/retention`. There are no default grants. Resolution accepts `ConfirmedCompleted`, `ConfirmedNotExecuted` or `Abandoned` and an `evidenceSha256` digest of separately retained evidence. It seals the original operation, preserves stored evidence, and cancels unclaimed reconciliation without creating a result or restarting work. Only authoritative evidence of non-execution justifies a separately authorised submission with a fresh ID. Conflicting decisions and active leases are refused; identical decisions are idempotent.

Retention additionally requires `Aegis:ProviderOperations:RetentionEnabled`. Each manual request supplies `minimumAgeDays` (30 to 3,650) and `batchSize` (1 to 100). It prunes only unleased completed provider rows with no associated goal or with a completed goal. Uncertain and rejected rows are not pruned. Keep seals and their audit records in the same consistent backup as work, responses and provider rows. Migration 012 requires runtime `SELECT` on seals; resolution requires `INSERT`, and retention additionally requires `DELETE` on provider rows. The worker gate is unchanged. The serial suite against four fresh local SQL databases passed 174 unit, 75 integration and 3 architecture tests; two standalone restart helpers were skipped.

#### Multi-silo termination tests

API 1.0.13 adds three SQL Server tests in `Aegis.IntegrationTests/SqlServerGoalSiloRecoveryTests.cs`, enabled by `AEGIS_GOAL_E2E_TEST_SQLSERVER_CONNECTION_STRING`. The test process hosts silo B. A child `dotnet test --no-build` process hosts silo A in the same SQL-clustered Orleans service with the same database, scope-ticket key and response key. A's real `GoalWorkDispatcher` instances claim goals and stop at file barriers: either inside the fake provider call or just before goal completion, after the ledger has recorded `Completed`. A test-host-only store decorator shortens the claim lease from two minutes to 20 seconds. The tests start workers directly; production code and the `Aegis:GoalWorker:Enabled` gate are unchanged.

| Test | Failure | Verified outcome |
| --- | --- | --- |
| `AbruptSiloKillParksInFlightAndDurablyCompletedCallsWithoutReplay` | A's process is terminated with `Process.Kill` (`TerminateProcess` on Windows; no Orleans, host or SQL shutdown runs). B declares A `Dead` in `OrleansMembershipTable` with default membership settings; in a two-silo cluster B's single vote is enough. | Without a reconciler, both the in-flight call and the completed-but-uncommitted call become `Uncertain` (`LeaseExpiredAfterDispatchStart`, attempt 1). The in-flight ledger row becomes `Uncertain` without an output digest; the completed row stays `Completed` with its digest. B sends neither prompt again (its transport sees only a separate control goal), no response is stored or returned, and resubmitting the idempotency key returns `Uncertain`. |
| `AbruptSiloKillRecoversOnlyThroughLookupsThatMatchTheLedger` | Same termination, with a fake `IProviderOperationReconciler` in both silos. | B calls the provider zero times and performs three lookups. The in-flight call (ledger `Uncertain`) and the durably completed call (lookup matching the recorded digest) complete on attempt 2, and their ledger rows confirm attempt 2. A lookup that conflicts with a `Completed` row's digest leaves the goal `Uncertain` (`ProviderOutcomeUnknown`), keeps attempt 1's confirmed digest and stores no response. Lookup audits carry `reconciliationOnly` and `originalOperationId`. |
| `StalledWorkerInAnotherSiloCannotCommitAfterItsLeaseIsRecovered` | A stays an active member but its worker is held in the provider call beyond its lease. | B parks the goal as `Uncertain`. When A is released, its ledger finish and `FailAsync` are refused for the stale token and `CompleteAsync` is never reached; goal and ledger rows are unchanged. A's late provider terminal audit (`Completed`) is still appended: it records what the stalled worker observed, but the ledger and queue remain authoritative. |

B's worker is started only after A is marked `Dead`, so B's grain calls do not depend on the dead silo; the recovery itself is driven by SQL lease expiry, not by membership. In each test the original goal lease token can no longer mark dispatch, complete, fail or release work, the original ledger token can no longer claim, start or finish the call, and the dispatch grain rejects the old lease. The in-process survivor replaces Orleans' `IFatalErrorHandler` so that a false death declaration is recorded rather than ending the test run; each test asserts that none occurred.

These tests exposed a SQL deadlock between concurrent audit appends for different executions of one tenant: serializable key-range locks let two transactions lock the same index gap and then both insert. A worker that lost its authorisation audit append was terminal-failed as `GovernanceDenied`. API 1.0.13 fixes `SqlServerAuditEventStore` and the shared `SqlServerGoalWorkStore.AppendAuditEventAsync` helper, and `ConcurrentAuditWritesForDifferentExecutionsDoNotDeadlock` reproduces the deadlock against the previous code.

Limits: one machine, loopback endpoints, fake or in-process transports and one silo terminated at a chosen barrier. Network partitions, SQL Server failover, simultaneous loss of every silo, clock skew and larger clusters are not covered. The goal path is a stateless single turn, so shared conversation history is not exercised. The child helper is skipped unless its parent sets the `AEGIS_GOAL_SILO_HELPER_*` variables; do not set them manually. None of this establishes exactly-once execution at an external provider. The serial suite against four fresh local databases passed 304 unit, 107 integration and 3 architecture tests, with three standalone helpers (two restart helpers and the silo helper) skipped.

There are no dedicated integrations for GitHub Copilot, Microsoft Copilot, Claude Code or Gemini; those names are future adapter targets only. The roster has native adapters for AWS Bedrock Converse and, since API 1.0.21, the Anthropic Claude Messages API. `OpenAiCompatibleProvider` can reach OpenAI-compatible endpoints, including loopback local servers (for example Ollama, Foundry Local or LM Studio) and Microsoft Foundry / Azure OpenAI endpoints with `Bearer`, `api-key` or (since API 1.0.20) Microsoft Entra ID token authentication. The provider-backed agent is a stateless single invocation; it does not restore Agent Framework sessions or dispatch through Orleans. Configure trusted identity/scope resolution, explicit policies, an audit store and provider adapters before enabling execution.

Windows ML and Foundry Local can route local models through an ordered `Devices` list, such as `["Npu", "Gpu", "Cpu"]`; the default is `["Cpu"]`. Windows ML uses the registered ONNX Runtime execution providers and needs `Aegis:WindowsMl:<provider-id>:ModelDirectory`. Foundry Local needs exact cached variant IDs under `DeviceModelIds` for the devices it serves. Existing generic loopback routes without a variant map are unchanged; Aegis cannot verify the device they use. Device fallback is allowed when a device is unavailable or loading fails before completion is submitted; uncertain generation is not retried. The selected device and known execution provider are recorded in the response, audit and dispatch trace.

Start-up inventories local model devices without loading models or registering providers. Enable `Aegis:LocalDevices:HealthProbeEnabled` to expose the authenticated `/health/local-devices` inference probe, separate from liveness and readiness. Use the [local-only live-validation mode](tools/Aegis.LiveValidation/README.md#local-device-checks) for operator-triggered registration and hardware verification.

To opt a running API or sample host into Windows ML registration, set `Aegis:WindowsMl:RegisterInstalledExecutionProviders` before launching the host. Registration is deferred to the first inference or explicit inference probe and only registers already-installed certified providers. The CLI registration switches apply to the validation process, not to a separate host.

## Intelligent model routing

`Aegis.Models` defines `IModelRouter`, `RoutingPolicy`, `ModelCapability` and `ModelSelection`; `Aegis.Providers` supplies the governed router. Register operator-supplied capability profiles with `AddAegisModelRouting(...)`. A profile is considered only when its provider is registered and advertises the exact model ID. GPT-5, Claude, Gemini, Llama and Phi family values are configuration labels only; they do not represent connected providers, confirmed model IDs or preloaded capability facts.

```csharp
var profiles = new[]
{
    new ModelCapability("configured-provider", "configured-gpt5-id", ModelFamily.Gpt5),
    new ModelCapability("configured-provider", "configured-claude-id", ModelFamily.Claude),
    new ModelCapability("configured-provider", "configured-gemini-id", ModelFamily.Gemini),
    new ModelCapability("configured-provider", "configured-llama-id", ModelFamily.Llama),
    new ModelCapability("configured-provider", "configured-phi-id", ModelFamily.Phi)
};
services.AddAegisModelRouting(profiles);
```

These are placeholders for operator-supplied IDs; the sample deliberately supplies no model measurements. Register real provider adapters separately before selecting any profile.

Profile values are nullable. Unknown cost, latency, context-window size, reasoning quality, tool support or code-generation quality remains unknown rather than being inferred. Quality values use an operator-supplied 0–100 scale, not a built-in benchmark. `EvidenceSource` and `EvidenceObservedAt` can identify the operator's supporting evidence. Cost quotes include an amount, uppercase currency and explicit pricing unit; the router never converts currencies or compares different units. Cost ranking requires a matching `ModelCostPreference`. A hard minimum context window, maximum latency, required tool support or maximum cost excludes profiles whose required value is unknown or fails the limit.

The policy's `RankingOrder` must list all six criteria exactly once. It is a lexicographic priority order: cost and latency prefer lower values; context window, reasoning quality and code-generation quality prefer higher values; tool support prefers `true`. For each criterion, known comparable values rank ahead of unknown or incomparable values. Remaining ties are resolved by provider ID, then model ID, using ordinal ascending order. The router filters missing providers, unadvertised models, policy-ineligible profiles and unauthorised routes before ranking. Model authorisation is performed against the qualified `providerId/modelId` in the current authenticated execution scope. Each result, including no eligible route, is appended to the configured durable `IAuditEventStore` as a model-routing audit event; append failure prevents returning a selection.

The router selects a route but does not execute it or connect to a model service. A caller can pass the selected provider and model IDs to `ProviderExecutionService`, which performs its normal scope and authorisation checks again before dispatch. No default capability profiles, prices, latency observations, quality scores, provider integrations or vendor benchmarks are supplied.

### Role-based model roster

`Aegis:ModelRoster` declares named `Local`, `Foundry`, AWS `Bedrock`, `OpenAiCompatible`, `Anthropic` or host-registered `WindowsMl` providers, their models, operator-defined roles and an explicit priority order per role. API 1.0.17 adds `OpenAiCompatible` for authenticated HTTPS Chat Completions endpoints, with explicit model IDs and a configuration credential reference. This uses the existing adapter and does not imply support for vendor-native APIs or feature parity. `RoleModelRouter` takes a role's routes in priority order and skips, with an audited reason, any route whose data classification ceiling is below the request, whose provider is unregistered or does not advertise the model, whose cost cap is not met, which fails the optional `RoutingPolicy` constraints, or which the scope may not select. `RoleRoutedModelExecutor` moves to the next eligible route only when a failure is known not to have executed; Bedrock SDK failures do not trigger fallback. Bedrock uses non-streaming Converse and the AWS SDK credential chain, not a credential stored or referenced in Aegis configuration. See [the handover](docs/AEGIS-HANDOVER.md#model-roster-and-role-routing) for configuration, IAM permissions and limits.

API 1.0.20 adds `AuthMode: EntraId` for `Foundry` providers (Microsoft Foundry and Azure OpenAI). The adapter obtains a Microsoft Entra ID access token through an Azure.Identity `TokenCredential`: `DefaultAzureCredential`, or a user-assigned managed identity when `ManagedIdentityClientId` is set. The scope follows the endpoint: `https://ai.azure.com/.default` for `/openai/v1/` and `/api/projects/` paths, and `https://cognitiveservices.azure.com/.default` for `/openai/deployments/` paths with an `api-version`; `TokenScope` may select one of these two explicitly. Tokens are sent only over HTTPS to `*.openai.azure.com`, `*.services.ai.azure.com` or `*.cognitiveservices.azure.com` on the default port, are cached until five minutes before expiry, are dropped after a 401/403 and are never logged or audited. `CredentialReference` is forbidden in this mode. A token that cannot be obtained produces `Rejected` with `ProviderCredentialUnavailable` before any request is sent, which counts as not delivered for fallback and retry. Hosts and tests can replace `IAzureTokenCredentialFactory`. Sovereign clouds are not supported. Grant the workload identity a data-plane role such as Cognitive Services OpenAI User or Azure AI User on the resource.

API 1.0.21 adds the `Anthropic` roster kind, a native, non-streaming, text-only adapter for the [Claude Messages API](https://platform.claude.com/docs/en/api/messages). `Endpoint` is the HTTPS API base URL (for example `https://api.anthropic.com`), to which `/v1/messages` is appended. The key named by `CredentialReference` is sent as `x-api-key`; `ApiVersion` sets `anthropic-version` (default `2023-06-01`), and `MaxOutputTokens` (1 to 128,000, required) is sent as `max_tokens`. Instructions and any history omission notice form the top-level `system` text; shared history becomes alternating `user`/`assistant` messages with consecutive same-role turns as separate text blocks. Text blocks are concatenated; `end_turn`, `stop_sequence` and `max_tokens` complete, `refusal`, `tool_use`, `pause_turn`, `model_context_window_exceeded`, `server_timeout` and `schema_enforcement_failed` fail, and unknown stop reasons are uncertain. Only refused or unresolvable connections and 401/403 are not delivered; 429, 529, other HTTP errors, timeouts and malformed responses are uncertain and never fall back. The `request-id` header is stored only as a SHA-256 digest. The OpenAI-compatible route to Anthropic remains available as an `OpenAiCompatible` provider.

API 1.0.24 lets `Local`, `Foundry` and `OpenAiCompatible` providers set an optional `MaxOutputTokens` (1 to 128,000), sent as `max_completion_tokens` by default or as `max_tokens` with `MaxOutputTokensParameter: max_tokens` for servers that only accept the older field. Without it no limit is sent, as before.

### Live validation (opt-in)

[`tools/Aegis.LiveValidation`](tools/Aegis.LiveValidation/README.md) is a separate console application, not part of `dotnet test`. With credentials supplied only through environment variables or user secrets, it sends one minimal request to each configured provider (OpenAI, DeepSeek, Azure OpenAI and Foundry with API key or Entra ID, Bedrock Converse, native Anthropic, Windows ML and Foundry Local) through the normal roster registration, with a small explicit output limit, and optionally checks OIDC discovery and a supplied token. It prints only outcome classification, error code, latency and model ID, redacts secrets, persists nothing and skips anything not configured: `dotnet run --project tools\Aegis.LiveValidation`.

### Shared conversation history

When Orleans storage (`ConnectionStrings:ExecutionGraph`) and an `Aegis:ConversationHistory` key are configured, role-routed executions share one provider-neutral history per tenant and conversation across local, Foundry and Bedrock models. `ConversationHistoryGrain` encrypts each turn's text with AES-GCM; tenant, conversation, execution, turn identity, role, classification, operation and provider/model provenance are bound as associated data, so tampering fails closed. Previous keys decrypt only, as for other Aegis key rings. Audit records hashes, counts and classifications only.

The whole history is classified at its most sensitive turn ever recorded (unknown is `Restricted`), and that classification is applied before route selection. A model below it is skipped, even when its allowance would not send the sensitive turn. History is never filtered or redacted per model. Each model receives the most recent whole exchanges within its `HistoryBudgetCharacters` allowance (UTF-16 characters, default 16,384, `0` for none), with a fixed omission notice when earlier turns are left out. Exchanges are mapped to each provider's native message format.

The user and assistant turns are recorded once, only after a completed response. Fallback attempts and uncertain or failed outcomes record nothing, and appends are idempotent per operation and version-guarded. Agent Framework session state remains separate and is not imported, history is not summarised and the goal worker is not wired to it. See [the handover](docs/AEGIS-HANDOVER.md#shared-conversation-history).

## MCP support

`Aegis.Mcp` provides `IMcpRegistry`, `IMcpServer`, `IMcpTool`, `McpCapability` and `McpExecutionContext`. Hosts register trusted server adapters in dependency injection before calling `AddAegisMcp()`. Discovery returns server and capability descriptors only; agent-facing callers receive no tool implementation or direct invocation delegate. Server and tool names, descriptions and schemas are untrusted metadata.

Discovery and invocation require an authenticated current execution scope and a trusted ambient `AgentIdentity` whose tenant and subject match that scope. Invocation checks agent authorisation, the exact MCP server and the fully qualified `serverId/toolId` capability before dispatch. A delegated agent scope passes the agent check only when its delegation lists the agent as an allowed child and depth remains. MCP start evidence is persisted before the tool handler runs. Start, completion and failure evidence records identifiers, an outcome code and upper-case SHA-256 digests of the serialised arguments (and, on completion, the result); raw arguments, results and descriptions are never stored. A failed mandatory start audit prevents dispatch. A tool may report its own definite (`Failed`) or `Uncertain` outcome; any other failure after dispatch, or an uncertain result or terminal audit, is reported as uncertain and is not retried. The operation ID is for audit correlation, not deduplication, and cannot guarantee exactly-once external effects.

### Execution-graph provenance

From API 1.0.12, `AddAegisMcp()` passes any registered `IExecutionGraph` to the registry. Each invocation then appends a `ToolInvocation` node (`MCP tools.call`) before authorisation. The node carries the execution, operation, scope, agent, server and tool identifiers and `requestSha256`. The governed executor links the agent, server and tool policy decisions, including denials, to it with `GovernedBy` edges. A terminal `Evidence` node (`MCP tool result`) with a `GeneratedBy` edge to the invocation records the outcome code, the request digest, the response digest on success and `trust=untrusted`. Callers may pass `invokingNodeId` to add an `Invoked` edge from an `Agent`, `Task` or `ToolInvocation` node. That node must belong to the current tenant and, when it has an `executionId` attribute, to the current execution; passing one without a graph is rejected. If the graph rejects the invocation node, nothing is dispatched. If the result node cannot be written after dispatch, the call fails as `Uncertain` with `ProvenanceIncomplete` once the terminal audit is written. Digests are unsalted SHA-256: they support integrity checks and correlation, but low-entropy arguments could be guessed from them.

### Remote MCP servers

`RemoteMcpServer` adapts one explicitly registered remote server to `IMcpServer`, so every remote call passes through the same registry authorisation, audit and provenance path. The operator declares each tool with a pinned input schema. Aegis never imports tools from `tools/list`, so a server cannot add tools, rename them or relax their schemas; the opt-in [drift check](#tool-definition-drift-checks) only compares the advertised definition with the pinned one. Schemas must use the enforceable subset: `type`, `properties`, `required`, `additionalProperties`, `items`, `enum`, `const`, length/item/property counts, numeric bounds, annotations and `x-mcp-header`. `$ref`, composition, conditionals, patterns, duplicate keywords and unknown keywords are rejected at registration rather than ignored. Arguments are validated before anything is sent; a violation fails definitely with `ArgumentsRejected.<reason>`.

`McpHttpTransport` implements the Streamable HTTP transport. The default protocol revision is `2026-07-28`: stateless, with request `_meta`, `MCP-Protocol-Version`, `Mcp-Method` and `Mcp-Name` headers, and `x-mcp-header` arguments mirrored into `Mcp-Param-*` headers, using the base64 sentinel for values that are not plain visible ASCII. A server may instead be configured for `2025-11-25` or `2025-06-18`, which use a fresh session per call: `initialize`, `notifications/initialized`, `tools/call`, then a best-effort `DELETE`. There is no automatic version probing or downgrade, and a server that negotiates another revision fails with `ProtocolVersionUnsupported` before the tool is called. Requests carry only the tool name, arguments and protocol metadata. No tenant, subject, agent, execution or operation identifier is sent.

Endpoint and network controls:

- Endpoints must be absolute `https` URLs without user information, query string or fragment. `localhost` names and non-public IP literals are rejected at registration.
- Each new connection re-checks the registered host and port and resolves DNS itself. Every resolved address must be permitted, which defends against DNS rebinding.
- Loopback, unspecified, link-local, multicast, documentation, benchmarking, 6to4, Teredo, NAT64 and IPv4-compatible addresses are always denied, as are IPv4-mapped forms of them and the cloud metadata addresses `169.254.169.254`, `100.100.100.200` and `fd00:ec2::254`. RFC 1918, shared-address (`100.64.0.0/10`) and unique-local IPv6 ranges require `AllowPrivateNetwork: true`.
- Redirects are never followed (`3xx` gives `RedirectRejected`). Proxies, cookies and automatic decompression are disabled, and TLS uses default certificate validation.
- Credentials are resolved for every request from `CredentialReference`, a configuration or secret-store key. They are sent only as `Authorization: Bearer` or a configured non-reserved header (`AuthMode: Header`), never in the URL. Values with control or non-ASCII characters are rejected before sending.
- Responses must be `application/json` or `text/event-stream`, uncompressed, and within `MaximumResponseBytes` (default 1 MiB, maximum 4 MiB). `TimeoutSeconds` is 1-300 (default 30).

Remote output is untrusted. The registry returns only a projection:

```json
{"trust":"untrusted","serverId":"…","toolId":"…","isError":false,"content":[{"type":"text","text":"…"}],"structuredContent":{},"omittedContentCount":0}
```

Non-text content, annotations and `_meta` are dropped and counted, with at most 256 text items. JSON-RPC envelopes are checked strictly:

- the ID must match;
- exactly one of `result` and `error` must be present;
- duplicate properties and batches are rejected;
- notifications are ignored;
- server-initiated requests (for example sampling or elicitation) are refused.

Outcomes are classified as follows:

| Outcome | Causes |
| --- | --- |
| `Failed` | Failures before `tools/call` is sent, rejected requests (4xx or redirect) and JSON-RPC errors (`RemoteError<code>`) |
| `Uncertain` | Timeouts, 5xx responses, interrupted or malformed responses and `input_required` results; these must not be retried automatically |

Exception messages and codes never contain credentials, payloads or response text.

`AddAegisRemoteMcp` composes servers from `Aegis:Mcp:RemoteServers`. Nothing is registered when the section is absent:

```json
{
  "Aegis": {
    "Mcp": {
      "RemoteServers": [
        {
          "ServerId": "example-remote",
          "Name": "Example remote MCP server",
          "Description": "Operator-registered remote tools.",
          "Endpoint": "https://mcp.example.test/mcp",
          "ProtocolVersion": "2026-07-28",
          "AuthMode": "Bearer",
          "CredentialReference": "McpSecrets:ExampleRemote",
          "TimeoutSeconds": 30,
          "MaximumResponseBytes": 1048576,
          "Tools": [
            {
              "ToolId": "search",
              "Name": "Search",
              "Description": "Searches the remote index.",
              "InputSchema": "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\",\"maxLength\":256}},\"required\":[\"query\"],\"additionalProperties\":false}"
            }
          ]
        }
      ]
    }
  }
}
```

Supply `InputSchema` as a single-line JSON string. Startup fails for any of the following, and it makes no network call:

- unknown keys, such as an inline `ApiKey`;
- an unresolved credential reference;
- a duplicate server ID;
- an unsafe endpoint;
- an unsupported schema or protocol revision.

Calls also require `UseMcpServer` and `InvokeTool` (`serverId/toolId`) grants. No remote server, endpoint or credential is configured by default.

#### Recommended server: Microsoft Learn (API 1.0.23)

[`samples/mcp/microsoft-learn.appsettings.json`](samples/mcp/microsoft-learn.appsettings.json) registers the public, read-only [Microsoft Learn MCP Server](https://learn.microsoft.com/en-us/training/support/mcp) as configuration only. It is not loaded by default: merge its `Aegis:Mcp` section into the host's configuration (for example an environment-specific `appsettings.<Environment>.json`) to opt in.

- Endpoint `https://learn.microsoft.com/api/mcp`, Streamable HTTP, `AuthMode: None` and no credential, as Microsoft documents.
- Pinned tools `microsoft_docs_search` (`query`), `microsoft_docs_fetch` (`url`) and `microsoft_code_sample_search` (`query`, optional `language`) were refreshed from live `tools/list` on 2026-12-24. `VerifyToolDefinitions` compares each advertised `inputSchema` with the pin using `JsonElement.DeepEquals` and refuses the call on any difference. Automated tests do not contact the server.
- `Aegis:Mcp:AgentToolGrants` grants the three tools to the single agent `learn-research-agent` with role `Sme` only. Grants must name a pinned tool on a registered server (the schema is taken from the pin), may not name the reserved `goal-worker` agent, and an agent's grants must share one role. The goal worker never receives MCP tools.
- Grants select mappings only; each call still needs execution-scope permissions for that tenant and subject in `Aegis:Authorization:Grants`: `agent.invoke` on `Agent`/`learn-research-agent`, `mcp.server.use` on `McpServer`/`microsoft-learn` and `tool.invoke` on `Tool`/`microsoft-learn/<toolId>`.

To refresh the pins, connect to the endpoint with a Streamable HTTP client such as MCP Inspector, without credentials. Send `initialize` and confirm the negotiated revision matches `ProtocolVersion` (currently `2025-11-25`), then send `notifications/initialized` and read every `tools/list` page. Keep only the approved tool IDs and copy each complete `inputSchema` as a JSON string into its matching `InputSchema`, preserving annotations and which properties are required. Set `ToolDefinitionsPinnedOn` to the date of the listing and keep verification enabled. No `tools/call` is needed to refresh the pins.

Substitution depends only on abstractions: `IMcpServerRegistrationSource` (descriptor, endpoint, transport settings and pinned schemas, read from configuration by default), `IMcpTransport` (Streamable HTTP by default), `IMcpCredentialResolver` (configuration lookup by default) and `IAgentMcpToolGrantPolicy` (configured grants, consumed by `AgentFrameworkAgentFactory` when no explicit mappings are passed). Each default is registered with `TryAdd`, so a host can register its own implementation first. To replace Microsoft Learn with, for example, the GitHub MCP server, change only configuration: set `ServerId`, `Endpoint` (from GitHub's current documentation), `AuthMode: Bearer` and `CredentialReference: McpSecrets:GitHub` (the token supplied through an environment variable or secret store), pin the read-only tools you intend to allow from its `tools/list`, and point the grants and authorisation permissions at the new server ID.

Not yet supported:

- MCP resources, prompts, sampling, elicitation and multi-round-trip input.
- OAuth authorisation flows.

Hosts must still supply trusted identity, scope resolution, explicit policy and durable audit, and must not treat MCP output as trusted context. The automated tests use an in-process fake transport, stub HTTP handlers and a fake DNS resolver. The live Microsoft Learn check listed tool definitions only; it did not invoke any tools.

#### Tool-definition drift checks

From API 1.0.14 a server entry may set `"VerifyToolDefinitions": true` (environment variable `Aegis__Mcp__RemoteServers__0__VerifyToolDefinitions=true`). It is off by default, and with it off no `tools/list` request is ever sent and calls behave exactly as before. When it is on, each governed call does the following after agent, server and tool authorisation, argument validation and the mandatory start audit, and before `tools/call`:

1. It sends `tools/list` to the same registered endpoint through the same transport, protocol revision, credential reference and origin, redirect and size safeguards. The stateless `2026-07-28` revision uses `Mcp-Method: tools/list` and request `_meta`. The handshake revisions list within the call's own fresh session, which is then closed as usual. Requests carry no tenant, subject, agent, execution or operation identifier.
2. It follows `nextCursor` for at most 16 pages and 1,024 advertised tools within one overall deadline equal to `TimeoutSeconds`. Each page is also bounded by `MaximumResponseBytes`.
3. It requires exactly one advertised tool whose `name` is the pinned `ToolId`, with an `inputSchema` that is JSON-equal to the pinned `InputSchema`. Object property order and equivalent number spellings (`1` and `1.0`) are ignored. Array order, including `required` and `enum`, is significant. Advertised descriptions, titles, annotations and every other tool are ignored.

Any refusal happens before `tools/call` is sent, so it is a definite `Failed` outcome. The audit and `Evidence` node record `Failed.<code>`:

| Code | Cause |
| --- | --- |
| `ToolDefinitionDrift.Missing` | No advertised tool has the pinned name. |
| `ToolDefinitionDrift.Duplicate` | The pinned name is advertised more than once, on one page or across pages. |
| `ToolDefinitionDrift.Ambiguous` | Another tool's name differs from the pinned name only by case. |
| `ToolDefinitionDrift.SchemaMismatch` | The advertised input schema differs from the pinned schema, for example a relaxed bound or an extra property. |
| `ToolList.Malformed`, `ToolList.CursorRepeated`, `ToolList.TooManyPages`, `ToolList.TooLarge` | Invalid list shape or cursor, a cursor loop, more than 16 pages or more than 1,024 tools. |
| `ToolList.ResponseRejected`, `ToolList.ResponseMissing`, `ToolList.ServerRequestRejected`, `ToolList.RemoteError<code>` | Invalid JSON-RPC envelope, no response, a server-initiated request or a JSON-RPC error (for example a server without `tools/list`). |
| `ToolList.<transport code>`, `ToolList.Timeout`, `ToolList.Cancelled` | A transport failure, the overall listing deadline or caller cancellation. |

Nothing from the advertised list is stored, trusted or used as configuration: endpoints, tool sets, descriptions and schemas still come only from operator configuration. Unauthorised calls and arguments rejected by the pinned schema send no remote request at all. The check runs for every call and is not cached. It proves only what the server advertised at that moment, not how the server will behave: a server could still advertise one schema and enforce another, or change between the list and the call. Each checked call costs one or more extra round trips (three or more requests in total for the handshake revisions).

The drift tests use an in-process fake transport only. With them, the serial suite against four fresh local databases passed 340 unit, 108 integration and 3 architecture tests, with three standalone helpers skipped.
