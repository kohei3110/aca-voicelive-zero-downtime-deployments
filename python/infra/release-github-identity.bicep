param location string = resourceGroup().location
param registryName string
param registryResourceGroup string
param githubSubjectPrefix string
param frontAppName string = 'voice-stg-front'
param relayAppName string = 'voice-stg-relay'

resource publisher 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'voice-release-publisher'
  location: location
}

resource deployer 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'voice-stg-github-deployer'
  location: location
}

resource publisherFederation 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2023-01-31' = {
  parent: publisher
  name: 'github-voice-publish'
  properties: {
    issuer: 'https://token.actions.githubusercontent.com'
    subject: '${githubSubjectPrefix}:environment:voice-publish'
    audiences: ['api://AzureADTokenExchange']
  }
}

resource stagingFederation 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2023-01-31' = {
  parent: deployer
  name: 'github-stg'
  properties: {
    issuer: 'https://token.actions.githubusercontent.com'
    subject: '${githubSubjectPrefix}:environment:stg'
    audiences: ['api://AzureADTokenExchange']
  }
}

module publisherRole './release-publish-role.bicep' = {
  name: 'voice-release-acr-push'
  scope: resourceGroup(registryResourceGroup)
  params: {
    registryName: registryName
    principalId: publisher.properties.principalId
  }
}

resource appRole 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: guid(resourceGroup().id, 'voice-stg-github-deployer')
  properties: {
    roleName: 'voice-stg-github-deployer-${uniqueString(resourceGroup().id)}'
    description: 'Deploy and inspect revisions of the explicitly assigned Container Apps.'
    type: 'CustomRole'
    assignableScopes: [resourceGroup().id]
    permissions: [
      {
        actions: [
          'Microsoft.App/containerApps/read'
          'Microsoft.App/containerApps/write'
          'Microsoft.App/containerApps/revisions/read'
          'Microsoft.App/containerApps/revisions/replicas/read'
        ]
        notActions: []
      }
    ]
  }
}

resource front 'Microsoft.App/containerApps@2024-03-01' existing = {
  name: frontAppName
}
resource relay 'Microsoft.App/containerApps@2024-03-01' existing = {
  name: relayAppName
}

resource frontAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(front.id, deployer.id, appRole.id)
  scope: front
  properties: {
    principalId: deployer.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: appRole.id
  }
}
resource relayAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(relay.id, deployer.id, appRole.id)
  scope: relay
  properties: {
    principalId: deployer.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: appRole.id
  }
}

output publisherClientId string = publisher.properties.clientId
output deployerClientId string = deployer.properties.clientId
output tenantId string = subscription().tenantId
