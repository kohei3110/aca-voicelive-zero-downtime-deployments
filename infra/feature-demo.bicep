param location string = resourceGroup().location
param registryName string
param storageName string
param voiceName string
param operatorPrincipalId string
param appConfigName string = 'voice-flags-${uniqueString(resourceGroup().id)}'
param frontIdentityName string = 'voice-feature-front-identity'
param relayIdentityName string = 'voice-feature-relay-identity'

var tags = {
  purpose: 'appconfig-feature-demo'
}

resource registry 'Microsoft.ContainerRegistry/registries@2023-07-01' existing = {
  name: registryName
}

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: storageName
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' existing = {
  parent: storage
  name: 'default'
}

resource conversations 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: 'feature-demo-conversations'
  properties: {
    publicAccess: 'None'
  }
}

resource drains 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: 'revision-drains'
  properties: {
    publicAccess: 'None'
  }
}

module drainRoles './drain-roles.bicep' = {
  name: 'feature-demo-drain-roles'
  params: {
    storageName: storage.name
    containerName: drains.name
    frontPrincipalId: frontIdentity.properties.principalId
    relayPrincipalId: relayIdentity.properties.principalId
  }
}

resource voice 'Microsoft.CognitiveServices/accounts@2023-05-01' existing = {
  name: voiceName
}

resource frontIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: frontIdentityName
  location: location
  tags: tags
}

resource relayIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: relayIdentityName
  location: location
  tags: tags
}

resource configuration 'Microsoft.AppConfiguration/configurationStores@2024-06-01' = {
  name: appConfigName
  location: location
  tags: tags
  sku: {
    name: 'Standard'
  }
  properties: {
    disableLocalAuth: true
    publicNetworkAccess: 'Enabled'
    softDeleteRetentionInDays: 7
  }
}

resource frontPull 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(registry.id, frontIdentity.id, 'acrpull')
  scope: registry
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7f951dda-4ed3-4680-a7ca-43fe172d538d')
    principalId: frontIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource relayPull 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(registry.id, relayIdentity.id, 'acrpull')
  scope: registry
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7f951dda-4ed3-4680-a7ca-43fe172d538d')
    principalId: relayIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource flagReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(configuration.id, frontIdentity.id, 'flag-reader')
  scope: configuration
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '516239f1-63e1-4d78-a4de-a74fb236a071')
    principalId: frontIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource flagOperator 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(configuration.id, operatorPrincipalId, 'flag-owner')
  scope: configuration
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '5ae67dd6-50cb-40e7-96ff-dc2bfa4b606b')
    principalId: operatorPrincipalId
    principalType: 'User'
  }
}

resource conversationWriter 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(conversations.id, relayIdentity.id, 'conversation-writer')
  scope: conversations
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'ba92f5b4-2d11-453d-a403-e96b0029c9fe')
    principalId: relayIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource voiceUser 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(voice.id, relayIdentity.id, 'cognitive-user')
  scope: voice
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'a97b65f3-24c7-4388-baec-2e87135dc908')
    principalId: relayIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource inferenceUser 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(voice.id, relayIdentity.id, 'foundry-user')
  scope: voice
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '53ca6127-db72-4b80-b1b0-d745d6d5456d')
    principalId: relayIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

output appConfigName string = configuration.name
output appConfigEndpoint string = configuration.properties.endpoint
output appConfigId string = configuration.id
output frontIdentityId string = frontIdentity.id
output frontIdentityClientId string = frontIdentity.properties.clientId
output relayIdentityId string = relayIdentity.id
output relayIdentityClientId string = relayIdentity.properties.clientId
output registryServer string = registry.properties.loginServer
output storageUrl string = storage.properties.primaryEndpoints.blob
output voiceEndpoint string = voice.properties.endpoint
