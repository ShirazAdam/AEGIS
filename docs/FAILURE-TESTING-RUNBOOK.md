# AEGIS failure-testing runbook (API 1.0.25)

This runbook covers network partitions, SQL failover, silo kills and larger clusters on each deployment target in [`deploy/`](../deploy/README.md). It describes **planned tests, not results**: none of these scenarios has been run against Azure. The only multi-silo evidence so far is the single-machine loopback tests in `SqlServerGoalSiloRecoveryTests` (API 1.0.13).

Keep `Aegis__GoalWorker__Enabled=false`. With the gate closed, provider calls come from standalone, authenticated invocations, which use the same SQL provider ledger (`dbo.ProviderExecutions`) as goal work. Tests that need queued goal work must use the test host from the integration suite, not production configuration. Use a non-production SQL database, fake or quota-limited provider credentials, and a separate `Orleans__ClusterId` per test run.

## What to observe

| Source | What to look for |
| --- | --- |
| `GET /health/live`, `GET /health/ready` | Live should stay healthy while the process runs; ready drops when SQL, the schema or Orleans is unavailable. |
| `dbo.OrleansMembershipTable` | `Status` per silo (3 = Active, 6 = Dead), `IAmAliveTime`, `SuspectTimes`. A killed silo should become Dead after the membership probe timeouts. |
| `dbo.ProviderExecutions` | `State`, `Attempt`, lease owner and expiry, output digest. |
| `dbo.ExecutionWorkItems`, `dbo.ExecutionAuditEvents` | Goal state transitions and provider start, terminal and lookup audits (`originalOperationId`, `reconciliationOnly`). |
| `GET /api/operator/provider/{executionId}/{operationId}` | Ledger view for an operation (needs `provider.inspect`). |
| Provider-side records | Usage logs or, for opted-in stored completions, the stored completion tagged `aegis_operation`. |

## Expected recovery-ledger outcomes

These invariants must hold in every scenario. A result that contradicts one is a defect.

| Moment of failure | Expected ledger outcome | Must never happen |
| --- | --- | --- |
| Before the provider start is committed (`NotStarted`, lease held) | Lease expiry lets another silo reclaim; the call runs once at most. | Two `Dispatching` rows for one tenant/execution/operation. |
| Provably before delivery (connection refused, DNS failure, token acquisition failure) | `Rejected` with `ProviderUnreachable`, `ProviderAuthenticationRejected` or `ProviderCredentialUnavailable`; an identical retry is allowed; role routing may fall back. | Fallback after any other failure class. |
| After `Dispatching` (in flight, timeout, reset, 5xx, 429/529, silo killed mid-call) | `Uncertain` once the lease expires (`LeaseExpiredAfterDispatchStart`), output withheld. With an opted-in stored-completion route, a lookup-only reconciliation may confirm a single matching completion. Otherwise the operation waits for an operator. | A second provider request for the same operation; a lookup or missing result treated as proof of non-execution (`ConfirmedNotExecuted` comes only from an operator with authoritative evidence). |
| After `Completed` but before the goal response commits | Recovered only by a fresh lookup whose digest matches the recorded output digest; otherwise `Uncertain`. | Answer reconstructed from anything other than a matching digest. |
| Late writer from a partitioned or stalled silo | Its provider audit may still be appended; its ledger finish and goal completion are refused by the lease, token and attempt fences. | A fenced writer changing ledger state. |

Operator follow-up: inspect, check authoritative provider records, then resolve with `ConfirmedCompleted`, `ConfirmedNotExecuted` or `Abandoned` plus an evidence digest. Only `ConfirmedNotExecuted` justifies a separately authorised submission with a **fresh** operation ID. Never edit ledger rows or leases by hand.

## Scenarios

### 1. Network partition

Partition one silo from the others while it keeps SQL access, then separately partition one silo from SQL.

