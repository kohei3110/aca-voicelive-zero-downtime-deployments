targetScope = 'subscription'

@allowed(['stg', 'prod'])
param releaseEnvironment string
param location string
param resourceGroupName string
param environmentId string
param environmentDomain string
param registryName string
param registryResourceGroup string
param endpointSubnetId string
param blobPrivateDnsZoneId string
param operatorPrincipalId string
param auditWorkspaceId string
param image string
param deployApps bool = false
@secure()
param relayToken string
@secure()
param releaseUsers string

resource group 'Microsoft.Resources/resourceGroups@2022-09-01' = {
  name: resourceGroupName
  location: location
}

module foundation './release-foundation.bicep' = {
  name: 'voice-${releaseEnvironment}-foundation'
  scope: group
  params: {
    location: location
    releaseEnvironment: releaseEnvironment
    endpointSubnetId: endpointSubnetId
    blobPrivateDnsZoneId: blobPrivateDnsZoneId
  }
}

module app './release-environment.bicep' = {
  name: 'voice-${releaseEnvironment}-apps'
  scope: group
  params: {
    releaseEnvironment: releaseEnvironment
    location: location
    environmentId: environmentId
    environmentDomain: environmentDomain
    registryName: registryName
    registryResourceGroup: registryResourceGroup
    storageName: foundation.outputs.storageName
    voiceName: foundation.outputs.voiceName
    operatorPrincipalId: operatorPrincipalId
    auditWorkspaceId: auditWorkspaceId
    image: image
    deployApps: deployApps
    relayToken: relayToken
    releaseUsers: releaseUsers
  }
}

output frontUrl string = app.outputs.frontUrl
output appConfigName string = app.outputs.appConfigName
output storageName string = foundation.outputs.storageName
output voiceName string = foundation.outputs.voiceName
