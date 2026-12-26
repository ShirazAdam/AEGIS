# Aegis handover

## Snapshot

This is a point-in-time handover of the code and discussion as at 11 December 2026. Progress may have changed: inspect the current branch, worktree, source and test results before continuing. The detailed [README](../README.md) contains design and operational background, but some older sections predate the goal-execution work; where they differ, verify the current code, especially `Aegis.Api\Program.cs`.

- Repository: `https://github.com/ShirazAdam/AEGIS.git`.
- Feature branch: `shirazadam-dotnet-11-solution-scaffold`; its observed remote head and the code baseline for this handover were `1a2b672c7dc5013e9a62e39d5fbcf572deb87d41`. This handover is a later **local-only** commit at creation; it will be available from origin only after that commit is pushed. The observed `origin/master` was `941f871ee26213a2190fd510deb278b77dcd5041`.
- Recent work: `4fbd105` added guarded goal-execution foundations; `fc3fcb1` added framework reasoning, encrypted responses and recovery work; `1a2b672` enabled governed context projection for the non-delegated reasoning path.
- The goal-execution slice is **not operational or production-ready**. Goal submission is opt-in and the worker is deliberately blocked at host startup. The controlled SQL-backed test host exercises the full path without enabling the production worker.

## Purpose and principles

Aegis means Agent Execution Graph Interconnected System. It is an **agent operating system**, not an agent framework. Goals are primary and the execution graph is the conceptual system of record. Context is projected rather than copied, every fact needs provenance, and agents never authorise themselves. Runtime governance must control agent, model, tool and data access; actions, model choices, MCP calls and data access must be auditable.

Microsoft Orleans is the execution runtime; Microsoft Agent Framework is the reasoning runtime. The Data Context Layer abstracts sources. Providers and cloud dependencies remain interchangeable. Preserve tenant isolation, fail-closed authorisation and mandatory audit, Clean Architecture, immutable records where practical, asynchronous APIs and unit-testable services. Treat external descriptions, model output and tool output as untrusted. Do not promise exactly-once external effects.

The solution targets .NET 11. Project references are checked for cycles in `Aegis.ArchitectureTests`. `Aegis.Api` is the composition host; core/contracts are in `Aegis.Abstractions`, `Aegis.Core`, `Aegis.Models` and the domain-specific projects. Some projects remain scaffolding; notably `Aegis.Web` is a separate placeholder host returning `Hello World!`, not a finished user interface.

## What exists

