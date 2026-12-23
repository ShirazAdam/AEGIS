// AEGIS API/silo host on Azure Container Instances (Windows). Placeholders only; secrets are passed as secure
// parameters resolved from Key Vault at deployment time (see aci.bicepparam), never stored in this file.
// Constraints verified in Microsoft Learn:
//  - ACI Windows supports Windows Server 2019 base images only, so use deploy/docker/Dockerfile.windows-selfcontained
//    with WINDOWS_BASE_IMAGE=mcr.microsoft.com/windows/servercore:ltsc2019 (.NET 11 on 2019 is unverified).
//  - Windows container groups in a virtual network cannot reach the managed identity endpoint, and the Windows
//    endpoint (IDENTITY_ENDPOINT with a 'secret' header) is not used by Azure.Identity. Silos must share a virtual
//    network, so in-container managed identity is not used: SQL and the application secrets arrive as secure
//    environment variables. The identity below is used only by ACI itself to pull from the registry.
//  - Ports 20000-30000 are reserved, so the Orleans gateway moves from 30000 to 11112.
// Deploy one container group per silo (instanceCount) into the same subnet and SQL membership table.
// Validate offline: az bicep build --file deploy/bicep/aci.bicep --stdout > NUL

param namePrefix string = 'aegis'
param location string = resourceGroup().location

@minValue(1)
param instanceCount int = 2

param containerImage string = '<registry>.azurecr.io/aegis-api:<tag>-sc2019'
param registryServer string = '<registry>.azurecr.io'

@description('User-assigned identity with AcrPull on the registry (image pull only).')
param registryPullIdentityId string

@description('Subnet delegated to Microsoft.ContainerInstance/containerGroups.')
param subnetId string

param apiAudience string
param tenantId string = tenant().tenantId
param orleansClusterId string = 'aegis'
param orleansServiceId string = 'aegis'

@secure()
@description('SQL connection string (for example a SQL authentication login held in Key Vault).')
param executionGraphConnectionString string

@secure()
@description('Aegis:Internal:ScopeTicketSigningKey, base64, from Key Vault.')
param scopeTicketSigningKey string

@secure()
param agentSessionsKeyId string

@secure()
param agentSessionsKey string

resource groups 'Microsoft.ContainerInstance/containerGroups@2023-05-01' = [for i in range(0, instanceCount): {
  name: '${namePrefix}-silo-${i}'
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${registryPullIdentityId}': {}
    }
  }
  properties: {
    osType: 'Windows'
    restartPolicy: 'Always'
    sku: 'Standard'
    subnetIds: [
      { id: subnetId }
    ]
    ipAddress: {
      type: 'Private'
      ports: [
        { port: 8080, protocol: 'TCP' }
        { port: 11111, protocol: 'TCP' }
        { port: 11112, protocol: 'TCP' }
      ]
    }
    imageRegistryCredentials: [
      {
        server: registryServer
        identity: registryPullIdentityId
      }
    ]
    containers: [
      {
        name: 'aegis-api'
        properties: {
          image: containerImage
          resources: {
            requests: {
              cpu: 2
              memoryInGB: 4
            }
          }
          ports: [
            { port: 8080, protocol: 'TCP' }
            { port: 11111, protocol: 'TCP' }
            { port: 11112, protocol: 'TCP' }
          ]
          environmentVariables: [
            { name: 'ConnectionStrings__ExecutionGraph', secureValue: executionGraphConnectionString }
            { name: 'Aegis__Internal__ScopeTicketSigningKey', secureValue: scopeTicketSigningKey }
            { name: 'Aegis__AgentSessions__KeyId', secureValue: agentSessionsKeyId }
            { name: 'Aegis__AgentSessions__Key', secureValue: agentSessionsKey }
            { name: 'Aegis__Authentication__Authority', value: '${environment().authentication.loginEndpoint}${tenantId}/v2.0' }
            { name: 'Aegis__Authentication__Audience', value: apiAudience }
            { name: 'Orleans__ClusterId', value: orleansClusterId }
            { name: 'Orleans__ServiceId', value: orleansServiceId }
            { name: 'Orleans__Endpoints__SiloPort', value: '11111' }
            { name: 'Orleans__Endpoints__GatewayPort', value: '11112' }
            { name: 'Aegis__GoalWorker__Enabled', value: 'false' }
          ]
          livenessProbe: {
            httpGet: {
              path: '/health/live'
              port: 8080
              scheme: 'http'
            }
            initialDelaySeconds: 60
            periodSeconds: 20
            failureThreshold: 3
          }
          readinessProbe: {
            httpGet: {
              path: '/health/ready'
              port: 8080
              scheme: 'http'
            }
            initialDelaySeconds: 30
            periodSeconds: 10
            failureThreshold: 3
          }
        }
      }
    ]
  }
}]

output containerGroupNames array = [for i in range(0, instanceCount): groups[i].name]
