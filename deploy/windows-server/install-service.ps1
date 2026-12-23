<#
.SYNOPSIS
    Installs the AEGIS API/silo host as a Windows service from a published folder (Windows Server or an Azure Windows VM).

.DESCRIPTION
    Publish first, for example:
        dotnet publish Aegis.Api\Aegis.Api.csproj -c Release -r win-x64 --self-contained true -o C:\Aegis\app
    then run this script elevated on the target server.

    Only non-secret settings are written to the service environment (registry value
    HKLM\SYSTEM\CurrentControlSet\Services\<name>\Environment, readable by administrators). Secrets come from Key Vault
    through Aegis__KeyVault__Uri and the machine's managed identity, so this script never accepts a secret. The goal
    worker gate stays closed: Aegis__GoalWorker__Enabled is always written as false.

    Run the schema migration separately before starting a new version:
        C:\Aegis\app\Aegis.Api.exe --migrate-execution-graph   (with the same environment, as a privileged identity)

.EXAMPLE
    .\install-service.ps1 -PublishedPath C:\Aegis\app -SqlServer <server>.database.windows.net -SqlDatabase <db> `
        -KeyVaultUri https://<vault>.vault.azure.net/ -ManagedIdentityClientId <client-id> `
        -AuthenticationAuthority https://login.microsoftonline.com/<tenant-id>/v2.0 -AuthenticationAudience <audience> `
        -AdvertisedIPAddress 10.0.1.4 -WhatIf
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory = $true)][string] $PublishedPath,
    [string] $ServiceName = 'AegisApi',
    [string] $ServiceAccount = 'NT SERVICE\AegisApi',
    [Parameter(Mandatory = $true)][string] $SqlServer,
    [Parameter(Mandatory = $true)][string] $SqlDatabase,
    [Parameter(Mandatory = $true)][ValidatePattern('^https://[a-z0-9-]+\.vault\.azure\.net/$')][string] $KeyVaultUri,
    [ValidatePattern('^[0-9a-fA-F-]{36}$')][string] $ManagedIdentityClientId,
    [Parameter(Mandatory = $true)][string] $AuthenticationAuthority,
    [Parameter(Mandatory = $true)][string] $AuthenticationAudience,
    [string] $OrleansClusterId = 'aegis',
    [string] $OrleansServiceId = 'aegis',
    [ipaddress] $AdvertisedIPAddress,
    [ValidateRange(1, 65535)][int] $SiloPort = 11111,
    [ValidateRange(1, 65535)][int] $GatewayPort = 30000,
    [ValidateRange(1, 65535)][int] $HttpPort = 8080
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$executable = Join-Path $PublishedPath 'Aegis.Api.exe'
if (-not (Test-Path $executable)) {
    throw "Aegis.Api.exe was not found in $PublishedPath; publish a self-contained win-x64 build first."
}

# Entra authentication to Azure SQL needs no stored credential.
$sqlAuthentication = if ($ManagedIdentityClientId) {
    "Authentication=Active Directory Managed Identity;User Id=$ManagedIdentityClientId"
} else {
    'Authentication=Active Directory Managed Identity'
}

$environment = [ordered]@{
    'ASPNETCORE_HTTP_PORTS'                    = "$HttpPort"
    'ConnectionStrings__ExecutionGraph'        = "Server=tcp:$SqlServer,1433;Database=$SqlDatabase;$sqlAuthentication;Encrypt=True;TrustServerCertificate=False"
    'Aegis__KeyVault__Uri'                     = $KeyVaultUri
    'Aegis__Authentication__Authority'         = $AuthenticationAuthority
    'Aegis__Authentication__Audience'          = $AuthenticationAudience
    'Orleans__ClusterId'                       = $OrleansClusterId
    'Orleans__ServiceId'                       = $OrleansServiceId
    'Orleans__Endpoints__SiloPort'             = "$SiloPort"
    'Orleans__Endpoints__GatewayPort'          = "$GatewayPort"
    'Aegis__GoalWorker__Enabled'               = 'false'
}
if ($ManagedIdentityClientId) { $environment['Aegis__KeyVault__ManagedIdentityClientId'] = $ManagedIdentityClientId }
if ($AdvertisedIPAddress) { $environment['Orleans__Endpoints__AdvertisedIPAddress'] = $AdvertisedIPAddress.ToString() }

if ($PSCmdlet.ShouldProcess($ServiceName, 'Create the AEGIS Windows service')) {
    if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
        throw "Service $ServiceName already exists; stop and remove it (sc.exe delete $ServiceName) before reinstalling."
    }

    New-Service -Name $ServiceName -BinaryPathName "`"$executable`"" -DisplayName 'AEGIS API and Orleans silo' `
        -StartupType Automatic -Description 'AEGIS governed agent execution API and Orleans silo.' | Out-Null
    & sc.exe config $ServiceName obj= $ServiceAccount | Out-Null
    & sc.exe failure $ServiceName reset= 86400 actions= restart/60000/restart/60000/none/0 | Out-Null

    $registryPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
    $values = $environment.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }
    New-ItemProperty -Path $registryPath -Name Environment -PropertyType MultiString -Value $values -Force | Out-Null

    # The virtual service account needs read and execute on the published folder only.
    & icacls.exe $PublishedPath /grant "${ServiceAccount}:(OI)(CI)RX" | Out-Null
}

if ($PSCmdlet.ShouldProcess('Windows Firewall', "Allow inbound TCP $HttpPort, $SiloPort and $GatewayPort")) {
    New-NetFirewallRule -DisplayName "$ServiceName HTTP" -Direction Inbound -Protocol TCP -LocalPort $HttpPort -Action Allow | Out-Null
    New-NetFirewallRule -DisplayName "$ServiceName Orleans" -Direction Inbound -Protocol TCP -LocalPort $SiloPort, $GatewayPort -Action Allow | Out-Null
}

Write-Output "Installed $ServiceName (not started). Run the migration, then: Start-Service $ServiceName"
