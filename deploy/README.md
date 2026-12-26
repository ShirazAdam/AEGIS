# AEGIS deployment artefacts (API 1.0.25)

Templates for running the AEGIS API and Orleans silo host on Windows. Nothing here has been deployed. Every value in `<angle brackets>` is a placeholder. No file holds a secret, and every artefact sets `Aegis__GoalWorker__Enabled=false`: the host refuses to start if it is `true`. No graph outbox sink is chosen (`Aegis__GraphOutbox__Enabled` stays unset); that decision is deferred.

| Target | Artefact | Image or package | Identity and secrets | Orleans endpoints |
| --- | --- | --- | --- | --- |
| Windows Server (on-premises or any VM) | `windows-server/install-service.ps1` | Self-contained `win-x64` publish | Machine managed identity (Azure VM or Arc) reads Key Vault via `Aegis__KeyVault__Uri`; the service environment holds non-secret settings only | `Orleans__Endpoints__AdvertisedIPAddress`, silo 11111, gateway 30000 |
| Azure Windows VM | `bicep/vm.bicep` (+ the script above through a run command when `runInstall=true`) | Windows Server 2025 Datacenter Azure Edition, self-contained publish | User-assigned managed identity; the administrator password must come from `az.getSecret` in a `.bicepparam` | NIC private IP is advertised |
| AKS Windows node pool | `aks/aegis-api.yaml`, `aks/aegis-migrate-job.yaml` | `docker/Dockerfile.windows` (ltsc2025) on a `Windows2025` node pool | Microsoft Entra Workload ID; SQL with `Active Directory Workload Identity`; secrets from Key Vault by the application | Pod IP through the downward API, silo 11111, gateway 30000 |
| Azure App Service (Windows) | `bicep/appservice.bicep` | Code: self-contained publish (zip deploy). Container: `docker/Dockerfile.windows-selfcontained` on `servercore:ltsc2022` | User-assigned managed identity for SQL, Key Vault and ACR pull; optional App Service Key Vault references | `Orleans__Endpoints__UseAppServicePrivateNetwork=true` uses `WEBSITE_PRIVATE_IP` and the first two `WEBSITE_PRIVATE_PORTS` (`vnetPrivatePortsCount: 2`, virtual network integration required) |
| Azure Container Instances (Windows) | `bicep/aci.bicep`, `bicep/aci.bicepparam` | `docker/Dockerfile.windows-selfcontained` with `WINDOWS_BASE_IMAGE=mcr.microsoft.com/windows/servercore:ltsc2019` | **No in-container managed identity** (see below). Secrets arrive as `secureValue` environment variables resolved from Key Vault by ARM at deployment time | Silo 11111, gateway **11112** (ACI reserves 20000-30000) |

## Host settings added in API 1.0.25

| Setting | Effect |
| --- | --- |
| `Aegis__KeyVault__Uri` | Optional `https://<name>.vault.azure.net/` URI. Adds Key Vault as a configuration source at start-up; secret `Aegis--Internal--ScopeTicketSigningKey` becomes `Aegis:Internal:ScopeTicketSigningKey`. Any other form fails at start-up. Secrets load once (no reload interval). Unset means no change. |
| `Aegis__KeyVault__ManagedIdentityClientId` | Optional user-assigned managed identity client ID (GUID). Without it `DefaultAzureCredential` is used. |
| `Orleans__Endpoints__AdvertisedIPAddress`, `__SiloPort`, `__GatewayPort`, `__ListenOnAnyHostAddress` | Optional explicit silo endpoints (defaults 11111 and 30000). Ports must differ and be valid. Unset means Orleans' default endpoint selection. |
| `Orleans__Endpoints__UseAppServicePrivateNetwork` | App Service only: reads `WEBSITE_PRIVATE_IP` and the first two `WEBSITE_PRIVATE_PORTS` and listens on any address. Missing values fail at start-up. |

`Microsoft.Data.SqlClient.Extensions.Azure` 8.0.0 is referenced so that connection strings can use `Authentication=Active Directory Managed Identity`, `Active Directory Default` or `Active Directory Workload Identity` without a password. This could not be exercised without Azure; verify it on the first deployment with a contained database user (`CREATE USER [<identity>] FROM EXTERNAL PROVIDER`) holding only the roles the runtime needs. Run `--migrate-execution-graph` with a separate, more privileged identity where possible.

