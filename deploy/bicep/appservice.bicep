// AEGIS API/silo host on Azure App Service (Windows). Placeholders only; no secrets.
// Orleans on App Service needs regional virtual network integration and two private ports (vnetPrivatePortsCount = 2);
// the host reads WEBSITE_PRIVATE_IP and WEBSITE_PRIVATE_PORTS when Orleans__Endpoints__UseAppServicePrivateNetwork=true.
// App Service Windows containers do not accept Windows Server 2025 base images and .NET 11 images exist only for
// ltsc2025, so the container option uses deploy/docker/Dockerfile.windows-selfcontained on servercore:ltsc2022
// (unverified for .NET 11). The code option deploys a self-contained win-x64 publish (zip deploy) instead.
// Validate offline: az bicep build --file deploy/bicep/appservice.bicep --stdout > NUL

@description('Name prefix for the plan and app.')
param namePrefix string = 'aegis'

param location string = resourceGroup().location

@description('Deploy a Windows container (true) or a self-contained code package (false).')
param useContainer bool = false

@description('Container image, for example <registry>.azurecr.io/aegis-api:<tag>-sc. Used only when useContainer is true.')
param containerImage string = '<registry>.azurecr.io/aegis-api:<tag>-sc'

@description('Resource ID of an existing user-assigned managed identity with Key Vault Secrets User, AcrPull and a contained SQL user.')
param userAssignedIdentityId string

@description('Client ID of that managed identity.')
param userAssignedIdentityClientId string

@description('Resource ID of the subnet delegated to Microsoft.Web/serverFarms for virtual network integration.')
param integrationSubnetId string

@description('Key Vault name holding the AEGIS secrets (names use -- for configuration section separators).')
param keyVaultName string

param sqlServerName string
param sqlDatabaseName string
param tenantId string = tenant().tenantId
param apiAudience string
param orleansClusterId string = 'aegis'
param orleansServiceId string = 'aegis'

@minValue(2)
@description('Instances (silos). Use at least two to exercise Orleans membership.')
param instanceCount int = 2

var keyVaultUri = 'https://${keyVaultName}${environment().suffixes.keyvaultDns}/'
var sqlConnection = 'Server=tcp:${sqlServerName}${environment().suffixes.sqlServerHostname},1433;Database=${sqlDatabaseName};Authentication=Active Directory Managed Identity;User Id=${userAssignedIdentityClientId};Encrypt=True;TrustServerCertificate=False'

resource plan 'Microsoft.Web/serverfarms@2024-04-01' = {
  name: '${namePrefix}-plan'
  location: location
  kind: 'windows'
  sku: {
    name: 'P1v3'
    capacity: instanceCount
  }
  properties: {
    hyperV: useContainer
  }
}

resource app 'Microsoft.Web/sites@2024-04-01' = {
  name: '${namePrefix}-api'
  location: location
  kind: useContainer ? 'app,container,windows' : 'app'
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${userAssignedIdentityId}': {}
    }
  }
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    virtualNetworkSubnetId: integrationSubnetId
    keyVaultReferenceIdentity: userAssignedIdentityId
    siteConfig: {
      alwaysOn: true
      ftpsState: 'Disabled'
      minTlsVersion: '1.2'
      http20Enabled: true
      vnetRouteAllEnabled: true
      vnetPrivatePortsCount: 2
      healthCheckPath: '/health/ready'
      windowsFxVersion: useContainer ? 'DOCKER|${containerImage}' : null
      acrUseManagedIdentityCreds: useContainer
      acrUserManagedIdentityID: useContainer ? userAssignedIdentityClientId : null
      appSettings: [
        { name: 'ConnectionStrings__ExecutionGraph', value: sqlConnection }
        { name: 'Aegis__KeyVault__Uri', value: keyVaultUri }
        { name: 'Aegis__KeyVault__ManagedIdentityClientId', value: userAssignedIdentityClientId }
        { name: 'Aegis__Authentication__Authority', value: '${environment().authentication.loginEndpoint}${tenantId}/v2.0' }
        { name: 'Aegis__Authentication__Audience', value: apiAudience }
        { name: 'Orleans__ClusterId', value: orleansClusterId }
        { name: 'Orleans__ServiceId', value: orleansServiceId }
        { name: 'Orleans__Endpoints__UseAppServicePrivateNetwork', value: 'true' }
        // Alternative to Aegis__KeyVault__Uri for individual settings: an App Service Key Vault reference, e.g.
        // { name: 'Aegis__Internal__ScopeTicketSigningKey', value: '@Microsoft.KeyVault(SecretUri=${keyVaultUri}secrets/Aegis--Internal--ScopeTicketSigningKey)' }
        { name: 'Aegis__GoalWorker__Enabled', value: 'false' }
        { name: 'WEBSITES_PORT', value: '8080' }
      ]
    }
  }
}

output appName string = app.name
output defaultHostName string = app.properties.defaultHostName
