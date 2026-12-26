<#
.SYNOPSIS
    Runs the AEGIS SQL Server backup and restore rehearsal against a non-production server.

.DESCRIPTION
    Runs the opt-in integration test SqlServerBackupRestoreRehearsalTests (category BackupRestoreRehearsal). The test:
      1. creates a fresh, uniquely named database AegisRehearsal_<32 hex>_src and applies migrations 001-016;
      2. seeds representative state through AEGIS code: goals that are Completed (encrypted response, rotated key
         and retired-key record), Dispatching (live lease), Uncertain, ReconciliationPending and Pending; provider
         ledger rows and an operator seal; audit chains; outbox rows that are published, dead-lettered, in flight and
         pending; encrypted conversation history and agent-session state; Data Context assets and discovery runs;
      3. takes a chain-base full backup, then COPY_ONLY full and log backups WITH CHECKSUM, with a marked transaction
         between them, into a new folder under %TEMP% (or -BackupDirectory);
      4. restores to the end of the log (..._rst) and to the mark (..._pit), then checks schema, migrations,
         row counts and hashes, DBCC CHECKDB, audit chains, decryption, catalogue state, queue and ledger recovery
         rules and outbox delivery;
      5. drops only the databases it created, deletes their backup history from msdb and deletes the backup folder.

    The identity needs CREATE DATABASE, BACKUP and RESTORE rights on the server (sysadmin or dbcreator plus
    db_owner on its own databases). Environment variables are set only for this process and restored afterwards.
    No secret is read or written; encryption keys are generated in memory for each run.

.PARAMETER Server
    SQL Server instance. Windows authentication is used.

.PARAMETER BackupDirectory
    Optional existing folder that the SQL Server service account can write and this user can delete from. Required
    when the server is not on this computer. By default a folder under %TEMP% is created and the service account
    is granted Modify on it.

.PARAMETER ReportPath
    Optional path for a JSON report with timings and the result of every check.

.EXAMPLE
    .\tools\backup-restore-rehearsal.ps1 -Server LENOVOLEGION -ReportPath "$env:TEMP\aegis-rehearsal.json"
#>
[CmdletBinding()]
param(
    [string] $Server = 'LENOVOLEGION',
    [string] $BackupDirectory,
    [string] $ReportPath,
    [switch] $NoBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'Aegis.IntegrationTests\Aegis.IntegrationTests.csproj'
$names = 'AEGIS_BACKUP_REHEARSAL_SQLSERVER_CONNECTION_STRING', 'AEGIS_BACKUP_REHEARSAL_DIRECTORY', 'AEGIS_BACKUP_REHEARSAL_REPORT'
$previous = @{}
foreach ($name in $names) { $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }

try {
    $connection = "Server=$Server;Database=master;Integrated Security=True;TrustServerCertificate=True;Encrypt=True"
    [Environment]::SetEnvironmentVariable($names[0], $connection, 'Process')
    [Environment]::SetEnvironmentVariable($names[1], $(if ($BackupDirectory) { $BackupDirectory } else { $null }), 'Process')
    [Environment]::SetEnvironmentVariable($names[2], $(if ($ReportPath) { [IO.Path]::GetFullPath($ReportPath) } else { $null }), 'Process')

    $arguments = @('test', $project, '--filter', 'Category=BackupRestoreRehearsal', '--logger', 'console;verbosity=detailed')
    if ($NoBuild) { $arguments += '--no-build' }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    & dotnet @arguments
    $exit = $LASTEXITCODE
    Write-Host ("Rehearsal finished in {0:N1} s with exit code {1}." -f $watch.Elapsed.TotalSeconds, $exit)
    exit $exit
}
finally {
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process') }
}
