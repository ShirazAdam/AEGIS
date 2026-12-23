// Azure Windows Server 2025 VM for one AEGIS silo, with a user-assigned managed identity and no stored secrets other
// than the local administrator password, which must come from Key Vault through a .bicepparam az.getSecret reference.
// The AEGIS service itself is installed with deploy/windows-server/install-service.ps1 (optionally through the run
// command below once the published package is on the VM). Repeat per silo or convert to a scale set.
// Validate offline: az bicep build --file deploy/bicep/vm.bicep --stdout > NUL

param namePrefix string = 'aegis'
param location string = resourceGroup().location
param vmSize string = 'Standard_D4s_v5'
param subnetId string
param userAssignedIdentityId string
param userAssignedIdentityClientId string
param adminUsername string = 'aegisadmin'

@secure()
@description('Local administrator password; supply it from Key Vault with az.getSecret in a .bicepparam file.')
param adminPassword string

param keyVaultName string
param sqlServerName string
param sqlDatabaseName string
param tenantId string = tenant().tenantId
param apiAudience string

@description('Run install-service.ps1 after deployment. Requires the published package at publishedPath on the VM.')
param runInstall bool = false
param publishedPath string = 'C:\\Aegis\\app'

resource nic 'Microsoft.Network/networkInterfaces@2024-05-01' = {
  name: '${namePrefix}-vm-nic'
  location: location
  properties: {
    ipConfigurations: [
      {
        name: 'ipconfig1'
        properties: {
          privateIPAllocationMethod: 'Dynamic'
          subnet: { id: subnetId }
        }
      }
    ]
  }
}

resource vm 'Microsoft.Compute/virtualMachines@2024-07-01' = {
  name: '${namePrefix}-vm'
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${userAssignedIdentityId}': {}
    }
  }
  properties: {
    hardwareProfile: { vmSize: vmSize }
    securityProfile: {
      securityType: 'TrustedLaunch'
      uefiSettings: {
        secureBootEnabled: true
        vTpmEnabled: true
      }
    }
    osProfile: {
      computerName: take('${namePrefix}vm', 15)
      adminUsername: adminUsername
      adminPassword: adminPassword
      windowsConfiguration: {
        enableAutomaticUpdates: true
        patchSettings: { patchMode: 'AutomaticByPlatform' }
      }
    }
    storageProfile: {
      imageReference: {
        publisher: 'MicrosoftWindowsServer'
        offer: 'WindowsServer'
        sku: '2025-datacenter-azure-edition'
        version: 'latest'
      }
      osDisk: {
        createOption: 'FromImage'
        managedDisk: { storageAccountType: 'Premium_LRS' }
      }
    }
    networkProfile: {
      networkInterfaces: [
        { id: nic.id }
      ]
    }
  }
}

resource install 'Microsoft.Compute/virtualMachines/runCommands@2024-07-01' = if (runInstall) {
  parent: vm
  name: 'install-aegis-service'
  location: location
  properties: {
    source: {
      script: loadTextContent('../windows-server/install-service.ps1')
    }
    parameters: [
      { name: 'PublishedPath', value: publishedPath }
      { name: 'SqlServer', value: '${sqlServerName}${environment().suffixes.sqlServerHostname}' }
      { name: 'SqlDatabase', value: sqlDatabaseName }
      { name: 'KeyVaultUri', value: 'https://${keyVaultName}${environment().suffixes.keyvaultDns}/' }
      { name: 'ManagedIdentityClientId', value: userAssignedIdentityClientId }
      { name: 'AuthenticationAuthority', value: '${environment().authentication.loginEndpoint}${tenantId}/v2.0' }
      { name: 'AuthenticationAudience', value: apiAudience }
      { name: 'AdvertisedIPAddress', value: nic.properties.ipConfigurations[0].properties.privateIPAddress }
    ]
    // install-service.ps1 always writes Aegis__GoalWorker__Enabled=false; there is no parameter to change it.
  }
}

output privateIPAddress string = nic.properties.ipConfigurations[0].properties.privateIPAddress
