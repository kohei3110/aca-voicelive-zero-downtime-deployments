targetScope = 'subscription'

param resourceGroupName string
param location string
param operatorPrincipalId string
param ghcrImageNamespace string
param ghcrUsername string
@secure()
param ghcrToken string
param imageTag string
param initialRevisionSuffix string
@secure()
param tokenSigningKey string
@secure()
param demoToken string
@secure()
param internalKey string
@secure()
param adminKey string
param sessionMaxSeconds int = 600
param rolloverLeadSeconds int = 420
param shutdownWaitSeconds int = 100
param backendReplicas int = 2

resource targetRg 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: resourceGroupName
  location: location
}

module foundation 'foundation.bicep' = {
  name: 'foundation'
  scope: targetRg
  params: {
    location: location
    operatorPrincipalId: operatorPrincipalId
  }
}

module apps 'apps.bicep' = {
  name: 'apps'
  scope: targetRg
  params: {
    location: location
    environmentName: foundation.outputs.environmentName
    identityId: foundation.outputs.identityId
    identityClientId: foundation.outputs.identityClientId
    ghcrImageNamespace: ghcrImageNamespace
    ghcrUsername: ghcrUsername
    ghcrToken: ghcrToken
    voiceEndpoint: foundation.outputs.voiceEndpoint
    tableEndpoint: foundation.outputs.tableEndpoint
    imageTag: imageTag
    initialRevisionSuffix: initialRevisionSuffix
    tokenSigningKey: tokenSigningKey
    demoToken: demoToken
    internalKey: internalKey
    adminKey: adminKey
    sessionMaxSeconds: sessionMaxSeconds
    rolloverLeadSeconds: rolloverLeadSeconds
    shutdownWaitSeconds: shutdownWaitSeconds
    backendReplicas: backendReplicas
  }
}

output feUrl string = apps.outputs.feUrl
output bffUrl string = apps.outputs.bffUrl
output beUrl string = apps.outputs.beUrl