| Area | Implemented foundation and important limits |
| --- | --- |
| Execution graph | `Aegis.ExecutionGraph` has storage-neutral graph contracts, node and relationship types, traversal and decision tracing. `Aegis.Persistence` implements an append-only tenant-scoped SQL Server graph, dependency closure, graph audit and transactional graph outbox. The transport-neutral publisher and opt-in polling worker support bounded retry, dead-letter requeue and acknowledged-row pruning. No sink or broker is configured; Neo4j, Cosmos Graph and Neptune remain future providers. |
| Governance and identity | Trusted tenant/subject resolution, scoped grants, constrained agent delegation, static explicit-allow policy with deny precedence, governed executors and mandatory audit are implemented. The API has configurable JWT bearer validation and configuration-based grants; it supplies no grants or identity provider by default. Callers must not use tenant or subject headers as identity. |
| Audit and replay | SQL and in-memory audit stores, SQL per-execution hash chains, graph policy evidence and replay of recorded events exist. Replay reports integrity and incomplete operations; it does not rerun effects or reconstruct all unrecorded actions. Audit and graph changes are not universally one transaction. |
| Orleans | Grain foundations cover goals, tasks, conversations, planning, domain/SME metadata, validation, graph, catalogue, policy and audit; SQL storage, clustering and reminders have migrations. Reminders mark tasks ready, not execute models. Grain state is a projection; cross-store operations are not atomic. Agent-session JSON is AES-GCM protected in new and rewritten conversation state; public grain reads remain plaintext-facing and audit hashes remain over plaintext. Existing JSON snapshots are read as legacy plaintext and are encrypted on the next successful conversation-state write. Untouched historical conversations can therefore still contain plaintext until written or explicitly migrated. |
| Agent Framework and providers | Governed Agent Framework wrappers and a single-turn provider-backed bridge exist. `OpenAiCompatibleProvider` is configurable, requires an explicitly supplied endpoint and model IDs, supports `Bearer`, `api-key` header and (loopback only) unauthenticated modes plus an optional `api-version` query, and has a controlled HTTP test transport. It is not proof of a live provider connection. Model audit records hashes and outcome rather than raw prompts and responses; uncertain outcomes are not automatically retried. Refused/unresolvable connections and explicit 401/403 credential refusals are reported as `Rejected` (definitely not executed). Since API 1.0.15, factory-created agents can opt in to explicitly approved MCP tool mappings dispatched only through the MCP registry (see the MCP row). |
| Model routing | Operator-supplied capability profiles, eligibility filtering, model authorisation, deterministic ranking and audited selection/no-selection exist. The roster supports local OpenAI-compatible servers, Microsoft Foundry and AWS Bedrock Converse with role-based priorities, classification ceilings and audited safe fallback. Role-routed executions can share an encrypted, provider-neutral conversation history across all three, classified at its most sensitive turn (see [Shared conversation history](#shared-conversation-history)). Family labels do not imply prices, benchmarks or live availability. The goal worker does not use role routing yet. |
| Data Context | Source, asset, field, classification and lineage contracts; governed discovery and metadata projection exist. Projection filters by asset/field authorisation and classification, retains provenance and reports omissions. API 1.0.11 adds an opt-in, tenant-scoped durable SQL catalogue (migration 015) with optimistic versions, idempotent writes, keyset paging and transactional write audit, a governed catalogue wrapper and a metadata-only SQL Server connector whose connection strings are configuration references. No discovery trigger, cloud/SaaS connector, source-row retrieval, overlay or retention policy exists. |
| MCP | A governed registry, discovery, server/tool authorisation and audit with SHA-256 argument/result digests exist. API 1.0.12 adds execution-graph provenance (`ToolInvocation` node, `GovernedBy` policy edges, optional `Invoked` edge, untrusted `Evidence` result node) and an opt-in remote client (`RemoteMcpServer`, `McpHttpTransport`) with operator-pinned tool schemas, fixed HTTPS endpoints, connect-time DNS/IP checks, no redirects, per-request credential references and an untrusted output projection. API 1.0.14 adds an opt-in per-server `tools/list` drift check (`VerifyToolDefinitions`) that refuses a call, before `tools/call`, unless exactly one advertised tool matches the pinned name and input schema. API 1.0.15 adds an opt-in Agent Framework adapter: hosts pass explicit `AgentFrameworkMcpToolMapping` approvals (pinned function name, description and schema for a registered `serverId/toolId`) to the agent factory, and every call goes only through the registry with ambient scope checks, bounded untrusted result envelopes, a per-invocation call limit and no replay of uncertain calls. No remote server or mapping is configured, no live server has been exercised and no OAuth flow, sampling or elicitation exists. |
| Observability | `Aegis.Observability` exposes audit and operational spans, counts and durations. Opt-in SQL snapshots cover queue, provider ledger and allowlisted outbox state. OpenTelemetry console export is opt-in. Separate API liveness/readiness checks cover SQL, exact migration history and local Orleans participation. No remote exporter or alert policy is configured. |

### Guarded goal path

The intended path is authenticated submission -> trusted tenant/subject scope and explicit policy -> SQL goal/task graph records, audit and work queue -> leased Orleans-backed dispatch -> governed local `goal.metrics` tool -> governed model reasoning -> encrypted result -> authorised, audited retrieval. Current code includes:

- `GoalSubmissionEndpoints` defines opt-in `POST /api/goals` and `GET /api/goals/{executionId}/response`. POST requires one GUID `Idempotency-Key`. Accepted work is queued, **not** evidence of execution.
- Goal text is stored in the graph; protect the database, backups and access accordingly. The encrypted response design does not encrypt that goal text.
- `SqlServerGoalWorkStore` implements transactional submission, leases and fencing, bounded retry/backoff, audit writes and encrypted completion. Submission validates that the supplied SHA-256 digest matches the UTF-8 goal text before opening SQL. The [provider ledger](#provider-recovery) gates retries and recovery.
- `SqlServerGoalEndToEndTests` starts the API with its SQL-backed Orleans silo and uses locally signed JWTs and an in-process HTTP handler for the OpenAI-compatible adapter. It verifies the SQL queue, durable dispatch-grain state, governed `goal.metrics` output reaching Microsoft Agent Framework reasoning, encrypted responses and authorised retrieval. It also checks idempotent submission, cross-tenant and cross-subject denial, audit failures, key rotation, pre-dispatch recovery after a silo restart, and stale or duplicate dispatch fencing. Expired in-flight work is not replayed after restart. Most of these tests restart the host cleanly and set SQL lease timestamps to simulate expiry.
- `SqlServerGoalSiloRecoveryTests.cs` (API 1.0.13, same partial class and E2E database variable) runs silo A in a child `dotnet test --no-build` process and silo B in the test process, in one SQL-clustered Orleans service. A's real workers stop at file barriers inside the fake provider call or just before goal completion. The parent then terminates A's process with `Process.Kill` (no graceful shutdown), waits until B marks A `Dead` in `OrleansMembershipTable`, and starts B's worker; a third test keeps A alive but stalled past its 20-second test-only lease. They verify parking without a reconciler, lookup-only recovery that must match the ledger digest, refusal of the stale goal and ledger tokens for every write path the tests attempt, and that a late worker cannot commit. See the [README](../README.md#multi-silo-termination-tests). They do not cover network partitions, SQL failover or larger clusters, and do not prove exactly-once execution at an external provider.
- The test host registers and starts `GoalWorkDispatcher` explicitly. Provider calls remain outside grain turns. `Aegis:GoalWorker:Enabled=true` still intentionally throws in `Program.cs`; the production host does not start the worker.
- AES-GCM response encryption binds tenant, execution and work IDs as associated data. Retrieval requires the exact tenant, execution and subject, policy approval and audit; a digest is checked after decryption. Protection always uses the configured active key; configured previous keys are decryption-only. Use the [offline key lifecycle runbook](../README.md#encryption-key-lifecycle) to migrate and retire previous keys.
- Orleans agent-session encryption binds tenant, conversation, execution, agent ID and session version as associated data. The storage envelope is versioned and uses the same shared AES-GCM key-ring primitive; active keys encrypt, while configured previous keys only decrypt. Legacy JSON remains readable and is encrypted on the next successful conversation turn or session write, including other legacy sessions in that conversation. This lazy migration avoids dropping existing state, but it does not immediately encrypt inactive historical conversations; use an explicit, backed-up migration before claiming complete at-rest coverage. Missing/invalid keys, unknown key IDs, malformed envelopes, scope mismatches and tampering fail closed. Keep the active and retained previous keys secure and available to every silo that reads the corresponding state.
- The graph outbox publisher claims one tenant's message with a SQL lease and fencing token, calls a host-provided sink, and acknowledges only after acceptance. The opt-in worker uses the explicit tenant allowlist, capped exponential backoff and a bounded delivery cycle. Final failed or expired attempts park. The opt-in operator routes requeue via the current dead-letter token and prune aged acknowledged rows; see the [README](../README.md#execution-graph) for permissions and limits. Redelivery preserves `OutboxId`, so sinks and consumers must durably deduplicate it. No broker or sink is bundled or configured.
- The single-turn reasoning bridge supports governed Data Context for non-delegated and delegated provider executions. For delegated calls, it passes an explicit agent scope containing only the requested assets' existing data permissions and boundaries, and preserves the parent's classification ceiling. Scope-aware providers and authorisers are required; missing or mismatched scope is rejected, with no ambient/root-scope fallback. The goal worker does not request context. No streaming or provider-hosted tool bypass is enabled.

Start with `Aegis.Api\Program.cs`, `Aegis.Api\GoalWorkDispatcher.cs`, `Aegis.Orchestration\GoalWorkContracts.cs`, `Aegis.Persistence\SqlServerGoalWorkStore.cs` and `Aegis.Providers\ProviderFrameworkReasoning.cs`. Relevant tests include `Aegis.IntegrationTests\SqlServerGoalWorkTests.cs`, `OrleansRuntimeTests.cs`, `GoalResponseTests.cs` and `Aegis.UnitTests\ProviderFrameworkTests.cs`. SQL scripts are under `Aegis.Persistence\Migrations`.

### Provider recovery

API 1.0.6 adds `011_ProviderExecutions`; API 1.0.7 adds `012_ProviderOperationSeals`. Stop older workers first. Apply all migrations explicitly, grant runtime read/insert/update access to `dbo.ProviderExecutions`, read access to `dbo.ProviderOperationSeals`, and keep both in the same consistent backup as `ExecutionWorkItems`, responses, graph, audit and Orleans state. Never expire or restore ledger entries independently. `Program.cs` registers SQL tracking with `ConnectionStrings:ExecutionGraph`; custom hosts without `IProviderExecutionLedger` have process-local duplicate suppression only.

1. Correlate `dbo.ExecutionWorkItems`, `dbo.ProviderExecutions` and `dbo.ExecutionAuditEvents` by tenant, execution and operation. The first provider audit uses the operation ID; later attempts use distinct audit IDs with `originalOperationId` and, for lookups, `reconciliationOnly`. Incomplete historical starts remain visible. A pre-migration provider audit without a ledger row blocks resubmission; missing evidence after a goal dispatch never proves non-delivery.
2. `Pending -> Leased -> Dispatching` in the queue records the goal boundary. The grain records a claim, not a provider result. The service reauthorises each attempt, binds a SHA-256 fingerprint to subject, actor, agent, role, provider, model, conversation, input (including instructions, context and selected history), routing mode and recovery namespace. It reserves `NotStarted`, writes the provider start audit and commits `Dispatching` before execution. SQL checks the work lease, provider token, attempt and SQL clock. Standalone leases last two minutes; goal calls inherit the goal deadline. No database transaction spans the external call.
3. A confirmed provider, model and agent terminal audit permits `Completed` with an output hash. Goal completion additionally checks that this attempt confirmed the same hash before publishing the encrypted response. A proven pre-start abandonment or audited allow-listed refusal permits `Rejected -> NotStarted` on an identical request. The goal returns to `Pending` with `ProviderRejected`. Retry delay is five seconds times the attempt number; there are at most five goal claims in total. A different input, scope binding, model or recovery namespace cannot override a reservation.
4. After possible delivery, cancellation, timeout, unknown failure, expiry or missing terminal audit, withhold output. Expiry recovery runs on queue polling (standalone operations on the next claim), not a timer that resubmits. `Dispatching -> Uncertain` never authorises another execution. A completed provider call with no committed goal response also needs recovery. If the original adapter supports read-only lookup, SQL can queue `ReconciliationPending` with `ProviderRecoveryOnly=1`; the new worker repeats governance and local metrics, but the provider receives only a scoped lookup, not another execution. A confirmed result must match tenant, execution, operation, provider, model and any existing output hash. Failed lookup parks the goal; interrupted lookup can be reclaimed within the attempt bound.
5. For parked `Uncertain` or pending reconciliation, use the [operator routes](../README.md#durable-provider-recovery) only after checking authoritative provider records. A missing result or failed lookup does not exclude a request still in flight. Record the explicit disposition and SHA-256 digest of retained external evidence; do not upload evidence or manually reset leases. Work with no committed response stays `Uncertain`: even a provider confirmation does not reconstruct the answer. Only `ConfirmedNotExecuted` justifies a separate, authorised submission with a fresh operation ID. The original ID is sealed regardless of disposition. A provider must implement `IProviderOperationReconciler` and change its non-secret `RecoveryNamespace` when the provider account, deployment or key domain changes. Only an opted-in OpenAI v1 stored-completion route does so (see [Provider recovery lookups](#provider-recovery-lookups-api-1022)); Bedrock, Anthropic and every other route do not. An idempotency flag or header alone is insufficient. No distributed exactly-once guarantee is made.

Operator routes are opt-in and require exact tenant/subject `operations.admin` grants for `provider.inspect`, `provider.resolve` and `provider.retention` respectively. The resolution transaction locks the goal row before the ledger, refuses live leases, and appends the seal and audit atomically. Retention is independently opt-in and manual; one batch prunes at most 100 unleased completed rows aged at least 30 days, and skips work not known to be complete. Immutable seals and audit digests survive pruning. Retention needs `DELETE` on the provider ledger; do not grant deletion on seals or audit.

Controlled tests expire SQL leases during a paused call, restart the test host, fence late writers and exercise retrieval with an in-process fake. Since API 1.0.13, three two-silo tests also terminate a separate silo process at a barrier (or stall it beyond its lease) and recover from the surviving silo: without a reconciler both an in-flight call and a durably completed but uncommitted call stay `Uncertain` and are not resent; with a reconciler, recovery uses lookups only and a lookup that conflicts with a `Completed` digest stays `Uncertain`. A stalled worker's late provider audit is still appended after recovery, but its ledger finish and goal failure are refused. These are single-machine loopback tests, not network partitions, SQL failover or proof of a live provider's behaviour. Keep the worker gate closed. Role routing and shared history remain a separate dependent slice and are not on the goal path these tests exercise: first design durable logical-to-route attempt binding and recovery against the original history version so a changed roster or history cannot introduce a second effect.

The multi-silo tests exposed a SQL deadlock between concurrent audit appends for different executions of one tenant (serializable key-range locks on the shared index gap). A worker whose authorisation audit lost the deadlock was terminal-failed as `GovernanceDenied`. API 1.0.13 keeps the per-execution application lock for sequencing and reads `ExecutionAuditEvents` with read-committed locking in `SqlServerAuditEventStore` and `SqlServerGoalWorkStore.AppendAuditEventAsync`; `ConcurrentAuditWritesForDifferentExecutionsDoNotDeadlock` failed three times out of three before the change.

## Configuration and safe transfer

Pushing the Git branch transfers source and migration scripts, **not** databases, credentials, signing keys, response keys, identity-provider settings or model credentials. Never commit secrets; use environment variables or a suitable secret store. The following environment variable names use .NET's `__` configuration separator:

| Environment variable | Purpose |
| --- | --- |
| `ConnectionStrings__ExecutionGraph` | API SQL Server connection for graph, audit, queue, responses and Orleans. Migrations are explicit, not automatic. |
| `AEGIS_SQLSERVER_CONNECTION_STRING` | General SQL graph/audit and data catalogue integration tests. The catalogue tests create and drop a uniquely named probe schema, table and view. |
| `AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING` | Goal-work SQL integration tests. Use an **isolated disposable test database**: tests create schema objects and triggers and modify queue rows. Do not point at shared or production data. |
| `AEGIS_OUTBOX_TEST_SQLSERVER_CONNECTION_STRING` | Graph outbox claim/fencing integration tests. Use an **isolated disposable test database**; tests apply migrations and modify lease rows. |
| `AEGIS_GOAL_E2E_TEST_SQLSERVER_CONNECTION_STRING` | SQL-backed goal end-to-end tests. Use a fresh **isolated disposable test database** named `AegisGoalE2E_<32 lowercase hex digits>`; tests apply migrations, update lease rows and create a temporary audit trigger. |
| `Aegis__Authentication__Authority`, `Aegis__Authentication__Audience` | OIDC authority and audience for JWT validation; absent configuration fails closed. Optional `Aegis__Authentication__TenantClaim` and `Aegis__Authentication__SubjectClaim` default to `tenant_id` and `sub`. Tenant must be a non-empty GUID. |
| `Aegis__Authorization__Grants__0__TenantId`, `Aegis__Authorization__Grants__0__SubjectId`, `Aegis__Authorization__Grants__0__MaximumAgentDelegationDepth` | First configured tenant/subject grant and delegation depth. Further entries use increasing indexes. |
| `Aegis__Authorization__Grants__0__Permissions__0__Action`, `Aegis__Authorization__Grants__0__Permissions__0__ResourceKind`, `Aegis__Authorization__Grants__0__Permissions__0__ResourceId` | First exact permission of that grant; subsequent permissions use increasing indexes. There is no default allow. `execution.manage` / `ExecutionEntity` / `goal.submit` permits submission when policy and identity also match; other operations need their own grants. |
| `Aegis__GoalSubmission__Enabled` | Opt-in mapping of goal submission and response routes. Leave unset/false for a safe default: the worker is blocked, so submitted work will not be processed by this host. |
| `Aegis__GoalResponses__KeyId`, `Aegis__GoalResponses__Key` | Active response key identifier and base64-encoded 256-bit AES key, required when goal routes are enabled. Encryption uses this key. |
| `Aegis__GoalResponses__PreviousKeys__0__KeyId`, `Aegis__GoalResponses__PreviousKeys__0__Key` | Optional indexed previous key identifier and base64-encoded 256-bit AES key, used only to decrypt existing responses. Add further retained keys at indexes `1`, `2`, and so on. Key IDs must be unique across active and previous keys. |
| `Aegis__AgentSessions__KeyId`, `Aegis__AgentSessions__Key` | Active agent-session key identifier and base64-encoded 256-bit AES key. Required by the Orleans conversation grain whenever it reads or writes agent-session state. |
| `Aegis__AgentSessions__PreviousKeys__0__KeyId`, `Aegis__AgentSessions__PreviousKeys__0__Key` | Optional indexed retained agent-session key, used only to decrypt existing envelopes after rotation. Key IDs must be unique across active and previous keys. Retain old keys while any stored snapshots use them. |
| `Aegis__ConversationHistory__KeyId`, `Aegis__ConversationHistory__Key` | Active shared conversation-history key identifier and base64-encoded 256-bit AES key. Configuring this section together with `ConnectionStrings__ExecutionGraph` enables provider-neutral history for role-routed executions; a present section with a missing or invalid key fails at startup. Use a key separate from the agent-session and response keys. |
| `Aegis__ConversationHistory__PreviousKeys__0__KeyId`, `Aegis__ConversationHistory__PreviousKeys__0__Key` | Optional indexed retained conversation-history key, used only to decrypt existing turns after rotation. Retain it while any retained turn uses it. |
| `Aegis__GraphOutbox__Enabled` | Opt-in polling worker. Requires a registered `IGraphOutboxSink`, SQL connection, and explicit tenant IDs. Disabled by default. |
| `Aegis__GraphOutbox__TenantIds__0` | First tenant GUID the outbox worker may poll; further tenant IDs use increasing indexes. Only configured tenants are queried. |
| `Aegis__GraphOutbox__WorkerId`, `Aegis__GraphOutbox__LeaseSeconds`, `Aegis__GraphOutbox__RetryDelaySeconds`, `Aegis__GraphOutbox__PollIntervalSeconds` | Optional worker identity, bounded SQL lease, retry delay and idle polling interval. The sink must durably deduplicate by `OutboxId`; delivery is at least once. |
| `Aegis__GraphOutbox__MaximumAttempts`, `Aegis__GraphOutbox__RetryCapSeconds` | Bounded attempt count per cycle and maximum backoff; use the same policy on all workers. |
| `Aegis__GraphOutbox__OperatorEnabled`, `Aegis__GraphOutbox__RetentionEnabled` | Opt-in dead-letter inspection and requeue; separate opt-in for bounded acknowledged-row pruning. Both require the tenant allowlist and explicit governance grants. |
| `Aegis__Telemetry__SnapshotsEnabled`, `Aegis__Telemetry__SnapshotIntervalSeconds`, `Aegis__Telemetry__ConsoleExporterEnabled` | Opt-in SQL state metrics with a 15 to 300 second interval (default 30) and independent opt-in console export. No remote credentials or provider checks. |
| `Aegis__Internal__ScopeTicketSigningKey` | Base64-encoded shared signing key of at least 256 bits; required when goal routes are enabled and must be shared by participating Orleans silos. |
| `Aegis__ModelProvider__Endpoint`, `Aegis__ModelProvider__ApiKey`, `Aegis__ModelProvider__ModelIds__0` | Legacy single OpenAI-compatible endpoint, secret and first advertised model ID; further model IDs use increasing indexes. HTTPS is required except loopback HTTP for development. Optional `Aegis__ModelProvider__ProviderId`, `Aegis__ModelProvider__TimeoutSeconds`, `Aegis__ModelProvider__AuthMode` (`Bearer` default, `ApiKeyHeader`, or loopback-only `None`) and `Aegis__ModelProvider__ApiVersion` configure the adapter. Cannot be combined with `Aegis__ModelRoster`. |
| `Aegis__ModelRoster__Roles__0__Name`, `Aegis__ModelRoster__Roles__0__Priority__0` | First role name (lowercase identifier) and its highest-priority route `providerId/modelId`; further roles and routes use increasing indexes. |
| `Aegis__ModelRoster__Providers__0__Id`, `__Kind`, `__Endpoint`, `__AuthMode`, `__CredentialReference`, `__ApiVersion`, `__TimeoutSeconds`, `__TokenScope`, `__ManagedIdentityClientId`, `__RecoveryLookup`, `__RecoveryNamespace`, `__MaxOutputTokens`, `__MaxOutputTokensParameter` | First roster provider. `Kind` is `Local` (loopback only), `Foundry` (HTTPS only), `OpenAiCompatible` (HTTPS only), `Anthropic` (HTTPS API base URL, API 1.0.21; requires `CredentialReference` and `MaxOutputTokens`, forbids `AuthMode`, optional dated `ApiVersion` for `anthropic-version`), `Bedrock` or host-registered `WindowsMl`. `AuthMode` is `Bearer`, `ApiKeyHeader`, `EntraId` (Foundry only, API 1.0.20) or `None` (not permitted for Foundry). `CredentialReference` names another configuration key holding the secret; it is forbidden with `EntraId`. `TokenScope` (optional, `https://ai.azure.com/.default` or `https://cognitiveservices.azure.com/.default`) and `ManagedIdentityClientId` (optional user-assigned managed identity client ID GUID) apply only to `EntraId`. `RecoveryLookup` (`None` or `StoredCompletions`, API 1.0.22) and `RecoveryNamespace` opt an OpenAI v1 Chat Completions route into stored-completion recovery lookups; see [Provider recovery lookups](#provider-recovery-lookups-api-1022). `MaxOutputTokens` is required for `Bedrock`, `Anthropic` and `WindowsMl`; since API 1.0.24 it is optional for OpenAI-compatible kinds, with `MaxOutputTokensParameter` `max_completion_tokens` (default) or `max_tokens`. |
| `Aegis__ModelRoster__Providers__0__Models__0__Id`, `__Roles__0`, `__Description`, `__MaximumDataClassification`, `__HistoryBudgetCharacters`, `__Cost__Amount`, `__CostCap__Amount` (with `__Currency`, `__Unit`) | First model of that provider, its roles, description, classification ceiling (missing means `Public`), shared-history allowance in characters (default 16,384; `0` sends no prior turns) and optional operator-supplied facts: `Family`, `ContextWindowTokens`, `LatencyMilliseconds`, `ReasoningQuality`, `SupportsTools`, `CodeGenerationQuality`, `EvidenceSource`, `EvidenceObservedAt`. |
| The key named by each `CredentialReference`, for example `Aegis__ModelSecrets__Foundry` | The provider credential. Supply it only through an environment variable or a configured secret store; it must resolve at startup when the provider authenticates. |
| `Aegis__GoalWorker__Enabled`, `Aegis__GoalWorker__ModelId`, `Aegis__GoalWorker__Instructions` | Worker configuration exists for future use; **do not enable** while the explicit host gate remains. |
| `Aegis__DataCatalogue__Enabled` | Opt-in durable data catalogue. Requires `ConnectionStrings__ExecutionGraph` and migration 015; registers the governed catalogue, discovery service and Data Context provider. Disabled by default. |
| `Aegis__DataConnectors__SqlServer__Sources__0__TenantId`, `__SourceId`, `__ConnectionStringReference`, `__Schemas__0`, `__MaximumAssets`, `__DefaultClassification` | First tenant-bound SQL Server metadata source. `ConnectionStringReference` names another configuration key holding the connection string; inline `ConnectionString` values fail at startup. `DefaultClassification` defaults to `Unknown`, which context generation withholds. Optional `Aegis__DataConnectors__SqlServer__ConnectorId` defaults to `sqlserver`. No source is configured by default. |
| `Aegis__Mcp__RemoteServers__0__ServerId`, `__Name`, `__Description`, `__Endpoint`, `__ProtocolVersion`, `__AuthMode`, `__CredentialReference`, `__CredentialHeaderName`, `__AllowPrivateNetwork`, `__TimeoutSeconds`, `__MaximumResponseBytes`, `__VerifyToolDefinitions` | First explicitly registered remote MCP server. `Endpoint` must be an HTTPS URL without user information, query or fragment. `ProtocolVersion` is `2026-07-28` (default), `2025-11-25` or `2025-06-18`. `AuthMode` is `Bearer` (default), `Header` (with a non-reserved `CredentialHeaderName`) or `None`. `CredentialReference` names another configuration key holding the credential, which must resolve at startup and is read again for each request. Private networks need `AllowPrivateNetwork=true`; metadata and loopback addresses are always denied. `VerifyToolDefinitions=true` opts into the per-call `tools/list` drift check (default `false`). Unknown keys fail at startup. No server is configured by default. |
| `Aegis__Mcp__RemoteServers__0__Tools__0__ToolId`, `__Name`, `__Description`, `__InputSchema` | First operator-declared tool on that server, with its pinned single-line JSON input schema in the supported subset. Calls also need `UseMcpServer` and `InvokeTool` (`serverId/toolId`) grants. |
| `Orleans__ClusterId`, `Orleans__ServiceId` | Optional Orleans deployment identifiers. |
| `Orleans__Endpoints__AdvertisedIPAddress`, `__SiloPort`, `__GatewayPort`, `__ListenOnAnyHostAddress`, `__UseAppServicePrivateNetwork` | Optional silo endpoints (API 1.0.25; defaults 11111 and 30000, ports must differ). `UseAppServicePrivateNetwork=true` reads `WEBSITE_PRIVATE_IP` and the first two `WEBSITE_PRIVATE_PORTS` and listens on any address; missing values fail at start-up. Unset keeps Orleans' default endpoint selection. |
| `Aegis__KeyVault__Uri`, `Aegis__KeyVault__ManagedIdentityClientId` | Optional Key Vault configuration source (API 1.0.25). The URI must be exactly `https://<name>.vault.azure.net/`; the optional GUID selects a user-assigned managed identity, otherwise `DefaultAzureCredential` is used. Secret names use `--` for `:`. Secrets load once at start-up. Unset adds nothing. |

The permission examples describe configuration structure, not an instruction to grant broad access. For the worker test's specific grants see `Aegis.IntegrationTests\OrleansRuntimeTests.cs`; response retrieval also needs an explicit `data.access` / `ExecutionEntity` / `goal.response` grant. Configuration-based grants and static policy are a foundation, not a production policy-management system.

## Model roster and role routing

`Aegis:ModelRoster` (`Aegis.Providers\ModelRoster.cs`) declares named providers, their models, operator-defined roles and an explicit priority per role. When it exists, `Program.cs` calls `AddAegisModelRoster`, which validates it and registers one adapter per provider, the capability catalogue, `IModelAuthorisation`, `RoleModelRouter` and `RoleRoutedModelExecutor`. Local and Foundry use named HTTP clients `Aegis.ModelRoster.<providerId>`; Bedrock uses a regional AWS SDK client. With no roster, behaviour is unchanged and the legacy `Aegis:ModelProvider` section still registers a single adapter. Configuring both fails at startup; to migrate, move the legacy provider into the roster as a provider entry with a `CredentialReference` and delete the legacy section. The goal worker still reads `Aegis:GoalWorker:ModelId` and the legacy provider ID; it does not use role routing yet, and its host gate is unchanged.

Example shape (placeholder values only; put secrets in environment variables or a secret store, never in committed files):

```json
{
  "Aegis": {
    "ModelRoster": {
      "Roles": [
        { "Name": "planning", "Priority": [ "laptop/<local-model-id>", "foundry/<deployment-or-model-id>", "bedrock-eu/<converse-model-or-inference-profile-id>" ] },
        { "Name": "code", "Priority": [ "foundry/<deployment-or-model-id>", "laptop/<local-model-id>" ] }
      ],
      "Providers": [
        {
          "Id": "laptop", "Kind": "Local", "AuthMode": "None",
          "Endpoint": "http://127.0.0.1:<port>/v1/chat/completions",
          "Models": [
            { "Id": "<local-model-id>", "Roles": [ "planning", "code" ],
              "Description": "<short description>", "MaximumDataClassification": "Confidential",
              "HistoryBudgetCharacters": 32768 }
          ]
        },
        {
          "Id": "foundry", "Kind": "Foundry", "AuthMode": "ApiKeyHeader",
          "Endpoint": "https://<resource>.openai.azure.com/openai/deployments/<deployment>/chat/completions",
          "ApiVersion": "<api-version>",
          "CredentialReference": "Aegis:ModelSecrets:Foundry",
          "Models": [
            { "Id": "<deployment-or-model-id>", "Roles": [ "planning", "code" ],
              "MaximumDataClassification": "Internal",
              "CostCap": { "Amount": 0, "Currency": "<ISO>", "Unit": "<pricing unit>" } }
          ]
        },
        {
          "Id": "bedrock-eu", "Kind": "Bedrock",
          "Region": "eu-west-2", "MaxOutputTokens": 1024, "TimeoutSeconds": 90,
          "Models": [
            { "Id": "<converse-model-or-inference-profile-id>", "Roles": [ "planning" ],
              "MaximumDataClassification": "Public" }
          ]
        }
      ]
    }
  }
}
```

The credential is then supplied as `Aegis__ModelSecrets__Foundry`. For Foundry's OpenAI v1 endpoint (`.../openai/v1/chat/completions`) omit `ApiVersion`; the model ID is sent in the request body.

Validation (startup, fail closed): 1-32 providers with unique IDs; 1-64 roles with unique lowercase names; at most 256 models and 32 routes per role; unique `providerId/modelId`; every model declares at least one known role, every role priority entry names a roster model that declares the role, and every model declaring a role appears in that role's priority list; enum values are names, not numbers. Local and Foundry endpoints have no user information, query or fragment; `Local` must be loopback, `Foundry` must be HTTPS and authenticated. Authenticated Local/Foundry providers require a resolvable `CredentialReference` configuration key (`None` forbids one). Inline secrets, including AWS access key and session token fields, are rejected. A secret placed under a *referenced* key in a committed file cannot be detected: do not do it.

Bedrock requires an AWS SDK-known `Region` and `MaxOutputTokens` from 1 to 16,384 (use a value within the selected model's own limit). Set the exact Converse-compatible model ID or inference profile ID/ARN in `Models[].Id`. The source region must support Bedrock Runtime and be able to invoke that model or profile; some models require an inference profile instead of a base model ID. Confirm permitted destination regions and data residency before using a cross-region profile. This text-only adapter requires a model that supports system text and does not support tools, streaming or managed prompt ARNs. `TimeoutSeconds` defaults to 90.

Bedrock uses the AWS SDK for .NET default credential chain. Prefer a workload IAM role in production and a short-lived AWS profile or IAM Identity Center (SSO) session for local use. Do not set `Endpoint`, `AuthMode`, `CredentialReference` or `ApiVersion` for Bedrock, or put AWS keys in Aegis configuration. Grant only `bedrock:InvokeModel` for non-streaming Converse, scoped to approved model resource ARNs. For inference profiles, allow the profile ARN and the backing foundation-model ARNs in every permitted destination region, subject to the relevant IAM policy and service control policies. `bedrock:InvokeModelWithResponseStream` is not needed. See [AWS Converse permissions](https://docs.aws.amazon.com/bedrock/latest/APIReference/API_runtime_Converse.html).

Routing order semantics: candidates are the role's priority list in order. Each is checked, in this order, for data classification, provider registration, model advertisement, cost cap, `RoutingPolicy` hard constraints (minimum context window, maximum latency, tool support, maximum cost; unknown values fail) and Aegis model authorisation of `providerId/modelId`. Eligible routes keep their priority order; the first is selected and the remainder are the only permitted fallbacks. Because priority is a strict total order, the policy's `RankingOrder` is not used for role routes; use `IModelRouter` for criterion ranking. The `ModelRoleRoutingSelection` audit event records the role, effective classification, policy ID, outcome, reason (`Selected`, `NoEligibleRoute` or `UnknownRole`), counts, each candidate as `position:providerId/modelId:outcome` and the selected route and position. It never records prompts, context or credentials; append failure prevents returning a selection.

Classification rule: a route may receive a request only when the request classification is at or below the model's `MaximumDataClassification` (`Public` < `Internal` < `Confidential` < `Restricted`, the existing `Aegis.DataContext.DataClassification`). A model without a configured ceiling is `Public`; `Unknown` is invalid as a ceiling and, as a request classification, is treated as `Restricted`. When the invocation requests projected data context, the executor raises the request classification to at least the execution scope's `MaximumDataClassification`.

Cost cap: an operator ceiling on the model's quoted unit price, not a spend budget. A capped route is eligible only when it also has an operator-supplied `Cost` quote in the same currency and unit at or below the cap.

Fallback semantics (`RoleRoutedModelExecutor`): it moves to the next eligible route only when `ProviderFailureClassifier` classifies the failure as `NotDelivered`: a `Rejected` provider outcome with `ProviderUnreachable` (name resolution failure, or connection refused/host or network unreachable before any request was sent) or `ProviderAuthenticationRejected` (explicit HTTP 401/403; the request reached the endpoint, which was already permitted to receive that classification, but refused it), or an Aegis `AuthorisationDeniedException` before dispatch. Everything else is `Uncertain` and is rethrown without trying another route: timeouts, resets, TLS/proxy errors, truncated responses, 5xx or other non-success statuses, other `Rejected` codes (for example `DuplicateOperation`), audit failures and cancellation. Each failed attempt writes a `ModelRouteFallback` audit event (`FallbackToNextRoute`, `FallbackRefused` or `NoFurtherRoute`) with the logical operation ID, the attempt's operation ID, role, positions, provider/model, failure class and error code. The first attempt uses the caller's operation ID; later attempts use a deterministic derived ID. The ledger does not re-execute a rejected route on replay because a later route may already have run. Provider registration is append-only, so routes registered at selection remain registered at execution.

Bedrock SDK failures do not extend the fallback allow-list: network faults, timeouts, access errors, throttling, validation errors and 5xx responses are uncertain, as this adapter does not treat them as proof that no model ran. SDK retries and redirects are disabled for inference. Converse returns text, input/output token counts and an allow-listed stop reason; `max_tokens` denotes potentially truncated text, while filtering or an unsupported tool stop is a failure, not empty output or a fallback. Aegis does not log prompts, outputs, credentials or raw SDK errors. AWS-side model invocation logging is a separate account setting.

Limits and follow-ups: no live endpoint has been called; per-request spend budgets, health probing and circuit breaking remain unimplemented.

### Microsoft Entra ID for Foundry and Azure OpenAI (API 1.0.20)

A `Foundry` roster provider may set `AuthMode: EntraId` instead of an API key. `AddAegisModelRoster` registers `IAzureTokenCredentialFactory` (default `AzureIdentityTokenCredentialFactory`): `ManagedIdentityCredential` for a configured `ManagedIdentityClientId`, otherwise `DefaultAzureCredential`. Replace the registration to inject another credential; tests use a fake `TokenCredential`.

- Scope, per current Microsoft Learn guidance ([keyless authentication for Foundry Models](https://learn.microsoft.com/azure/foundry/foundry-models/how-to/configure-entra-id) and the [Azure OpenAI client library](https://learn.microsoft.com/dotnet/api/overview/azure/ai.openai-readme)): `https://ai.azure.com/.default` for `/openai/v1/` and `/api/projects/` paths on `*.openai.azure.com` or `*.services.ai.azure.com`; `https://cognitiveservices.azure.com/.default` for `/openai/deployments/` paths. Other paths need an explicit `TokenScope`, and only those two scopes are accepted.
- The endpoint must be HTTPS on the default port with a `*.openai.azure.com`, `*.services.ai.azure.com` or `*.cognitiveservices.azure.com` host, so a misconfigured endpoint cannot receive a bearer token. Sovereign clouds are not supported. `CredentialReference` and inline secrets are rejected.
- The adapter caches a token until five minutes before expiry (or its refresh time), drops it after a 401/403 and requests a new one on the next call. Token values and credential error messages are never logged, audited or returned.
- Token acquisition happens before the request is built. Any failure, or an empty or expired token, returns `Rejected` with `ProviderCredentialUnavailable`; `ProviderFailureClassifier` treats it as `NotDelivered`, so the ledger permits an identical retry and role routing may fall back. Caller cancellation during acquisition is propagated and, like other cancellation, is treated as uncertain.
- Grant the workload identity a data-plane role (for example Cognitive Services OpenAI User or Azure AI User) on the resource. The sample `Foundry` and `AzureOpenAI` profiles now use `EntraId`; `MultiProvider` keeps the API-key alternative.

The legacy `Aegis:ModelProvider` section does not support `EntraId`; move the provider into the roster.

The full serial suite passed 366 unit, 116 integration, 3 architecture and 21 sample tests, with the three standalone helpers skipped, against four fresh disposable databases on `LENOVOLEGION` that were removed afterwards. The new cases use fake `TokenCredential`s and in-process HTTP handlers only; no Azure tenant or live endpoint was contacted.

### Native Anthropic Claude Messages (API 1.0.21)

`Kind: Anthropic` registers `AnthropicProvider` behind the named HTTP client `Aegis.ModelRoster.<providerId>` (redirects disabled). It posts to `{Endpoint}/v1/messages` with `x-api-key` from `CredentialReference`, `anthropic-version` from `ApiVersion` (default `2023-06-01`; [API versions](https://platform.claude.com/docs/en/api/versioning) lists `2026-10-21` as the latest, which removes sampling parameters this adapter does not send) and `max_tokens` from the required `MaxOutputTokens`. Use a value within the selected model's own limit. The adapter is non-streaming and text-only: models cannot declare tools, and no thinking, prompt caching, citations, files, batches or `anthropic-workspace-id` header are used, so a credential that acts on several workspaces is unsupported.

Outcome classification matches the other remote adapters:

- `Rejected` and not delivered: a refused or unresolvable connection before sending (`ProviderUnreachable`) or HTTP 401/403 (`ProviderAuthenticationRejected`).
- `Uncertain`, never falling back: 429 (`AnthropicRateLimited`), 529 (`AnthropicOverloaded`), any other non-success status including 400 and 5xx (`ProviderHttpError`), timeouts, resets, truncated, malformed or oversized responses, empty text and unknown stop reasons. Anthropic's own documentation says 500 and 529 can be retried, but that does not prove the model did not run, so Aegis does not retry them.
- `Failed` after the model ran: `refusal`, `tool_use`, `pause_turn`, `model_context_window_exceeded`, `server_timeout` and `schema_enforcement_failed`, recorded with the stop reason.
- `Completed`: `end_turn`, `stop_sequence` or `max_tokens` (possibly truncated), with concatenated text blocks, `input_tokens`/`output_tokens` usage and a SHA-256 digest of the `request-id` header.

Classification ceilings, history allowances and audited fallback are unchanged. The sample `Claude` profile now uses the native kind; the OpenAI compatibility route stays documented as an alternative. Anthropic documents no idempotency key and no retrieval of an individual Message by ID (only Message Batches are retrievable), so this adapter does not implement `IProviderOperationReconciler`; uncertain Anthropic outcomes stay operator-resolved.

The full serial suite passed 389 unit, 116 integration, 3 architecture and 21 sample tests, with the three standalone helpers skipped, against four fresh disposable databases on `LENOVOLEGION` that were removed afterwards. The Anthropic cases use in-process HTTP handlers only.

### Provider recovery lookups (API 1.0.22)

Provider capabilities, checked against current provider documentation:

| Route | Scoped read-only lookup | Status |
| --- | --- | --- |
| OpenAI / Azure OpenAI / Foundry v1 Chat Completions | Stored completions (`store: true`, `metadata`), listed with `GET /v1/chat/completions?metadata[k]=v` | Implemented as an opt-in |
| OpenAI Responses API | `GET /v1/responses/{id}` needs the provider's response ID, which is unknown exactly when the outcome is uncertain | Not implemented; the adapter does not use Responses |
| Classic Azure `/openai/deployments/...?api-version=` | Stored completions use a different preview route | Not implemented; rejected with the opt-in |
| Bedrock Converse | No lookup by request; only asynchronous invoke jobs (`GetAsyncInvoke`/`ListAsyncInvokes`) are retrievable | Operator-resolved |
| Anthropic Messages | No retrieval of a Message by ID and no idempotency key; only Message Batches are retrievable | Operator-resolved |
| Local, Foundry Local, Windows ML | No provider-side record | Operator-resolved |

Configuration: on an `OpenAiCompatible` or `Foundry` entry whose endpoint path ends `/v1/chat/completions` (no query, no `ApiVersion`), set `RecoveryLookup: StoredCompletions` and a non-secret `RecoveryNamespace`. Validation rejects the opt-in for other kinds and paths, a namespace without the opt-in and the opt-in without a namespace. The roster then registers `StoredCompletionRecoveryProvider`, which wraps the unchanged adapter and implements `IProviderOperationReconciler`. Entries without the opt-in register the plain adapter, so their ledger fingerprints and `canReconcile` behaviour are unchanged.

Send path: the request adds `store: true` and metadata `aegis_operation` (SHA-256 of tenant, execution and operation, identical to the `Idempotency-Key`) and `aegis_model` (the roster model ID). No prompt text or identifiers are placed in metadata.

Lookup path: `GET {endpoint}?metadata[aegis_operation]=<tag>&metadata[aegis_model]=<model>&limit=2` with the same authentication (including Entra ID tokens). The adapter re-checks both metadata values locally, so a server that ignores the filter cannot produce a false match. Exactly one match with one text choice returns `Completed` with its usage and a digest of the stored ID; the `ProviderRegistry` then applies its existing tenant, execution, operation, model, provider and output-digest checks. No match returns `null`, which the registry treats as unconfirmed and keeps `Uncertain`: storage may lag, have expired or never have been written (for example when a project disables storage). Duplicates, `has_more`, non-success status (a 401/403 also discards a cached Entra token), timeouts or a malformed list throw and also stay `Uncertain`. The reconciler can never produce `ConfirmedNotExecuted`; that remains an operator disposition.

Recovery namespace: the reconciler's `RecoveryNamespace` is `openai-stored-completions:v1:` plus a SHA-256 digest over the operator namespace, provider ID, endpoint, authentication mode, credential reference name, token scope and managed identity client ID. It contains no secret and does not change when a secret value rotates within the same reference. Change `RecoveryNamespace` whenever the account, project, organisation or key domain behind the same configuration changes, because stored completions are only visible within that domain.

Data handling: opting in makes the provider retain prompts and completions under its stored-completion retention (OpenAI documents 30 days) and makes them visible to anyone with list access in that project. Only enable it where that is acceptable for the classifications routed to the model. No sample profile enables it.

The full serial suite passed 408 unit, 116 integration, 3 architecture and 21 sample tests, with the three standalone helpers skipped, against four fresh disposable databases on `LENOVOLEGION` that were removed afterwards. The new cases in `StoredCompletionRecoveryTests.cs` use in-process HTTP handlers only: no live provider was contacted.

### Microsoft Learn MCP registration (API 1.0.23)

[`samples/mcp/microsoft-learn.appsettings.json`](../samples/mcp/microsoft-learn.appsettings.json) is the recommended first remote MCP server: public, read-only, Streamable HTTP and unauthenticated (`https://learn.microsoft.com/api/mcp`). It is not loaded by default; an operator merges its `Aegis:Mcp` section into host configuration. API 1.0.26 refreshed the three tool schemas from a live `tools/list` on 2026-12-24 and confirmed protocol `2025-11-25`. No tools were invoked. `VerifyToolDefinitions` remains on and refuses calls if the advertised schema differs from its pin. See the [refresh procedure](../README.md#recommended-server-microsoft-learn-api-1023).

New configuration: `Aegis:Mcp:AgentToolGrants` entries (`AgentId`, `Role`, `ServerId`, `ToolId`, optional `FunctionName`, `Description`) give one agent and role approved mappings; the sample grants all three tools to `learn-research-agent` (`Sme`) only. Grants are validated at startup against registered, pinned tools, reject unknown keys and the reserved `goal-worker` agent, and require one role per agent. Calls still need `Aegis:Authorization:Grants` permissions (`agent.invoke`, `mcp.server.use`, `tool.invoke`); none are added.

Abstractions for substitution (each default registered with `TryAdd`): `IMcpServerRegistrationSource` (`StaticMcpServerRegistrationSource` from configuration), `IMcpTransport` (`McpHttpTransport`), `IMcpCredentialResolver` (`DelegateMcpCredentialResolver` over configuration; `McpHttpTransport` has a new constructor taking it) and `IAgentMcpToolGrantPolicy` (`StaticAgentMcpToolGrantPolicy`). `AgentFrameworkAgentFactory` takes an optional policy and uses it only when a caller passes no explicit mappings. Replacing the server (for example GitHub MCP with `AuthMode: Bearer` and a `CredentialReference`) is a configuration change; see the [README](../README.md#recommended-server-microsoft-learn-api-1023).

Tests (`McpLearnRegistrationTests.cs`, plus a grant-policy round trip in `AgentFrameworkMcpToolTests.cs`) load the shipped sample file, swap in a substitute authenticated server with fake transport and credential resolver by configuration and DI only, verify per-request credential resolution through the injected resolver, reject invalid grants, and confirm the shipped API configuration registers no server or grant. No MCP server was contacted.

The full serial suite passed 408 unit, 129 integration, 3 architecture and 21 sample tests with no build warnings, with the three standalone helpers skipped, against four fresh disposable databases on `LENOVOLEGION` that were removed afterwards.

### Opt-in live validation harness (API 1.0.24)

`tools/Aegis.LiveValidation` (console, in `Aegis.sln` under `tools`, `IsTestProject=false`) is the route for the live checks in priority items 4 and 6. It is never run by `dotnet test Aegis.sln`. Its [README](../tools/Aegis.LiveValidation/README.md) lists every `AEGIS_LIVE_*` variable. Behaviour:

- Configuration only from environment variables or user secrets (`Aegis-LiveValidation`); each unconfigured check is skipped with the variables it needs.
- One request per configured provider, built as a one-provider in-memory roster and registered through `AddAegisModelRoster`, so roster validation, credential references, Entra ID and the adapters are exercised exactly as in the API. No retry or fallback.
- `AEGIS_LIVE_MAX_OUTPUT_TOKENS` (1-64, default 16). To honour it on OpenAI-compatible routes, the roster gained an optional `MaxOutputTokens` and `MaxOutputTokensParameter` for those kinds (unchanged behaviour when unset).
- Output: `PASS`/`FAIL`/`SKIP`, outcome classification, fixed error code (or exception type), latency and model ID. Known secrets and bearer-like strings are redacted; responses are discarded and nothing is written to disk.
- OIDC: discovery over HTTPS with issuer match and signing keys, plus optional validation of `AEGIS_LIVE_OIDC_TOKEN` against issuer, audience, signature and lifetime, reporting only validity.

Locally, with nothing configured it skipped all nine checks and exited 0; an out-of-range output limit exited 2; a Foundry Local check pointed at a closed loopback port reported `Rejected`/`ProviderUnreachable` and exited 1. No live provider, Azure, AWS or identity endpoint was contacted.

The full serial suite passed 423 unit, 129 integration, 3 architecture and 21 sample tests with no build warnings, with the three standalone helpers skipped, against four fresh disposable databases on `LENOVOLEGION` that were removed afterwards; only those four test assemblies ran.

#### Credential-free live checks (API 1.0.27, 2026-12-24)

| Check | Outcome |
| --- | --- |
| Foundry Local 0.14.0 | `Completed` in 1,537 ms with cached `Phi-4-generic-cpu:2`. Both smaller OpenVINO NPU variants failed to load because a required ONNX Runtime execution-provider API was unavailable. The CPU model was unloaded after the check; the pre-existing daemon was left running. |
| Windows ML | `Completed` in 20,946 ms with cached `Phi-4-generic-cpu:2` (roster alias `local-onnx-chat`). The CPU package had a compatible template embedded in `tokenizer_config.json`; it was staged as `chat_template.jinja` alongside the existing model assets in a temporary directory. The cache was not changed and nothing was downloaded. |
| Microsoft Entra OIDC | Token-free discovery passed in 279 ms against the public Microsoft accounts tenant-specific v2.0 issuer, with an exact issuer match and non-empty signing keys. The first attempt returned `InvalidOperationException`; an isolated harness run passed without a code change. The `/common/v2.0` metadata uses an issuer template, not an exact issuer match. Token validation was not exercised. |

#### Local device acceleration (API 1.0.31, 2026-12-24)

LenovoLegion has a CPU, an NVIDIA GeForce RTX 5090 Laptop GPU, Intel Graphics and an Intel AI Boost NPU. The start-up inventory did not load models or register providers. The eight-token `--devices` check used only the existing Foundry Local 0.14.0 cache and the matching staged Windows ML model; no model or execution-provider downloads, cloud calls or OIDC requests were made.

| Runtime / cached model | Device and execution provider | Load and inference result |
| --- | --- | --- |
| Windows ML / `Phi-4-generic-cpu:2` | CPU / `CPUExecutionProvider` | Usable, 19,045 ms including load. The sample API also reported `Available` before probing, `Usable` after the explicit probe, and `Cpu` on a completed chat reply. |
| Windows ML / same model | GPU / `DmlExecutionProvider` | Registered; load failed in 1,915 ms. This graph assigns nodes to the CPU, and implicit CPU fallback is disabled for accelerator attempts so Aegis cannot present this as a verified GPU run. |
| Windows ML | NPU | The hardware is present but there was no NPU EP registered in the validation process. No inference was attempted. |
| Foundry Local / `Phi-4-generic-cpu:2` | CPU / `CPUExecutionProvider` | Usable, 18,747 ms including load. |
| Foundry Local / `Phi-4-reasoning-generic-cpu:1` | CPU / `CPUExecutionProvider` | Usable, 27,679 ms including load. |
| Foundry Local / `phi-4-mini-instruct-openvino-npu:3` | NPU / `OpenVINOExecutionProvider` | Load failed in 5 ms (HTTP 500). The daemon reported `NOT_IMPLEMENTED` for `OrtEpApi_ReleaseEpContextConfig_SinceV28`. |
| Foundry Local / `Phi-4-mini-reasoning-openvino-npu:3` | NPU / `OpenVINOExecutionProvider` | Load failed in 4 ms with the same runtime/EP incompatibility. |
| Foundry Local | GPU | No GPU variant was cached; no GPU load or inference was attempted. |

The local harness reported three usable combinations and three failures and exited 1 as expected. The two CPU variants were unloaded after the run. Native GPU/NPU inference remains unverified on this machine. Use a matching model graph and registered EP for Windows ML, or a cached device-specific variant for Foundry Local. Do not infer model compatibility from hardware presence or catalogue visibility alone.

Repeat Foundry Local run (API 1.0.32, 2026-12-24): `foundry cache list -o json` listed exactly four cached variants, none loaded. The harness was run with `AEGIS_LIVE_FOUNDRYLOCAL_ENDPOINT=http://127.0.0.1:58728/v1/chat/completions` and `AEGIS_LIVE_FOUNDRYLOCAL_DEVICE_MODELS` set to those four IDs, without `AEGIS_LIVE_WINML_MODEL_DIRECTORY` and without any EP registration switch. It printed the following output verbatim, with no generated text, and exited 1:

```text
Windows ML Cpu: registered=CPUExecutionProvider
Windows ML Gpu: registered=DmlExecutionProvider
Windows ML Npu: registered=none
FoundryLocal Phi-4-generic-cpu:2 Cpu: Usable ep=CPUExecutionProvider latencyMs=19184 reason=none
FoundryLocal Phi-4-generic-cpu:2 Gpu: Unavailable ep=unknown latencyMs=0 reason=FoundryLocalVariantNotAdvertised
FoundryLocal Phi-4-generic-cpu:2 Npu: Unavailable ep=unknown latencyMs=0 reason=FoundryLocalVariantNotAdvertised
FoundryLocal Phi-4-reasoning-generic-cpu:1 Cpu: Usable ep=CPUExecutionProvider latencyMs=29007 reason=none
FoundryLocal Phi-4-reasoning-generic-cpu:1 Gpu: Unavailable ep=unknown latencyMs=0 reason=FoundryLocalVariantNotAdvertised
FoundryLocal Phi-4-reasoning-generic-cpu:1 Npu: Unavailable ep=unknown latencyMs=0 reason=FoundryLocalVariantNotAdvertised
FoundryLocal phi-4-mini-instruct-openvino-npu:3 Cpu: Unavailable ep=unknown latencyMs=0 reason=FoundryLocalVariantNotAdvertised
FoundryLocal phi-4-mini-instruct-openvino-npu:3 Gpu: Unavailable ep=unknown latencyMs=0 reason=FoundryLocalVariantNotAdvertised
FoundryLocal phi-4-mini-instruct-openvino-npu:3 Npu: Failed ep=OpenVINOExecutionProvider latencyMs=6 reason=FoundryLocalLoadHttp500
FoundryLocal Phi-4-mini-reasoning-openvino-npu:3 Cpu: Unavailable ep=unknown latencyMs=0 reason=FoundryLocalVariantNotAdvertised
FoundryLocal Phi-4-mini-reasoning-openvino-npu:3 Gpu: Unavailable ep=unknown latencyMs=0 reason=FoundryLocalVariantNotAdvertised
FoundryLocal Phi-4-mini-reasoning-openvino-npu:3 Npu: Failed ep=OpenVINOExecutionProvider latencyMs=5 reason=FoundryLocalLoadHttp500
2 usable device/model combination(s), 2 failed.
```

`Unavailable`/`FoundryLocalVariantNotAdvertised` means that the configured variant is built for a different device, so the harness does not attempt it. A direct `GET /models/load/<id>` for each NPU variant returned HTTP 500 with `Error creating execution provider: [ONNXRuntimeError] : 9 : NOT_IMPLEMENTED : Experimental function OrtEpApi_ReleaseEpContextConfig_SinceV28 is not available in this build`. This shows that the cached OpenVINO NPU plug-in EP requires a newer ONNX Runtime than the one bundled with Foundry Local 0.14.0. It is a runtime incompatibility, not missing hardware. Both CPU variants were then unloaded with `foundry model unload`, and `/models/loaded` returned `[]`. No model or EP was downloaded.

### Deployment artefacts and failure-testing runbook (API 1.0.25)

[`deploy/`](../deploy/README.md) contains placeholder-only templates for the chosen targets; none has been deployed. Each keeps `Aegis__GoalWorker__Enabled=false`, holds no secret and does not choose an outbox sink.

| Target | Artefact | Notes |
| --- | --- | --- |
| Windows Server | `deploy/windows-server/install-service.ps1` | Self-contained publish as a service under `NT SERVICE\AegisApi`; non-secret settings in the service `Environment` value; Key Vault through the machine identity. |
| Azure Windows VM | `deploy/bicep/vm.bicep` | Windows Server 2025, user-assigned identity, Trusted Launch; optional run command invoking the installer. |
| AKS Windows node pool | `deploy/aks/aegis-api.yaml`, `aegis-migrate-job.yaml` | `Windows2025` nodes, workload identity, pod IP advertised, readiness `/health/ready`, liveness `/health/live`, disruption budget, migration job. |
| App Service (Windows) | `deploy/bicep/appservice.bicep` | Virtual network integration, `vnetPrivatePortsCount` 2, `Orleans__Endpoints__UseAppServicePrivateNetwork=true`, Key Vault through the identity. Code or ltsc2022 self-contained container. |
| ACI (Windows) | `deploy/bicep/aci.bicep`, `aci.bicepparam` | ltsc2019 self-contained image; gateway port 11112 (20000-30000 reserved); secrets as secure values from Key Vault at deployment, because Windows container groups in a virtual network cannot obtain managed identity tokens. |

Findings that constrain these targets: .NET 11 Windows images are published only for ltsc2025; App Service rejects Windows Server 2025 base images; ACI documents Windows Server 2019 only. App Service and ACI images therefore rely on a self-contained publish whose .NET 11 support on those Windows versions is **unverified**.

Host changes, all opt-in with unchanged behaviour when unset: `DeploymentHosting.AddOptionalKeyVault` (`Aegis:KeyVault:Uri`, strictly `https://<name>.vault.azure.net/`, optional `Aegis:KeyVault:ManagedIdentityClientId`; secrets load once at start-up) and `DeploymentHosting.ResolveSiloEndpoints` (`Orleans:Endpoints:*`, including App Service's `WEBSITE_PRIVATE_IP`/`WEBSITE_PRIVATE_PORTS`). `Microsoft.Data.SqlClient.Extensions.Azure` 8.0.0 is referenced for password-less `Authentication=Active Directory ...` connection strings; this has not been exercised against Azure SQL.

Local validation: `az bicep build` passed for all three templates and `az bicep build-params` for the ACI parameters file, with no linter warnings. `kubectl apply --dry-run=client` could not run without a reachable cluster (API discovery), so the manifests were only parsed structurally. `docker build` was not run because no Windows container engine was available. The installer parses but was not executed. `DeploymentHostingTests` covers the settings and checks every artefact for a closed goal worker gate and the absence of passwords or account keys.

[`docs/FAILURE-TESTING-RUNBOOK.md`](FAILURE-TESTING-RUNBOOK.md) describes network partition, SQL failover, silo kill and larger-cluster tests per target, how to induce each, what to observe (`OrleansMembershipTable`, `ProviderExecutions`, audit, health endpoints) and the ledger outcomes that must hold: `Dispatching` becomes `Uncertain` without resend, `Completed` is recovered only by a matching digest, `Rejected` is retried only for proven non-delivery, and only an operator's `ConfirmedNotExecuted` permits a fresh submission.

The full serial suite passed 423 unit, 138 integration, 3 architecture and 21 sample tests with no build warnings, with the three standalone helpers skipped, against four fresh disposable databases on `LENOVOLEGION` that were removed afterwards.

### Shared conversation history

Enablement: when both `ConnectionStrings:ExecutionGraph` (Orleans) and the `Aegis:ConversationHistory` key section are configured, `Program.cs` validates the keys at startup and registers `GrainConversationHistoryStore`. `RoleRoutedModelExecutor` then shares one provider-neutral history per tenant and conversation across every roster route: local OpenAI-compatible, Foundry and Bedrock. Prior turns may come from any provider or model. Without either setting, role-routed executions remain single-turn exactly as before.

Storage: `ConversationHistoryGrain` (`Aegis.Orleans\ConversationHistoryGrain.cs`) is keyed by tenant and conversation through `RuntimeGrainKey`. It persists as the `conversationHistory` state in the existing `AegisRuntime` Orleans grain storage, so no SQL migration is needed. The first recorded exchange binds the conversation to its execution; another execution or tenant is rejected. Each turn records role, text, classification, provider and model, the logical and successful-attempt operation IDs, its sequence and a UTC timestamp.

Every read and write goes through `IRuntimeOperationAuthorizer` for the `Conversation` entity. Tenant and execution are taken from the trusted execution scope, never from headers. A host that uses `GovernedRuntimeOperationAuthorizer` must put the current execution scope ticket in the Orleans `RequestContext` before calling the executor, as `GoalWorkDispatcher` does for its grains.

Encryption:
- Each turn's text is encrypted separately with the shared AES-GCM key ring in an `AEGIS-CONVERSATION-HISTORY-V1:` envelope.
- Metadata is stored in clear but authenticated as associated data. This binds tenant, conversation, execution, turn ID, sequence, role, classification, provider, model, operation IDs and timestamp.
- Moving a turn to another conversation or execution, reordering it, changing its role or lowering its classification makes the whole load fail closed. No partial history is sent.
- Rotation works as for agent sessions. Configure a new active key and move the old one to `PreviousKeys`, which only decrypt. Use the [offline maintenance command](../README.md#encryption-key-lifecycle) to re-encrypt retained turns without changing history versions, provenance or classification.
- Audit and logs carry only hashes, counts, versions, classifications and identifiers, never turn text.

Classification (fail closed):
- The executor loads history once, before route selection. It raises the routing classification to the highest of:
  - the request classification;
  - the scope ceiling, when context is requested;
  - the conversation's stored high-water mark;
  - every retained turn.
- An unknown or missing history classification is `Restricted`.
- The high-water mark never decreases and covers turns that were evicted or would be trimmed. Once a conversation has held `Confidential` content, routes below `Confidential` are skipped for the rest of that conversation, even if their allowance would send none of it.
- History is never filtered or redacted per model.
- The user turn is recorded at the request classification. The assistant turn is recorded at the effective routing classification, because the answer may draw on history and projected context.

Allowance: `HistoryBudgetCharacters`, set per roster model, is the maximum number of UTF-16 characters of prior turn text sent to that model.
- The unit is characters, not tokens, because Aegis has no tokeniser for every provider. Choose a value that leaves room within the model's context window.
- The default is 16,384, the permitted range is 0-1,048,576, and `0` sends no prior turns.
- The allowance excludes instructions, the current input, Data Context and the notice.
- After route selection, each attempted route receives the most recent whole exchanges (a user turn and its answer) that fit. The oldest are dropped first and a turn is never split. Selection stops at the first exchange that does not fit, so older exchanges are never skipped into the gap.
- Whenever earlier turns are left out, by the allowance or by retention, the adapter adds a fixed omission notice to the system instructions.

Native mapping:
- **OpenAI-compatible (local and Foundry):** a system message, then alternating `user`/`assistant` messages. Consecutive same-role turns are joined with a blank line, and a trailing user turn is merged into the current user message.
- **Bedrock Converse:** system blocks (the instructions, then any notice), then messages that strictly alternate and begin with `user`. Consecutive same-role turns become separate text blocks of one message, and trailing user history becomes the first blocks of the current user message.
- **Anthropic Messages:** the same alternation and block structure as Bedrock, with the instructions and any notice joined into the top-level `system` string. Empty history parts are omitted because Anthropic text blocks must not be empty.
- Data Context metadata is attached only to the current user message, marked untrusted as before, and is never stored in history.

Recording:
- The user (input) and assistant (output) turns are appended once, only after the final route returns `Completed`, with the selected provider/model and the successful attempt's operation ID.
- Fallback attempts reuse the one loaded history and record nothing.
- After an uncertain, failed or cancelled outcome, or when no route is eligible, **neither** turn is recorded. Absence from history is not evidence that the provider did not run.
- The append is idempotent on the logical operation ID: identical content returns `AlreadyRecorded` and different content returns `OperationConflict`.
- The append is also guarded by the loaded version: a concurrent append returns `VersionConflict`.
- A conflict or store failure does not discard the completed response. It is returned in `RoleRoutedExecutionResult.History.AppendOutcome` and audited, and that exchange is simply absent from history. The executor does not retry the append.

Retention: the grain keeps at most 1,000 turns and 8,388,608 characters per conversation and evicts the oldest whole exchanges; the newest is always kept. Evicted turns are reported and count as omitted. The operation ledger keeps the last 4,096 operation IDs; older retries are still stopped by the version guard.

Audit events:
- `ConversationHistoryLoaded` records the version, retained and evicted counts, and the history, request and effective classifications.
- `ProviderExecution` gains `historyTurnCount`, `historyOmittedTurnCount` and `historySha256`; included history also contributes to its input hash, which is unchanged when no history is sent.
- `ConversationHistoryAppendOutcome` records the executor's result, with the exchange SHA-256 when known.
- The grain's own `ConversationHistoryAppend` records `Started`, `Completed` and `Failed`.

Limits:
- Agent Framework session state (`ConversationGrain`, `Aegis:AgentSessions`) remains separate compatibility storage. It is not imported into, migrated to or derived from the neutral history.
- There is no summarisation.
- The goal worker is not wired to role routing or history, and its host gate is unchanged.
- A conversation is bound to one execution.
- There is no age-based retention or erasure tooling.
- Character allowances only approximate token limits.

## Build, migrations and validation

AEGIS targets Windows. `Aegis.sln` includes the ASP.NET Core, Blazor and WPF samples and their offline smoke tests. See the [samples guide](../samples/README.md) for role routing, shared history and provider configuration. Only the sample API uses provider credentials; the clients use its loopback API. The sample does not enable the production goal worker.

The API and sample hosts support the opt-in `WindowsMl` roster kind, using ONNX Runtime GenAI in-process with trusted local model assets and no endpoint or credentials. Model entries can prefer NPU, GPU and CPU in order and default to CPU. A device-specific model load failure permits fallback only before generation. The default sample remains offline echo. Foundry Local uses a separate loopback HTTP profile and explicit device variant IDs. See the [Windows ML setup](../samples/README.md#windows-ml-on-device-setup) for model and template requirements and [local validation](../tools/Aegis.LiveValidation/README.md#local-device-checks) for the independent inference probe.

Install a compatible .NET 11 SDK and access the repository on the new computer. From the repository root:

```powershell
git fetch origin
git switch shirazadam-dotnet-11-solution-scaffold
dotnet test Aegis.sln
```

SQL-specific tests skip when their connection environment variables are unset. For full SQL validation, create four fresh, uniquely named disposable databases and set the four SQL test variables above in the test process only. Do not reuse a database across groups: the workers claim from the whole queue. The test identity needs permissions to apply migrations and create temporary triggers. After restore, run `dotnet test Aegis.sln --no-restore -m:1`; afterwards, drop only the databases created for that run. To run just the SQL end-to-end cases, add `--filter FullyQualifiedName~SqlServerGoalEndToEndTests`; the multi-silo cases need a prior build because they start `dotnet test --no-build` for their child silo. Do not set the process-restart or `AEGIS_GOAL_SILO_HELPER_*` helper environment variables manually; their parent tests manage those themselves.

For an explicitly selected SQL database, set `ConnectionStrings__ExecutionGraph` securely, then apply migrations `001`-`016`:

```powershell
dotnet run --project Aegis.Api\Aegis.Api.csproj -- --migrate-execution-graph
```

The SQL scripts require SQL Server 2016 or later. Migration, maintenance and runtime identities have different permissions; see the README's SQL operations section. Back up and restore the whole database consistently, including graph, audit, outbox, queue, response, Orleans, retired-key records, data catalogue and migration-history tables, and separately protect the encryption keys. Follow the [backup and restore runbook](BACKUP-RESTORE-RUNBOOK.md); a local rehearsal passed, but each target deployment's restore procedure must still be tested. SQL row-level security, automated closure repair and migration rollback tooling are not implemented.

On 17 December 2026, the full suite ran against three fresh disposable databases on SQL Server 2025 Developer Edition (17.0.1165.4): **76 unit, 38 integration and 3 architecture tests passed**, including all 15 SQL integration cases. Two process-restart helper cases were skipped as standalone tests; their parent tests invoked them. This verifies the tested migrations, storage, leases and recovery scenarios, not a SQL-backed end-to-end goal execution, real broker delivery, live OIDC or a live model provider.

After adding the goal end-to-end suite, `dotnet test Aegis.sln --no-restore -m:1` passed **76 unit, 52 integration and 3 architecture tests** against four fresh disposable databases on the same SQL Server version. This includes all four new end-to-end cases. The same two standalone helpers were skipped.

After adding the model roster and role routing, the same serial command passed **119 unit, 55 integration and 3 architecture tests** against four fresh disposable databases on the same SQL Server version (the same two standalone helpers skipped). The new tests use in-process HTTP handlers only; no live model endpoint or credential was used.

After adding shared conversation history (API 1.0.5), the same serial command passed **161 unit, 65 integration and 3 architecture tests** against four fresh disposable databases on SQL Server 2025 Developer Edition (17.0.1165.4), with the same two standalone helpers skipped. The history tests use fake stores, in-process HTTP and Bedrock SDK handlers and an in-process Orleans test cluster only; no live model, AWS or Azure endpoint was called.

For provider recovery (API 1.0.6), `dotnet test Aegis.sln --no-restore -m:1` passed **174 unit, 72 integration and 3 architecture tests** with no failures. The same two standalone restart helpers were skipped. All four SQL groups used separate new databases on SQL Server 17.0.1165.4, removed after the run. The new cases exercise concurrent claims, expired tokens, legacy audit evidence, clear rejection, unsupported and mismatched retrieval, simulated interruption during dispatch and before goal completion, and provider, model and agent terminal audit failures. Providers were local fakes or in-process HTTP handlers only.

For provider operator resolution and retention (API 1.0.7, migration 012), the same command passed **174 unit, 75 integration and 3 architecture tests**, with two standalone restart helpers skipped. Four fresh local databases were created and removed. New cases cover authenticated routes and explicit grants, tenant scoping, active lease rejection, concurrent identical decisions, conflicting decisions, audit evidence and replay fencing after pruning.

For offline key lifecycle (API 1.0.8, migration 013), the same command passed **174 unit, 76 integration and 3 architecture tests**, with two standalone restart helpers skipped. The SQL-backed test checks usage and retirement refusal before migration, the live-host fence, resumable batch processing, legacy session encryption, idempotency, and reading migrated responses, agent sessions and history. Use the README runbook and the dedicated `AegisKeyMaintainer` SQL role; retire keys only after stopping all writers and verifying that backups still have access to their keys.

For outbox operating policies (API 1.0.9, migration 014), the same command passed **174 unit, 78 integration and 3 architecture tests**, with two standalone restart helpers skipped. New controlled cases cover capped delay, failure and expiry dead letters, stale-token fencing, allowlist enforcement, same-ID requeue and acknowledged-row retention. Requeue and retention audit streams are keyed by tenant and `OutboxId`. No external sink or broker was configured.

For operational monitoring (API 1.0.10, no new migration), the same command passed **174 unit, 79 integration and 3 architecture tests**, with two standalone restart helpers skipped. The SQL-backed test verifies liveness and readiness, readiness failure on a mismatched migration catalogue, recovery after restoring migration metadata, local Orleans participation, allowlisted outbox gauges, and a goal submission activity with fixed tags. Configure read access to `dbo.AegisSchemaMigrations` and keep exporters and SQL sampling opt-in. The controlled suite does not establish production readiness.

For the durable Data Context catalogue (API 1.0.11, migration 015), the same command passed **184 unit, 90 integration and 3 architecture tests**, with two standalone restart helpers skipped. Four fresh local databases on SQL Server 17.0.1165.4 were created and removed. New cases cover trusted write attribution, audited source denial, scope impersonation, alias and bounded-text validation, canonical digests, connector fail-closed codes without connection text, startup validation of catalogue configuration, versioned and idempotent SQL writes, identity and version conflicts, tenant isolation, paging, audit replay, and governed SQL Server discovery of a temporary probe schema. That discovery stored no probe row value or server name, withheld `Unknown`-classified metadata from context and released it after an operator-chosen classification. No external or cloud source was contacted.

For governed remote MCP transport and graph provenance (API 1.0.12, no new migration), the same command passed **304 unit, 103 integration and 3 architecture tests**, with two standalone restart helpers skipped. Four fresh local databases on SQL Server 17.0.1165.4 were created and removed. New cases use an in-process fake MCP transport, stub HTTP handlers and a fake DNS resolver behind the real hardened `SocketsHttpHandler`. They cover:

- denial of the agent, server or tool and an unauthenticated scope before any transport call;
- delegated-scope narrowing;
- tenant and execution isolation of provenance;
- `ToolInvocation`, `GovernedBy`, `Invoked` and `GeneratedBy` provenance with request/response digests and no payload in audit or graph;
- schema rejection before sending, unsupported schemas at registration and oversized arguments;
- untrusted output projection, malformed, unexpected and server-initiated responses, and JSON-RPC errors;
- legacy per-call sessions and protocol mismatch, and `x-mcp-header` encoding;
- graph failure before dispatch and provenance failure after it;
- endpoint, IP and DNS-rebinding denial, redirect rejection, per-request credentials and credential injection;
- SSE parsing, size, type, status and timeout handling;
- startup validation of remote server configuration.

No live MCP server, endpoint or credential was used. A local backup/restore rehearsal was evaluated but not run: it needs server-level `BACKUP`/`RESTORE` permissions and writes backup files to the server's file system. It would also not prove a target deployment's procedure, so restore testing remains with the target environment. A local rehearsal was later added and passed; see [Backup and restore rehearsal](#backup-and-restore-rehearsal-api-1033-to-1035).

For multi-silo termination recovery (API 1.0.13, no new migration), the same command passed **304 unit, 107 integration and 3 architecture tests** with no build warnings. Three standalone helpers were skipped: the two restart helpers and the silo helper, which the multi-silo tests start in a child process. Four fresh local databases on SQL Server 17.0.1165.4 were created and removed. The four new integration cases are the three [multi-silo tests](../README.md#multi-silo-termination-tests) and `ConcurrentAuditWritesForDifferentExecutionsDoNotDeadlock`. Before the full run, the three multi-silo tests also passed three consecutive targeted runs after the audit fix. Providers were fake `IExecutionProvider`/`IProviderOperationReconciler` implementations or in-process HTTP handlers only.

For opt-in MCP tool-definition drift checks (API 1.0.14, no new migration), the same command passed **340 unit, 108 integration and 3 architecture tests** with no build warnings; the same three standalone helpers were skipped. Four fresh local databases on SQL Server 17.0.1165.4 were created and removed. The new cases use an in-process fake MCP transport. They cover a paginated, reordered but equal schema that is accepted; missing, duplicate (on one page and across pages), case-ambiguous, relaxed and extended definitions; malformed lists, cursors and envelopes; JSON-RPC errors without remote text; page, tool-count and deadline limits; caller cancellation; transport failures; legacy sessions; no `tools/list` when the option is off; and no remote request for unauthorised calls or rejected arguments. Every refusal is a definite `Failed` outcome, audited and recorded as `Evidence`, with no `tools/call` sent. No live MCP server was used.

For the opt-in Agent Framework MCP tool adapter (API 1.0.15, no new migration), the same command passed **340 unit, 113 integration and 3 architecture tests** with no build warnings; the same three standalone helpers were skipped. Four fresh local databases on SQL Server 17.0.1165.4 were created and removed. The five new cases in `AgentFrameworkMcpToolTests.cs` run real `ChatClientAgent` function invocation against a scripted chat client, in-process MCP servers, a fake remote transport and the in-process Orleans test cluster. They cover:

- a round trip in which the MCP call reaches the tool only through the registry, with no function-name tool decision, while a local tool keeps middleware governance;
- trusted tenant, execution, subject and agent in the tool context, and graph provenance with audit digests but no payload;
- cross-tenant isolation;
- denial of an ungranted tool, an unknown function and model-supplied identity or endpoint arguments, all before dispatch;
- delegated-scope narrowing and refusal of a scope that changes mid-run;
- remote drift rejection through the adapter, result-size omission, no replay after an uncertain outcome and the per-invocation call limit;
- mapping validation, collisions and the missing-registry failure.

No live MCP server or model provider was used.

### Governed catalogue discovery (API 1.0.16)

Migration `016_DataDiscoveryRuns` adds source-bound run and lease state, sightings and stale watermarks. The host can explicitly start, execute, cancel or inspect stale assets through `IGovernedDataDiscovery` with a trusted scope and both source-scoped `data.discover` and `data.discovery.manage` grants and policy rules. There are no routes, timers, background discovery or configured sources. See the [README](../README.md#governed-discovery-runs) for permissions, run limits, retry behaviour and secret references. Only an authoritative full snapshot can stale unseen assets or reactivate stale ones. The built-in SQL connector reports sightings without claiming authority; an incomplete, failed or cancelled run cannot infer absence. Catalogue metadata and source data are never deleted by the lifecycle. Before onboarding an authoritative connector, establish and test snapshot consistency, stable source identity, complete visibility and coverage in the target environment.

The full serial suite passed 340 unit, 116 integration and 3 architecture tests, with the three standalone helpers skipped. Four fresh disposable databases on `LENOVOLEGION` were used and removed. The discovery cases cover run idempotency, tenant and source boundaries, lease fencing and retry, cancellation, stale paging and reactivation, metadata-only SQL discovery, and rollback when the completion audit cannot be written.

### Backup and restore rehearsal (API 1.0.33 to 1.0.35)

The [backup and restore runbook](BACKUP-RESTORE-RUNBOOK.md) covers Azure SQL PITR and geo-restore, SQL Server on Windows Server or Azure VMs, the checks to run after a restore, key and Key Vault dependencies, why restored in-flight work stays `Uncertain` and the outbox duplication risk. `tools/backup-restore-rehearsal.ps1` runs the opt-in `SqlServerBackupRestoreRehearsalTests` (category `BackupRestoreRehearsal`, skipped unless `AEGIS_BACKUP_REHEARSAL_SQLSERVER_CONNECTION_STRING` is set). It creates its own uniquely named databases, seeds state through AEGIS code, takes a chain-base full backup plus `COPY_ONLY` full and log backups `WITH CHECKSUM` around a marked transaction, restores to the end of the log and to the mark, verifies, and then drops only its own databases, their `msdb` history and its backup folder.

On 26 December 2026 the rehearsal **passed** on `LENOVOLEGION` (SQL Server 2025 Developer Edition 17.0.1165.4, Windows authentication), three consecutive times (19.3 to 19.6 s each including test start-up). The recorded run (`5b1cce06…`, 18.0 s inside the test):

| Phase or check | Time | Result |
| --- | --- | --- |
| Create database and apply migrations 001 to 016 | 277 ms | Done |
| Seed through AEGIS code (includes a deliberate 12 s wait for real lease expiry) | 13,053 ms | Done |
| Chain-base full, `COPY_ONLY` full (7,659,520 bytes), mark, last change, `COPY_ONLY` log (245,760 bytes) | 58, 52, 65, 10, 27 ms | Done |
| `backup.verifyonly` (`RESTORE VERIFYONLY ... WITH CHECKSUM`, both files) | 33 ms | Pass |
| `restore.full-and-log` | 299 ms | Pass |
| `restore.point-in-time-to-mark` (`STOPATMARK`) | 311 ms | Pass |
| `restore.checkdb` (both restored databases) | 260 ms | Pass |
| `schema.identical-and-migrations-current` (objects, columns, indexes, constraints, modules, permissions, roles; 16 migrations) | 243 ms | Pass |
| `data.rows-and-hashes-identical` (23 tables, 228 rows, per-table order-independent SHA-256) | 47 ms | Pass |
| `audit.chain-verifies` (10 execution chains, 44 events; IDs, sequences and hashes identical) | 27 ms | Pass |
| `encryption.responses-and-key-metadata` (response decrypts with the rotated key only; retirement record restored) | 12 ms | Pass |
| `encryption.history-and-session-decrypt` (2 history turns and an agent session, same key IDs, same Orleans service ID) | 130 ms | Pass |
| `catalogue.assets-runs-and-stale-state` (active, lineage and stale assets; 3 discovery runs) | 33 ms | Pass |
| `recovery.queue-after-restore` (pending and late work claimed once each; `ReconciliationPending` lookup-only; live `Dispatching` and `Uncertain` untouched) | 2,614 ms | Pass |
| `recovery.restored-dispatch-becomes-uncertain` (after the restored lease expires: `Uncertain`, `LeaseExpiredAfterDispatchStart`, no provider claim, pre-restore token fenced) | 13 ms | Pass |
| `outbox.published-not-republished-pending-once` (acknowledged rows not republished, pending row once, dead letter kept, in-flight row redelivered with the same `OutboxId`) | 29 ms | Pass |
| `point-in-time.earlier-state` (matches the fingerprint taken at the mark; later goal absent; later acknowledgement not applied) | 67 ms | Pass |
| `cleanup.databases-dropped-and-backups-deleted` (3 databases, `msdb` history, backup folder) | 94 ms | Pass |

Afterwards no `AegisRehearsal_*` database, `msdb` backup history or `%TEMP%\aegis-rehearsal-*` folder remained. The only lease manipulation after restore simulates the restored ten-minute goal and outbox leases elapsing; seeding used real expiry.

Findings:

- **Defect fixed (API 1.0.33):** the first rehearsal run failed in `SqlServerGraphOutboxStore.ClaimAsync` with "You can only specify the READPAST lock in the READ COMMITTED or REPEATABLE READ isolation levels" after a goal submission in the same process. SQL Server kept the `SERIALIZABLE` level of an earlier committed transaction on the pooled session, and the claim batch runs without an explicit transaction. In a host with outbox delivery enabled this would have failed claims after goal submission or graph writes. The claim batch now sets `READ COMMITTED`; `ClaimIgnoresASerialisableIsolationLevelLeftOnAPooledConnection` covers it. Other statements that run outside an explicit transaction on the same pool may also inherit `SERIALIZABLE` (more locking, not errors); the goal queue claim already uses an explicit `READ COMMITTED` transaction.
- A brand-new database has no log chain and a `COPY_ONLY` full backup cannot start one, so the rehearsal takes one ordinary full backup of its own disposable database first.
- Restored `Dispatching` work is not redelivered; it becomes `Uncertain` by the existing expiry rule. A restore to an earlier point cannot know about work dispatched after that point, so `Pending` or `Leased` rows in the lost window could be dispatched again. The runbook requires a tail-log or latest recovery point and an operator review of that window before workers start; there is no automated restore fence.

Full serial suite (`dotnet test Aegis.sln --no-restore -m:1`) after each change: 427 unit, 139 integration, 3 architecture and 21 sample tests passed, with the three standalone helpers and (when its variable is unset) the rehearsal skipped, against four fresh disposable databases on `LENOVOLEGION` that were removed afterwards.

## Continue in priority order

1. Keep all four SQL integration groups running against isolated disposable SQL Server databases as changes land. Leave the production worker gate in place; passing controlled end-to-end tests does not establish production readiness.
2. Before enabling production dispatch, validate any actual adapter's scoped retrieval, retention window and idempotency guarantees, and exercise failure in the target deployment using the [failure-testing runbook](FAILURE-TESTING-RUNBOOK.md) and the [deployment artefacts](../deploy/README.md) (API 1.0.25): network partition, SQL failover, silo kill and larger clusters on each target. Single-machine abrupt termination and two-silo recovery have controlled coverage (API 1.0.13); the deployment artefacts are untested, the Dockerfiles have not been built, and .NET 11 support for the App Service and ACI base images and password-less SQL authentication must be verified on first deployment. The controlled suite does not establish external provider idempotency.
3. Delegated Data Context authorisation uses explicitly narrowed scopes and has local coverage for field exclusion, provenance, cross-tenant/subject denial and audit failure. The goal worker does not request context; keep broader ambient/root-scope authorisation prohibited.
4. Public Microsoft Entra OIDC discovery, Foundry Local and Windows ML passed using the [live validation harness](../tools/Aegis.LiveValidation/README.md). Validate OIDC with a token for the intended issuer and audience and exercise authorised hosted model endpoints only when credentials and permissions are available. Confirm logging and redaction without committing secrets or inventing model capability facts.
5. Choose and verify a concrete outbox sink and deduplication policy (still undecided; the deployment artefacts deliberately leave it unset); a local SQL Server backup and restore rehearsal passed (API 1.0.34, [results](#backup-and-restore-rehearsal-api-1033-to-1035), [runbook](BACKUP-RESTORE-RUNBOOK.md)); still rehearse PITR or geo-restore (Azure SQL) or the VM backup chain in a target deployment with its Key Vault and identities, decide how to review work dispatched after a recovery point (no automated restore fence exists), and set up monitoring and alerting there. Keep catalogue discovery manual; formal retention and additional source connectors remain separate decisions. Choose and register any remote MCP server only after its endpoint, credential store and tool schemas are agreed and validated. The opt-in Microsoft Learn sample pins were refreshed from live `tools/list` in API 1.0.26; keep verification enabled and recheck the pins if drift is reported. Decide which agents, if any, receive MCP tool mappings and grants, and whether to link MCP invocations to agent graph nodes. Keep MCP off the goal worker until its gate is lifted.
6. Model providers: Entra ID authentication for Foundry and Azure OpenAI (API 1.0.20), the native Anthropic Messages adapter (API 1.0.21) and the opt-in stored-completion recovery lookup (API 1.0.22) are implemented but have not been exercised against live endpoints; validate them with least-privilege credentials, including stored-completion retention, visibility and filter behaviour before relying on the lookup. Bedrock Converse and Anthropic Messages remain operator-resolved because neither offers a scoped lookup. Wire role routing into the goal worker only once its gate is lifted.
