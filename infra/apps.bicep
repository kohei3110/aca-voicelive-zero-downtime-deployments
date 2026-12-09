param location string = resourceGroup().location
param environmentId string
param environmentDomain string
param identityId string
param identityClientId string
param registryServer string
param image string
param storageUrl string
param voiceEndpoint string
param voiceModel string = 'gpt-realtime-2.1-mini'
param relayName string = 'voice-poc-relay'
param frontName string = 'voice-poc-front'
@secure()
param testToken string

var relayUrl = 'https://${relayName}.internal.${environmentDomain}'

resource relay 'Microsoft.App/containerApps@2024-03-01' = {
  name: relayName
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${identityId}': {}
    }
  }
  properties: {
    managedEnvironmentId: environmentId
    configuration: {
      activeRevisionsMode: 'Multiple'
      ingress: {
        external: false
        targetPort: 8080
        transport: 'auto'
      }
      registries: [
        {
          server: registryServer
          identity: identityId
        }
      ]
    }
    template: {
      revisionSuffix: 'v1'
      containers: [
        {
          name: 'relay'
          image: image
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: [
            { name: 'APP_MODE', value: 'relay' }
            { name: 'AZURE_CLIENT_ID', value: identityClientId }
            { name: 'STORAGE_URL', value: storageUrl }
            { name: 'DRAIN_STORAGE_URL', value: storageUrl }
            { name: 'VOICE_ENDPOINT', value: voiceEndpoint }
            { name: 'VOICE_MODEL', value: voiceModel }
          ]
          probes: [
            {
              type: 'Readiness'
              httpGet: { path: '/ready', port: 8080 }
              initialDelaySeconds: 2
              periodSeconds: 10
            }
          ]
        }
      ]
      scale: {
        minReplicas: 1
        maxReplicas: 2
      }
    }
  }
}

resource front 'Microsoft.App/containerApps@2024-03-01' = {
  name: frontName
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${identityId}': {}
    }
  }
  properties: {
    managedEnvironmentId: environmentId
    configuration: {
      activeRevisionsMode: 'Multiple'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
      }
      registries: [
        {
          server: registryServer
          identity: identityId
        }
      ]
      secrets: [
        { name: 'test-token', value: testToken }
      ]
    }
    template: {
      revisionSuffix: 'v1'
      containers: [
        {
          name: 'front'
          image: image
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: [
            { name: 'APP_MODE', value: 'front' }
            { name: 'AZURE_CLIENT_ID', value: identityClientId }
            { name: 'RELAY_URL', value: relayUrl }
            { name: 'DRAIN_STORAGE_URL', value: storageUrl }
            { name: 'TEST_TOKEN', secretRef: 'test-token' }
          ]
          probes: [
            {
              type: 'Readiness'
              httpGet: { path: '/ready', port: 8080 }
              initialDelaySeconds: 2
              periodSeconds: 10
            }
          ]
        }
      ]
      scale: {
        minReplicas: 1
        maxReplicas: 2
      }
    }
  }
}

output frontUrl string = 'https://${front.properties.configuration.ingress.fqdn}'
output relayUrl string = relayUrl