Key Vault secret names use `--` in place of `:` (for example `Aegis--AgentSessions--Key`, `Aegis--GoalResponses--Key`, `Aegis--ConversationHistory--Key`, provider `CredentialReference` targets). Rotate secrets by adding a new version and restarting silos; retain previous key IDs as documented in the handover.

## Base image constraints (checked December 2026)

- Microsoft publishes .NET 11 Windows images only for Windows Server 2025: `mcr.microsoft.com/dotnet/aspnet:11.0-windowsservercore-ltsc2025`, `11.0-nanoserver-ltsc2025` and `mcr.microsoft.com/dotnet/sdk:11.0-windowsservercore-ltsc2025`. Windows containers use process isolation on AKS, so the node OS must match (`--os-sku Windows2025`).
- App Service Windows containers do not support Windows Server 2025 base images (supported parents are ltsc2022 and ltsc2019), and ACI documents Windows Server 2019 base images only. Both therefore use a self-contained publish on a plain Server Core image. **Whether .NET 11 supports Windows Server 2022 or 2019 has not been verified**; check the .NET 11 supported-OS list before using these images. App Service code deployment of a self-contained publish avoids the container constraint.
- The self-contained Dockerfile builds on ltsc2025, so the build host needs Hyper-V isolation (`docker build --isolation=hyperv`) unless it runs Windows Server 2025.

## Platform notes

- **AKS**: create a `Windows2025` node pool, enable the OIDC issuer and workload identity, and federate the managed identity with `system:serviceaccount:aegis:aegis-api`. Readiness uses `/health/ready` (SQL, schema and Orleans checks); liveness and start-up use `/health/live`. The PodDisruptionBudget keeps two silos during voluntary disruption. Orleans clustering uses the existing SQL membership table, so no Kubernetes clustering package is needed. Run the migration job before each rollout.
- **App Service**: Orleans needs regional virtual network integration and `vnetPrivatePortsCount` 2 (also settable with `az webapp config set --resource-group <rg> --name <app> --generic-configurations '{"vnetPrivatePortsCount": "2"}'`). The health check path is `/health/ready`. Use at least two instances. Deployment slots would start a second silo set in the same cluster, so give slots distinct `Orleans__ClusterId` values.
- **ACI**: Microsoft Learn states that Windows container groups in a virtual network cannot reach the managed identity endpoint, and that the Windows endpoint (`IDENTITY_ENDPOINT` with a `secret` header) differs from what Azure.Identity uses. Silos must share a virtual network, so `aci.bicep` uses the identity only for registry pulls and passes SQL and application secrets as secure values. SQL therefore uses a SQL authentication login held in Key Vault. Container groups have no rolling upgrade or disruption budget; treat ACI as the least capable target.
- **Windows Server / VM**: `install-service.ps1` registers a service under the virtual account `NT SERVICE\AegisApi`, stores non-secret settings in the service `Environment` registry value, configures restart-on-failure and opens the three ports. It never accepts a secret and has no switch for the goal worker. Use `-WhatIf` to preview.

## Local validation status

| Check | Result |
| --- | --- |
| `az bicep build --file deploy/bicep/aci.bicep`, `appservice.bicep`, `vm.bicep` | Passed with no linter warnings (Bicep CLI 0.42.1 through Azure CLI 2.94.1). |
| `az bicep build-params --file deploy/bicep/aci.bicepparam` | Passed; secrets compile to Key Vault parameter references. |
| `kubectl apply --dry-run=client -f deploy/aks/` | Not possible: client dry-run still needs API discovery and no cluster is reachable. Both YAML files parse into the expected objects (Namespace, ServiceAccount, ConfigMap, Deployment, PodDisruptionBudget, Service; Job). Run `kubectl apply --dry-run=server -f deploy/aks/` against the target cluster. |
| `docker build` | Not run: the local Docker Windows engine was not available. The Dockerfiles are untested. |
| `install-service.ps1` | Parses with no errors; not executed. |
| `DeploymentHostingTests` | Checks the new settings and that every artefact keeps the goal worker gate closed and contains no password or account key. |

See [the failure-testing runbook](../docs/FAILURE-TESTING-RUNBOOK.md) for partition, SQL failover, silo kill and scale tests per target. See [the backup and restore runbook](../docs/BACKUP-RESTORE-RUNBOOK.md) for database backup, restore and post-restore checks; keep `Orleans__ServiceId` unchanged and use a new `Orleans__ClusterId` for a restored environment.
