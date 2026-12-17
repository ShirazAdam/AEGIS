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
| Execution graph | `Aegis.ExecutionGraph` has storage-neutral graph contracts, node and relationship types, traversal and decision tracing. `Aegis.Persistence` implements an append-only tenant-scoped SQL Server graph, dependency closure, graph audit and transactional graph outbox. A transport-neutral publisher, SQL lease store and opt-in polling worker exist; no sink, broker or retention policy is configured. Neo4j, Cosmos Graph and Neptune are future providers, not implemented. |
| Governance and identity | Trusted tenant/subject resolution, scoped grants, constrained agent delegation, static explicit-allow policy with deny precedence, governed executors and mandatory audit are implemented. The API has configurable JWT bearer validation and configuration-based grants; it supplies no grants or identity provider by default. Callers must not use tenant or subject headers as identity. |
| Audit and replay | SQL and in-memory audit stores, SQL per-execution hash chains, graph policy evidence and replay of recorded events exist. Replay reports integrity and incomplete operations; it does not rerun effects or reconstruct all unrecorded actions. Audit and graph changes are not universally one transaction. |
| Orleans | Grain foundations cover goals, tasks, conversations, planning, domain/SME metadata, validation, graph, catalogue, policy and audit; SQL storage, clustering and reminders have migrations. Reminders mark tasks ready, not execute models. Grain state is a projection; cross-store operations are not atomic. Agent-session JSON is AES-GCM protected in new and rewritten conversation state; public grain reads remain plaintext-facing and audit hashes remain over plaintext. Existing JSON snapshots are read as legacy plaintext and are encrypted on the next successful conversation-state write. Untouched historical conversations can therefore still contain plaintext until written or explicitly migrated. |
| Agent Framework and providers | Governed Agent Framework wrappers and a single-turn provider-backed bridge exist. `OpenAiCompatibleProvider` is configurable, requires an explicitly supplied endpoint, model IDs and API key, and has a controlled HTTP test transport. It is not proof of a live provider connection. Model audit records hashes and outcome rather than raw prompts and responses; uncertain outcomes are not automatically retried. |
| Model routing | Operator-supplied capability profiles, eligibility filtering, model authorisation, deterministic ranking and audited selection/no-selection exist. GPT-5, Claude, Gemini, Llama and Phi are family labels only: there are no built-in prices, quality benchmarks, availability facts or connected vendor adapters. |
| Data Context | Source, asset, field, classification and lineage contracts; an in-memory catalogue; governed discovery and metadata projection exist. Projection filters by asset/field authorisation and classification, retains provenance and reports omissions. There are no actual source connectors, durable metadata catalogue, source-row retrieval or source credential flows. |
| MCP | A governed local registry, discovery, server/tool authorisation and audit contracts exist. No remote MCP transport, server authentication, remote discovery or Agent Framework MCP adapter is wired. MCP tool calls are not yet represented as graph tool-invocation provenance. |
| Observability | Audit instrumentation exposes an activity source and meter. No OpenTelemetry SDK/exporter is configured by the solution. |

### Guarded goal path

The intended path is authenticated submission -> trusted tenant/subject scope and explicit policy -> SQL goal/task graph records, audit and work queue -> leased Orleans-backed dispatch -> governed local `goal.metrics` tool -> governed model reasoning -> encrypted result -> authorised, audited retrieval. Current code includes:

