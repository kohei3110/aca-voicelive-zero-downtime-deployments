@allowed(['stg', 'prod'])
param releaseEnvironment string
param environmentId string
param environmentDomain string
param location string = resourceGroup().location
param registryName string
param registryResourceGroup string
param registrySubscriptionId string = subscription().subscriptionId
param storageName string
param voiceName string
param voiceModel string = 'gpt-realtime-2.1-mini'
param operatorPrincipalId string
@minLength(1)
param auditWorkspaceId string
param image string
param deployApps bool = true
param bootstrapSuffix string = 'bootstrap'
@minValue(1)
param minReplicas int = 1
@minValue(1)
param maxReplicas int = 2
@secure()
@minLength(32)
param relayToken string
@secure()
@minLength(1)
param releaseUsers string

var appPrefix = 'voice-${releaseEnvironment}'

module dependencies './feature-demo.bicep' = {
  name: '${appPrefix}-dependencies'
  params: {
    location: location
    registryName: registryName
    registryResourceGroup: registryResourceGroup
    registrySubscriptionId: registrySubscriptionId
    storageName: storageName
    voiceName: voiceName
    operatorPrincipalId: operatorPrincipalId
    auditWorkspaceId: auditWorkspaceId
    appConfigName: 'voice-${releaseEnvironment}-${uniqueString(resourceGroup().id)}'
    frontIdentityName: '${appPrefix}-front-identity'
    relayIdentityName: '${appPrefix}-relay-identity'
  }
}

module apps './feature-demo-apps.bicep' = if (deployApps) {
  name: '${appPrefix}-apps'
  params: {
    location: location
    environmentId: environmentId
    environmentDomain: environmentDomain
    frontName: '${appPrefix}-front'
    relayName: '${appPrefix}-relay'
    frontIdentityId: dependencies.outputs.frontIdentityId
    frontIdentityClientId: dependencies.outputs.frontIdentityClientId
    relayIdentityId: dependencies.outputs.relayIdentityId
    relayIdentityClientId: dependencies.outputs.relayIdentityClientId
    registryServer: dependencies.outputs.registryServer
    appConfigEndpoint: dependencies.outputs.appConfigEndpoint
    storageUrl: dependencies.outputs.storageUrl
    voiceEndpoint: dependencies.outputs.voiceEndpoint
    voiceModel: voiceModel
    frontImage: image
    relayImage: image
    frontRevisionSuffix: bootstrapSuffix
    relayRevisionSuffix: bootstrapSuffix
    releaseEnvironment: releaseEnvironment
    minReplicas: minReplicas
    maxReplicas: maxReplicas
    testToken: relayToken
    releaseUsers: releaseUsers
  }
}

output frontApp string = '${appPrefix}-front'
output relayApp string = '${appPrefix}-relay'
output frontUrl string = deployApps ? apps!.outputs.frontUrl : ''
output appConfigName string = dependencies.outputs.appConfigName