| Target | How to induce it |
| --- | --- |
| Windows Server / VM | Windows Firewall rules blocking TCP 11111/30000 to peer addresses (`New-NetFirewallRule -Direction Outbound -RemoteAddress <peer> -Protocol TCP -RemotePort 11111 -Action Block`), or an NSG deny rule between VM subnets. For SQL, block 1433. |
| AKS | A `NetworkPolicy` denying ingress to one pod on 11111/30000 (needs a policy engine that supports Windows nodes, e.g. Cilium or Calico Windows support), or Azure Chaos Studio network faults on the node. |
| App Service | Not directly inducible inside the plan; use an NSG on the integration subnet or restart one instance (`az webapp restart --instance`). |
| ACI | NSG rule on the container group subnet. |

Expected: Orleans votes the isolated silo Dead (with three or more silos, a majority is needed). Grains reactivate on the remaining silos. The isolated silo's in-flight provider calls become `Uncertain` after their lease and are not resent. A silo cut off from SQL becomes not ready (`/health/ready` fails), cannot renew leases and cannot finish ledger writes. When the partition heals, a silo declared Dead must restart rather than rejoin (Orleans kills it); confirm it restarts and becomes Active with a new generation.

### 2. SQL failover

Use Azure SQL Database failover groups or a zone-redundant database and trigger `az sql db failover` (or a failover group switchover) during load. On SQL Server Always On, use a planned manual failover.

Expected: requests during the failover window fail with transient SQL errors and readiness drops briefly. No ledger row moves forward without a committed write: a provider call whose `Dispatching` commit failed must not be sent; a call already sent whose terminal write failed becomes `Uncertain`. Orleans membership may suspect silos if `IAmAlive` updates fail for long enough; check for unnecessary silo deaths and tune membership timeouts only with evidence. Confirm that the connection string fails over (failover-group listener name, `MultiSubnetFailover=True` for Always On).

### 3. Silo kill

| Target | How |
| --- | --- |
| Windows Server / VM | `Stop-Process -Id <pid> -Force` on `Aegis.Api.exe` (abrupt) versus `Stop-Service AegisApi` (graceful). Restart-on-failure is configured by the installer. |
| AKS | `kubectl delete pod <pod> -n aegis --grace-period=0 --force` (abrupt) versus a normal delete (graceful, 60 s grace period). Also drain a Windows node. |
| App Service | `az webapp restart` or the per-instance restart in the portal (graceful only). |
| ACI | `az container restart` or `az container stop` on one group. |

Expected: matches the 1.0.13 loopback tests. The killed silo becomes Dead in `OrleansMembershipTable`; in-flight and completed-but-uncommitted calls become `Uncertain` (no reconciler) or are recovered by lookup only (opted-in stored completions with a matching digest). Nothing is resent. A graceful stop should move the silo through `ShuttingDown` and `Stopping` to `Dead` by itself, without peers having to suspect it.

### 4. Larger clusters

Scale to 5 and then 10 silos (AKS replicas, App Service instance count, more VMs or container groups) and repeat scenarios 1 and 3 under load.

Expected: membership converges within the probe timeouts. Killing a minority leaves the cluster serving. SQL contention on membership, reminders and audit appends stays within limits; watch for deadlocks in `ExecutionAuditEvents` (fixed for concurrent different-execution appends in 1.0.13) and for lease renewal latency. Ledger invariants are unchanged at any size.

### 5. Backup and restore

Follow the [backup and restore runbook](BACKUP-RESTORE-RUNBOOK.md): Azure SQL point-in-time or geo-restore, or a full and log restore on SQL Server VMs, to a new database, then the post-restore checks. Expected: the same recovery-ledger outcomes as above; restored `Dispatching` work becomes `Uncertain` after its restored lease and is never resent; acknowledged outbox rows are not republished. A local rehearsal passed (API 1.0.34); target deployments have not been rehearsed.

## Target-specific limits

- **ACI**: no rolling upgrade, no disruption budget, no in-container managed identity in a virtual network. Restarts are per container group.
- **App Service**: instances restart during platform maintenance; deployment slots share the SQL cluster tables unless `Orleans__ClusterId` differs.
- **AKS**: Windows node pools patch by node image upgrade; use the PodDisruptionBudget and surge settings to keep a majority of silos.

## Recording results

For each run record the target, cluster size, scenario, start and end times, membership transitions, every affected operation's final ledger state, any operator resolution with its evidence digest, and whether any invariant above was violated. Add the outcome to `docs/AEGIS-HANDOVER.md` under the deployment section.