- `GoalSubmissionEndpoints` defines opt-in `POST /api/goals` and `GET /api/goals/{executionId}/response`. POST requires one GUID `Idempotency-Key`. Accepted work is queued, **not** evidence of execution.
- Goal text is stored in the graph; protect the database, backups and access accordingly. The encrypted response design does not encrypt that goal text.
- `SqlServerGoalWorkStore` implements transactional submission, leases and fencing, bounded pre-dispatch retry/backoff, audit writes and encrypted completion. Submission validates that the supplied SHA-256 digest matches the UTF-8 goal text before opening SQL. Expired post-dispatch work becomes `Uncertain`, not automatically re-executed.
- `SqlServerGoalEndToEndTests` starts the API with its SQL-backed Orleans silo and uses locally signed JWTs and an in-process HTTP handler for the OpenAI-compatible adapter. It verifies the SQL queue, durable dispatch-grain state, governed `goal.metrics` output reaching Microsoft Agent Framework reasoning, encrypted responses and authorised retrieval. It also checks idempotent submission, cross-tenant and cross-subject denial, audit failures, key rotation, pre-dispatch recovery after a silo restart, and stale or duplicate dispatch fencing. Expired in-flight work is not replayed after restart. The tests restart the host cleanly and set SQL lease timestamps to simulate expiry; they do not simulate abrupt process or network loss, or prove exactly-once execution at an external provider.
- The test host registers and starts `GoalWorkDispatcher` explicitly. Provider calls remain outside grain turns. `Aegis:GoalWorker:Enabled=true` still intentionally throws in `Program.cs`; the production host does not start the worker.
- AES-GCM response encryption binds tenant, execution and work IDs as associated data. Retrieval requires the exact tenant, execution and subject, policy approval and audit; a digest is checked after decryption. Protection always uses the configured active key; configured previous keys are decryption-only. For rotation, configure the new active key and add each retained former key to `PreviousKeys`. Retain every key needed by stored responses securely: removing a previous key makes responses encrypted with it unreadable. Key retirement and rotation lifecycle automation are not implemented.
- Orleans agent-session encryption binds tenant, conversation, execution, agent ID and session version as associated data. The storage envelope is versioned and uses the same shared AES-GCM key-ring primitive; active keys encrypt, while configured previous keys only decrypt. Legacy JSON remains readable and is encrypted on the next successful conversation turn or session write, including other legacy sessions in that conversation. This lazy migration avoids dropping existing state, but it does not immediately encrypt inactive historical conversations; use an explicit, backed-up migration before claiming complete at-rest coverage. Missing/invalid keys, unknown key IDs, malformed envelopes, scope mismatches and tampering fail closed. Keep the active and retained previous keys secure and available to every silo that reads the corresponding state.
- The graph outbox publisher claims one tenant's message with a SQL lease and fencing token, calls a host-provided sink, and acknowledges only after acceptance. The API has an opt-in polling worker configured with explicit tenant IDs, a bounded lease, poll interval and retry delay. Sink failures are logged and scheduled for retry; expired claims are reclaimable. Delivery is at least once: acceptance followed by a crash, cancellation or lost lease can cause duplicates. Sinks/consumers must durably deduplicate by `OutboxId`. No broker, sink, dead-letter policy or retention is configured; the host must explicitly provide and operate them. SQL delivery and recovery require verification against an isolated database before use.
- The single-turn reasoning bridge supports governed Data Context for non-delegated and delegated provider executions. For delegated calls, it passes an explicit agent scope containing only the requested assets' existing data permissions and boundaries, and preserves the parent's classification ceiling. Scope-aware providers and authorisers are required; missing or mismatched scope is rejected, with no ambient/root-scope fallback. The goal worker does not request context. No streaming or provider-hosted tool bypass is enabled.

Start with `Aegis.Api\Program.cs`, `Aegis.Api\GoalWorkDispatcher.cs`, `Aegis.Orchestration\GoalWorkContracts.cs`, `Aegis.Persistence\SqlServerGoalWorkStore.cs` and `Aegis.Providers\ProviderFrameworkReasoning.cs`. Relevant tests include `Aegis.IntegrationTests\SqlServerGoalWorkTests.cs`, `OrleansRuntimeTests.cs`, `GoalResponseTests.cs` and `Aegis.UnitTests\ProviderFrameworkTests.cs`. SQL scripts are under `Aegis.Persistence\Migrations`.

## Configuration and safe transfer

Pushing the Git branch transfers source and migration scripts, **not** databases, credentials, signing keys, response keys, identity-provider settings or model credentials. Never commit secrets; use environment variables or a suitable secret store. The following environment variable names use .NET's `__` configuration separator:

| Environment variable | Purpose |
| --- | --- |
| `ConnectionStrings__ExecutionGraph` | API SQL Server connection for graph, audit, queue, responses and Orleans. Migrations are explicit, not automatic. |
| `AEGIS_SQLSERVER_CONNECTION_STRING` | General SQL graph/audit integration tests. |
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
| `Aegis__GraphOutbox__Enabled` | Opt-in polling worker. Requires a registered `IGraphOutboxSink`, SQL connection, and explicit tenant IDs. Disabled by default. |
| `Aegis__GraphOutbox__TenantIds__0` | First tenant GUID the outbox worker may poll; further tenant IDs use increasing indexes. Only configured tenants are queried. |
| `Aegis__GraphOutbox__WorkerId`, `Aegis__GraphOutbox__LeaseSeconds`, `Aegis__GraphOutbox__RetryDelaySeconds`, `Aegis__GraphOutbox__PollIntervalSeconds` | Optional worker identity, bounded SQL lease, retry delay and idle polling interval. The sink must durably deduplicate by `OutboxId`; delivery is at least once. |
| `Aegis__Internal__ScopeTicketSigningKey` | Base64-encoded shared signing key of at least 256 bits; required when goal routes are enabled and must be shared by participating Orleans silos. |
| `Aegis__ModelProvider__Endpoint`, `Aegis__ModelProvider__ApiKey`, `Aegis__ModelProvider__ModelIds__0` | OpenAI-compatible endpoint, secret and first advertised model ID; further model IDs use increasing indexes. HTTPS is required except loopback HTTP for development. Optional `Aegis__ModelProvider__ProviderId` and `Aegis__ModelProvider__TimeoutSeconds` configure the adapter. |
| `Aegis__GoalWorker__Enabled`, `Aegis__GoalWorker__ModelId`, `Aegis__GoalWorker__Instructions` | Worker configuration exists for future use; **do not enable** while the explicit host gate remains. |
| `Orleans__ClusterId`, `Orleans__ServiceId` | Optional Orleans deployment identifiers. |

