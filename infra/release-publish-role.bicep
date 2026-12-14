param registryName string
param principalId string

resource registry 'Microsoft.ContainerRegistry/registries@2023-07-01' existing = {
  name: registryName
}

resource registryRead 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: guid(registry.id, 'voice-release-registry-read')
  properties: {
    roleName: 'voice-release-registry-read-${uniqueString(registry.id)}'
    description: 'Read the registry configuration needed for Azure CLI registry login.'
    type: 'CustomRole'
    assignableScopes: [resourceGroup().id]
    permissions: [
      {
        actions: ['Microsoft.ContainerRegistry/registries/read']
        notActions: []
      }
    ]
  }
}

resource publish 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(registry.id, principalId, 'voice-release-publish')
  scope: registry
  properties: {
    principalId: principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '8311e382-0749-4cb8-b61a-304f252e45ec')
  }
}

resource readRegistry 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(registry.id, principalId, 'voice-release-registry-read')
  scope: registry
  properties: {
    principalId: principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: registryRead.id
  }
}
