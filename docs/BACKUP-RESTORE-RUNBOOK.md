# AEGIS backup and restore runbook (API 1.0.35)

AEGIS keeps all durable state in one SQL Server database: the execution graph and dependency closure, graph audit and outbox, execution audit hash chains, goal work queue and encrypted responses, provider execution ledger and operator seals, retired-key records, Orleans grain state (including encrypted agent sessions and conversation history), membership and reminders, the Data Context catalogue and discovery runs, and `dbo.AegisSchemaMigrations`. Encryption keys are **not** in the database. Back up and restore the database as one unit, and protect the keys separately.

A local rehearsal of this procedure passed on SQL Server 2025 (see [Local rehearsal](#local-rehearsal)). It has **not** been run against Azure SQL Database, SQL Server on an Azure VM or a production deployment; rehearse it there before relying on it.

## Rules that apply on every platform

- Back up and restore the **whole database** consistently. Never restore, copy or truncate individual tables (for example the provider ledger, seals, outbox or Orleans storage) on their own. Selective restores break the audit hash chains, the ledger fences and the dependency closure.
- Restore to a **new database name**, verify it, then repoint the connection string. Do not restore over the live database while hosts are running.
- Keep `Aegis__GoalWorker__Enabled=false`. The production host refuses to start the worker; do not work around this after a restore.
- Keep the same `Orleans__ServiceId`: Orleans grain storage rows are keyed by service ID, so a different value cannot read restored agent sessions or conversation history. Use a **new** `Orleans__ClusterId` for the restored environment so that new silos do not wait on membership rows of silos that no longer exist.
- Every encryption key identifier that appears in a backup within its retention period must remain available (see [Keys and Key Vault](#keys-and-key-vault)).
- Use separate identities: a privileged identity for restore and `--migrate-execution-graph`, and the least-privileged runtime identity for hosts.

## Azure SQL Database

Azure SQL Database takes automatic full, differential and log backups. You cannot restore over an existing database; every restore creates a new one.

| Scenario | Method | Notes |
| --- | --- | --- |
| Logical error, bad deployment, accidental change | **Point-in-time restore (PITR)**: portal, `az sql db restore --resource-group <rg> --server <server> --name <db> --dest-name <db>-restored-<utc> --time <UTC timestamp>` or `Restore-AzSqlDatabase -FromPointInTimeBackup` | Same logical server only. Any point within the backup retention period (1 to 35 days; check the configured value). Choose the latest time that excludes the damage. |
| Regional outage | **Geo-restore** from geo-replicated backups to a server in another region (portal or `az sql db restore --geo-restore` with the recoverable database ID) | Needs geo-redundant backup storage. The recovery point can be about an hour old, so expect a larger window of lost work than PITR. Failover groups are the lower-RPO alternative; see the [failure-testing runbook](FAILURE-TESTING-RUNBOOK.md#2-sql-failover). |
| Deleted database | Restore the deleted database within its retention period | As PITR. |
| Archive or compliance copy | Long-term retention (LTR) restore | Weekly or less frequent full backups only; older than most keys may be. |

After a PITR or geo-restore: recreate contained users for the managed identities if the restore target is a different server, grant the runtime and `AegisKeyMaintainer` roles as before, update `ConnectionStrings__ExecutionGraph` (or the failover-group listener) in Key Vault or the host settings, and follow [After any restore](#after-any-restore).

## SQL Server on Windows Server or an Azure VM

Use the organisation's backup policy with the database in the FULL recovery model, regular full (and optionally differential) backups and frequent log backups, all `WITH CHECKSUM`, to storage separate from the data volumes (for example a backup share or Azure Blob storage with `BACKUP ... TO URL`). On Azure VMs the SQL IaaS Agent automated backup or Azure Backup for SQL Server on VMs can manage this. Use `COPY_ONLY` for ad hoc copies so that the scheduled chain is not disturbed.

Restore procedure:

1. Stop or isolate every AEGIS host and silo that uses the database (Windows service `AegisApi`, AKS deployment scaled to zero, App Service stopped, or ACI groups stopped). The key-maintenance lock and leases are not a substitute for stopping writers.
2. If the original database is still readable, take a **tail-log backup** (`BACKUP LOG ... WITH NORECOVERY` or `NO_TRUNCATE` when damaged). This keeps the recovery point as late as possible and reduces the risks described below.
3. Verify the backup files: `RESTORE VERIFYONLY FROM DISK = '<file>' WITH CHECKSUM`.
4. Restore to a new name: `RESTORE DATABASE [<new>] FROM DISK = '<full>' WITH NORECOVERY, CHECKSUM, MOVE ...`, then any differential, then each log in order `WITH NORECOVERY`, and the last `WITH RECOVERY`. For a point in time use `STOPAT = '<time>'`, or `STOPATMARK`/`STOPBEFOREMARK` if a named marked transaction was recorded before a planned change.
5. Run `DBCC CHECKDB ([<new>]) WITH NO_INFOMSGS, ALL_ERRORMSGS`.
6. Follow [After any restore](#after-any-restore), then repoint the connection string and start one host before scaling out.

## After any restore

Do these checks before any host serves traffic.

| Check | How | Expected |
| --- | --- | --- |
| Schema version | `SELECT MigrationId FROM dbo.AegisSchemaMigrations ORDER BY MigrationId;` and `dotnet run --project Aegis.Api -- --migrate-execution-graph` with the migration identity | `001` to `016` present; the migration command applies nothing new for the same build. `GET /health/ready` fails if the catalogue differs from the build. |
| Consistency | `DBCC CHECKDB` | No errors. |
| Audit chains | Replay a sample of executions (`ExecutionReplayService`) or the operator inspect routes | `IntegrityVerified` for every sampled execution. |
| Encrypted state | Read one goal response (`GET /api/goals/{executionId}/response` as its owner), and one conversation with shared history or agent session | Decrypts with the configured active key or a configured previous key. A `CryptographicException` means a key identifier is missing. |
| Retired keys | For each retired key ID: key maintenance `usage` (see the [README](../README.md#encryption-key-lifecycle)) | No references. A backup taken before a retirement can contain envelopes under that key; keep it available and rerun `migrate` and `retire` on the restored database. |
| Recovery ledger | `SELECT Status, COUNT(*) FROM dbo.ExecutionWorkItems GROUP BY Status;`, `SELECT Status, COUNT(*) FROM dbo.ProviderExecutions GROUP BY Status;` and the operator inspect route | See below. |
| Outbox | `SELECT COUNT(*) FROM dbo.ExecutionGraphOutbox WHERE DeliveredAt IS NULL AND DeadLetteredAt IS NULL;` and the dead-letter route | See below. |
| Orleans | New `Orleans__ClusterId`, same `Orleans__ServiceId`; then `dbo.OrleansMembershipTable` | Only the new silos become Active. |

### Why restored in-flight work stays Uncertain

A restored database contains goal work and provider ledger rows exactly as they were at the recovery point, including `Dispatching` rows whose provider call may or may not have reached the provider. The restored lease still names the old worker and its old expiry time:

- Until the restored lease expires, no worker can claim the row. After it expires, the next queue poll applies the normal expiry rule: `Dispatching` becomes `Uncertain` (`LeaseExpiredAfterDispatchStart`), the ledger row becomes `Uncertain`, output is withheld and **no second provider request is sent**. If the adapter supports a scoped lookup and the ledger row allows reconciliation, the work becomes `ReconciliationPending` and the next worker performs a lookup only. A stale worker from before the restore is refused by the lease, token and attempt fences.
- Work that was already `Uncertain` or `ReconciliationPending` stays parked or lookup-only, exactly as before the failure.
- Resolve parked work only with the operator routes after checking authoritative provider records, as in the [provider recovery section](AEGIS-HANDOVER.md#provider-recovery). Never edit leases, statuses or ledger rows by hand to "unstick" restored work.

The database cannot know what happened **after** its recovery point. Work that was `Pending` or `Leased` in the restored copy, or that was submitted, may have been dispatched, completed or answered by the original system after that point; the restored copy has no ledger evidence of it and would dispatch it again. Before starting workers on a restored database:

1. Keep the recovery point as late as possible (tail-log backup, latest PITR time).
2. List goal work submitted, leased or dispatched after the recovery point minus the largest lease and goal deadline, and compare it with provider usage records and any surviving logs or audit exports from the original system.
3. Treat anything that may have run as potentially executed: resolve it with the operator, or keep the worker gate closed until it is reviewed. AEGIS has no automated restore fence for this yet.

### Outbox duplication until a deduplicating sink is chosen

No outbox sink is configured yet. Once one is, a restore can publish messages more than once:

- Messages acknowledged after the recovery point reappear as pending and are published again.
- Messages claimed but not acknowledged at the recovery point are redelivered with the **same** `OutboxId` once their restored lease and back-off have passed.
- Already acknowledged messages in the restored copy are not republished, dead letters stay dead-lettered, and pending messages are delivered once each by the publisher.

The chosen sink and its consumers must therefore deduplicate durably on `OutboxId` across the restore window (at least the backup interval plus the lease). Until that sink and deduplication policy are chosen and verified (handover priority item 5), treat any restore of an environment with outbox delivery enabled as at-least-once.

## Keys and Key Vault

- The goal response (`Aegis:GoalResponses`), agent session (`Aegis:AgentSessions`) and conversation history (`Aegis:ConversationHistory`) keys are referenced by key identifier inside every encrypted envelope. A restored database can only be read if every key identifier it contains is configured as the active key or as a `PreviousKeys` entry. The scope ticket signing key and provider credentials are not stored in the database and need no restore.
- Keep Key Vault soft delete and purge protection enabled. Keep old secret versions for at least the longest backup retention, including LTR and geo-redundant backups. Removing a key from runtime configuration (after `retire`) is safe only for the live database; backups may still need it.
- After a geo-restore, the target region's hosts need access to the same Key Vault or a replica that holds the same key identifiers and bytes. Back up Key Vault secrets (or rely on its own geo-replication) as part of the disaster recovery plan; a restored database without its keys is unreadable for encrypted state and fails closed.
- Restoring an older backup can bring back `dbo.AegisRetiredEncryptionKeys` without later retirements. Check `usage` and repeat retirement on the restored database before removing a key from configuration.

## Local rehearsal

`tools/backup-restore-rehearsal.ps1` runs the opt-in integration test `SqlServerBackupRestoreRehearsalTests` (category `BackupRestoreRehearsal`) against a non-production SQL Server with Windows authentication:

```powershell
.\tools\backup-restore-rehearsal.ps1 -Server <server> -ReportPath "$env:TEMP\aegis-rehearsal.json"
```

It is skipped by `dotnet test Aegis.sln` unless `AEGIS_BACKUP_REHEARSAL_SQLSERVER_CONNECTION_STRING` (a server-level connection to `master`) is set. The identity needs to create, back up, restore and drop databases. The test:

1. creates `AegisRehearsal_<32 hex>_src`, applies migrations 001 to 016 and seeds, through AEGIS code, goals in `Completed`, `Dispatching`, `Uncertain`, `ReconciliationPending` and `Pending` states, provider ledger rows with an operator seal, audit chains, outbox rows that are published, dead-lettered, in flight and pending, encrypted conversation history and agent-session state, a rotated goal response key with its retirement record, and Data Context assets and discovery runs;
2. takes a chain-base full backup (a brand-new database has no log chain, and `COPY_ONLY` full backups cannot start one), then a `COPY_ONLY` full backup, a marked transaction, one more change and a `COPY_ONLY` log backup, all `WITH CHECKSUM`, into a new folder under `%TEMP%` (or `-BackupDirectory` for a remote server);
3. restores to the end of the log (`_rst`) and to the mark (`_pit`) and verifies the checks in the table above, including that restored `Dispatching` work is not redelivered and becomes `Uncertain` after its lease, and that pending outbox rows publish once;
4. drops only the three databases it created, deletes their `msdb` backup history and deletes the backup folder.

It writes timings and a pass or fail line per check to the test output and, with `-ReportPath`, to a JSON file. It does not prove a target deployment's procedure; rehearse PITR, geo-restore or VM restores in the target environment and record the outcome in the handover.