The permission examples describe configuration structure, not an instruction to grant broad access. For the worker test's specific grants see `Aegis.IntegrationTests\OrleansRuntimeTests.cs`; response retrieval also needs an explicit `data.access` / `ExecutionEntity` / `goal.response` grant. Configuration-based grants and static policy are a foundation, not a production policy-management system.

## Build, migrations and validation

Install a compatible .NET 11 SDK and access the repository on the new computer. From the repository root:

```powershell
git fetch origin
git switch shirazadam-dotnet-11-solution-scaffold
dotnet test Aegis.sln
```

SQL-specific tests skip when their connection environment variables are unset. For full SQL validation, create four fresh, uniquely named disposable databases and set the four SQL test variables above in the test process only. Do not reuse a database across groups: the workers claim from the whole queue. The test identity needs permissions to apply migrations and create temporary triggers. After restore, run `dotnet test Aegis.sln --no-restore -m:1`; afterwards, drop only the databases created for that run. To run just the SQL end-to-end cases, add `--filter FullyQualifiedName~SqlServerGoalEndToEndTests`. Do not set the process-restart helper environment variables manually; their parent tests manage those themselves.

For an explicitly selected SQL database, set `ConnectionStrings__ExecutionGraph` securely, then apply migrations `001`-`010`:

```powershell
dotnet run --project Aegis.Api\Aegis.Api.csproj -- --migrate-execution-graph
```

The SQL scripts require SQL Server 2016 or later. Migration and runtime identities have different permissions; see the README's SQL operations section. Back up and restore the whole database consistently, including graph, audit, outbox, queue, response, Orleans and migration-history tables, and separately protect the encryption keys. Restore and recovery procedures themselves must be tested. SQL row-level security, automated closure repair, retention and migration rollback tooling are not implemented.

On 17 December 2026, the full suite ran against three fresh disposable databases on SQL Server 2025 Developer Edition (17.0.1165.4): **76 unit, 38 integration and 3 architecture tests passed**, including all 15 SQL integration cases. Two process-restart helper cases were skipped as standalone tests; their parent tests invoked them. This verifies the tested migrations, storage, leases and recovery scenarios, not a SQL-backed end-to-end goal execution, real broker delivery, live OIDC or a live model provider.

After adding the goal end-to-end suite, `dotnet test Aegis.sln --no-restore -m:1` passed **76 unit, 52 integration and 3 architecture tests** against four fresh disposable databases on the same SQL Server version. This includes all four new end-to-end cases. The same two standalone helpers were skipped.

## Continue in priority order

1. Keep all four SQL integration groups running against isolated disposable SQL Server databases as changes land. Leave the production worker gate in place; passing controlled end-to-end tests does not establish production readiness.
2. Before enabling production dispatch, exercise abrupt termination and multi-silo recovery and define how to reconcile uncertain outcomes with the provider. The controlled suite does not establish external provider idempotency.
3. Delegated Data Context authorisation uses explicitly narrowed scopes and has local coverage for field exclusion, provenance, cross-tenant/subject denial and audit failure. The goal worker does not request context; keep broader ambient/root-scope authorisation prohibited.
4. Validate configured OIDC against an appropriate issuer and the OpenAI-compatible adapter against an authorised live endpoint only when credentials and permissions are available. Confirm logging/redaction and adverse outcomes without committing secrets or inventing model capability facts.
5. Address production gaps incrementally: durable provider idempotency/unknown-outcome reconciliation, response-key retirement/lifecycle automation and historical conversation-state migration, a configured and verified graph outbox sink/worker and retention, operational monitoring/restore, durable Data Context catalogue/connectors, and governed MCP transport and graph provenance. Preserve abstraction boundaries and add focused tests as each feature is actually implemented.
