param location string = resourceGroup().location
@allowed(['stg', 'prod'])
param releaseEnvironment string
param endpointSubnetId string
param blobPrivateDnsZoneId string

var suffix = uniqueString(subscription().id, resourceGroup().id)
var storageName = 'voicest${suffix}'
var voiceName = 'voiceai${suffix}'

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: storageName
  location: location
  kind: 'StorageV2'
  sku: { name: 'Standard_LRS' }
  properties: {
    allowBlobPublicAccess: false
    allowSharedKeyAccess: false
    minimumTlsVersion: 'TLS1_2'
    publicNetworkAccess: 'Disabled'
    supportsHttpsTrafficOnly: true
  }
}

resource voice 'Microsoft.CognitiveServices/accounts@2023-05-01' = {
  name: voiceName
  location: location
  kind: 'AIServices'
  sku: { name: 'S0' }
  properties: {
    customSubDomainName: voiceName
    disableLocalAuth: true
    publicNetworkAccess: 'Enabled'
  }
}

resource endpoint 'Microsoft.Network/privateEndpoints@2024-05-01' = {
  name: 'voice-${releaseEnvironment}-blob-pe'
  location: location
  properties: {
    subnet: { id: endpointSubnetId }
    privateLinkServiceConnections: [
      {
        name: 'blob'
        properties: {
          privateLinkServiceId: storage.id
          groupIds: ['blob']
        }
      }
    ]
  }
}

resource endpointDns 'Microsoft.Network/privateEndpoints/privateDnsZoneGroups@2024-05-01' = {
  parent: endpoint
  name: 'default'
  properties: {
    privateDnsZoneConfigs: [
      {
        name: 'blob'
        properties: { privateDnsZoneId: blobPrivateDnsZoneId }
      }
    ]
  }
}

output storageName string = storage.name
output voiceName string = voice.name
