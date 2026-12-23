param location string = resourceGroup().location
param environmentId string
param environmentDomain string
param frontIdentityId string
param frontIdentityClientId string
param relayIdentityId string
param relayIdentityClientId string
param registryServer string
param frontImage string
param relayImage string
param appConfigEndpoint string
param storageUrl string
param voiceEndpoint string
param voiceModel string = 'gpt-realtime-2.1-mini'
param frontName string = 'voice-feature-front'
param relayName string = 'voice-feature-relay'
param frontRevisionSuffix string = 'v1'
param relayRevisionSuffix string = 'v1'
@allowed(['legacy', 'stg', 'prod'])
param releaseEnvironment string = 'legacy'
@minValue(1)
param minReplicas int = 1
@minValue(1)
param maxReplicas int = 2
@secure()
param testToken string
@secure()
param releaseUsers string = ''

var tags = {
  purpose: 'appconfig-feature-demo'
}
var relayUrl = 'https://${relayName}.internal.${environmentDomain}'
var managedRelease = releaseEnvironment != 'legacy'
var releaseEnv = managedRelease ? [{ name: 'RELEASE_ENVIRONMENT', value: releaseEnvironment }] : []

resource relay 'Microsoft.App/containerApps@2024-03-01' = {
  name: relayName
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${relayIdentityId}': {}
    }
  }
  properties: {
    managedEnvironmentId: environmentId
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Multiple'
      ingress: {
        external: false
        allowInsecure: false
        targetPort: 8080
        transport: 'auto'
        traffic: managedRelease ? [
          { revisionName: '${relayName}--${relayRevisionSuffix}', weight: 100 }
        ] : [{ latestRevision: true, weight: 100 }]
      }
      registries: [
        { server: registryServer, identity: relayIdentityId }
      ]
      secrets: [
        { name: 'test-token', value: testToken }
      ]
    }
    template: {
      revisionSuffix: relayRevisionSuffix
      containers: [
        {
          name: 'relay'
          image: relayImage
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: concat([
            { name: 'APP_MODE', value: 'relay' }
            { name: 'FEATURE_DEMO_ENABLED', value: 'true' }
            { name: 'AZURE_CLIENT_ID', value: relayIdentityClientId }
            { name: 'STORAGE_URL', value: storageUrl }
            { name: 'DRAIN_STORAGE_URL', value: storageUrl }
            { name: 'CONVERSATION_CONTAINER', value: 'feature-demo-conversations' }
            { name: 'VOICE_ENDPOINT', value: voiceEndpoint }
            { name: 'VOICE_MODEL', value: voiceModel }
            { name: 'VOICE_LANGUAGE', value: 'ja-JP' }
            { name: 'VOICE_NAME', value: 'ja-JP-NanamiNeural' }
            { name: 'VOICE_INSTRUCTIONS', value: '日本語で簡潔に回答してください。架空のカスタマーサポートのデモです。会話で伝えられた内容を覚えてください。' }
            { name: 'TEST_TOKEN', secretRef: 'test-token' }
          ], releaseEnv)
          probes: [
            {
              type: 'Startup'
              httpGet: { path: '/health', port: 8080 }
              periodSeconds: 5
              failureThreshold: 60
            }
            {
              type: 'Readiness'
              httpGet: { path: '/ready', port: 8080 }
              initialDelaySeconds: 2
              periodSeconds: 5
            }
          ]
        }
      ]
      scale: {
        minReplicas: minReplicas
        maxReplicas: maxReplicas
      }
    }
  }
}

resource front 'Microsoft.App/containerApps@2024-03-01' = {
  name: frontName
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${frontIdentityId}': {}
    }
  }
  properties: {
    managedEnvironmentId: environmentId
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Multiple'
      ingress: {
        external: true
        allowInsecure: false
        targetPort: 8080
        transport: 'auto'
        traffic: [
          {
            revisionName: '${frontName}--${frontRevisionSuffix}'
            label: 'baseline'
            weight: 100
          }
        ]
      }
      registries: [
        { server: registryServer, identity: frontIdentityId }
      ]
      secrets: concat([
        { name: 'test-token', value: testToken }
      ], managedRelease ? [{ name: 'release-users', value: releaseUsers }] : [])
    }
    template: {
      revisionSuffix: frontRevisionSuffix
      containers: [
        {
          name: 'front'
          image: frontImage
          resources: {
            cpu: json('0.25')
            memory: '0.5Gi'
          }
          env: concat([
            { name: 'APP_MODE', value: 'front' }
            { name: 'FEATURE_DEMO_ENABLED', value: 'true' }
            { name: 'AZURE_CLIENT_ID', value: frontIdentityClientId }
            { name: 'RELAY_URL', value: managedRelease ? 'https://${relay.properties.latestRevisionFqdn}' : relayUrl }
            { name: 'DRAIN_STORAGE_URL', value: storageUrl }
            { name: 'APPCONFIG_ENDPOINT', value: appConfigEndpoint }
            { name: 'FEATURE_REFRESH_SECONDS', value: '5' }
            { name: 'TEST_TOKEN', secretRef: 'test-token' }
          ], releaseEnv, managedRelease ? [{ name: 'RELEASE_USERS', secretRef: 'release-users' }] : [])
          probes: [
            {
              type: 'Readiness'
              httpGet: { path: '/ready', port: 8080 }
              initialDelaySeconds: 5
              periodSeconds: 5
            }
            {
              type: 'Startup'
              httpGet: { path: '/health', port: 8080 }
              periodSeconds: 5
              failureThreshold: 60
            }
          ]
        }
      ]
      scale: {
        minReplicas: minReplicas
        maxReplicas: maxReplicas
      }
    }
  }
}

output frontUrl string = 'https://${front.properties.configuration.ingress.fqdn}'
output relayUrl string = relayUrl
output baselineRevision string = '${frontName}--${frontRevisionSuffix}'
