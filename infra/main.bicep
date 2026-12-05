targetScope = 'subscription'

param location string = 'japaneast'
param resourceGroupName string

resource group 'Microsoft.Resources/resourceGroups@2022-09-01' = {
  name: resourceGroupName
  location: location
  tags: {
    purpose: 'aca-voicelive-poc'
  }
}

module resources './resources.bicep' = {
  name: 'voice-poc-resources'
  scope: group
  params: {
    location: location
  }
}

output registryName string = resources.outputs.registryName
output identityId string = resources.outputs.identityId
output identityClientId string = resources.outputs.identityClientId
output storageUrl string = resources.outputs.storageUrl
output voiceEndpoint string = resources.outputs.voiceEndpoint
output environmentName string = resources.outputs.environmentName
