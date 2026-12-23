param storageName string
param containerName string
param frontPrincipalId string
param relayPrincipalId string

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: storageName
}

resource service 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' existing = {
  parent: storage
  name: 'default'
}

resource drains 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' existing = {
  parent: service
  name: containerName
}

resource frontWriter 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(drains.id, frontPrincipalId, 'drain-writer')
  scope: drains
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'ba92f5b4-2d11-453d-a403-e96b0029c9fe')
    principalId: frontPrincipalId
    principalType: 'ServicePrincipal'
  }
}

resource relayWriter 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(drains.id, relayPrincipalId, 'drain-writer')
  scope: drains
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'ba92f5b4-2d11-453d-a403-e96b0029c9fe')
    principalId: relayPrincipalId
    principalType: 'ServicePrincipal'
  }
}
