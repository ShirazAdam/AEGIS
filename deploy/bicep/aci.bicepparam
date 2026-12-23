// Parameters for aci.bicep. Secrets are Key Vault references resolved by Azure Resource Manager at deployment time;
// the deploying principal needs Microsoft.KeyVault/vaults/deploy/action and the vault must allow template deployment.
// Validate offline: az bicep build-params --file deploy/bicep/aci.bicepparam --stdout > NUL
using './aci.bicep'

param registryPullIdentityId = '/subscriptions/<subscription-id>/resourceGroups/<resource-group>/providers/Microsoft.ManagedIdentity/userAssignedIdentities/<identity-name>'
param subnetId = '/subscriptions/<subscription-id>/resourceGroups/<resource-group>/providers/Microsoft.Network/virtualNetworks/<vnet>/subnets/<aci-subnet>'
param apiAudience = '<api-application-id-uri>'

param executionGraphConnectionString = az.getSecret('<subscription-id>', '<key-vault-resource-group>', '<key-vault-name>', 'ConnectionStrings--ExecutionGraph')
param scopeTicketSigningKey = az.getSecret('<subscription-id>', '<key-vault-resource-group>', '<key-vault-name>', 'Aegis--Internal--ScopeTicketSigningKey')
param agentSessionsKeyId = az.getSecret('<subscription-id>', '<key-vault-resource-group>', '<key-vault-name>', 'Aegis--AgentSessions--KeyId')
param agentSessionsKey = az.getSecret('<subscription-id>', '<key-vault-resource-group>', '<key-vault-name>', 'Aegis--AgentSessions--Key')
