// FE / BFF / BE の Container Apps。foundation.bicep の後に、プライベート GHCR へイメージを push してから実行する。
// 初回の構築専用。以降のリリースは Zdd.Ctl（az containerapp で新リビジョン作成 → トラフィック移行 → drain）で行う。
// このテンプレートを再実行すると、BFF / BE のトラフィック配分が初期リビジョンに戻る。
targetScope = 'resourceGroup'

param location string = resourceGroup().location

param environmentName string
param identityId string
param identityClientId string
param ghcrImageNamespace string
param ghcrUsername string
@secure()
param ghcrToken string
param voiceEndpoint string
param tableEndpoint string

@description('イメージのタグ。FE / BFF / BE のイメージは ghcr.io/<namespace>/zdd-fe など。')
param imageTag string = 'v1'

@description('BFF / BE の初期リビジョン名の後ろ（<app>--<suffix>）。')
param initialRevisionSuffix string = 'v1'

@secure()
param tokenSigningKey string
@secure()
param demoToken string
@secure()
param internalKey string
@secure()
param adminKey string

@description('Voice Live の 1 セッションの最大時間（秒）。デモでは短くして、60 分上限のロールオーバーを再現する。')
param sessionMaxSeconds int = 600

@description('上限の何秒前に移行を始めるか。')
param rolloverLeadSeconds int = 420

@description('SIGTERM 後に既存セッションの移行を待つ秒数。terminationGracePeriodSeconds より短くする。')
param shutdownWaitSeconds int = 100

param backendReplicas int = 2

resource acaEnvironment 'Microsoft.App/managedEnvironments@2024-03-01' existing = {
  name: environmentName
}

var domain = acaEnvironment.properties.defaultDomain
var feUrl = 'https://fe.${domain}'
var bffUrl = 'https://bff.${domain}'
var beUrl = 'https://be.internal.${domain}'
var registryServer = 'ghcr.io'

var registries = [
  {
    server: registryServer
    username: ghcrUsername
    passwordSecretRef: 'ghcr-token'
  }
]

var identityBlock = {
  type: 'UserAssigned'
  userAssignedIdentities: {
    '${identityId}': {}
  }
}

var secrets = [
  { name: 'token-signing-key', value: tokenSigningKey }
  { name: 'demo-token', value: demoToken }
  { name: 'internal-key', value: internalKey }
  { name: 'admin-key', value: adminKey }
  { name: 'ghcr-token', value: ghcrToken }
]

var backendEnv = [
  { name: 'AZURE_CLIENT_ID', value: identityClientId }
  { name: 'VOICELIVE_ENDPOINT', value: voiceEndpoint }
  { name: 'STORAGE_TABLE_ENDPOINT', value: tableEndpoint }
  { name: 'TOKEN_SIGNING_KEY', secretRef: 'token-signing-key' }
  { name: 'DEMO_TOKEN', secretRef: 'demo-token' }
  { name: 'INTERNAL_KEY', secretRef: 'internal-key' }
  { name: 'ADMIN_KEY', secretRef: 'admin-key' }
  { name: 'SESSION_MAX_SECONDS', value: string(sessionMaxSeconds) }
  { name: 'ROLLOVER_LEAD_SECONDS', value: string(rolloverLeadSeconds) }
  { name: 'SHUTDOWN_WAIT_SECONDS', value: string(shutdownWaitSeconds) }
  { name: 'APP_VERSION', value: imageTag }
]

var probes = [
  {
    type: 'Startup'
    httpGet: { path: '/health', port: 8080 }
    periodSeconds: 3
    failureThreshold: 20
  }
  {
    type: 'Liveness'
    httpGet: { path: '/health', port: 8080 }
    periodSeconds: 10
    failureThreshold: 3
  }
  {
    // drain 中と SIGTERM 後は 503 を返し、新しい接続の振り分け先から外れる。
    type: 'Readiness'
    httpGet: { path: '/ready', port: 8080 }
    periodSeconds: 5
    failureThreshold: 2
  }
]

resource fe 'Microsoft.App/containerApps@2024-03-01' = {
  name: 'fe'
  location: location
  properties: {
    environmentId: acaEnvironment.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      registries: registries
      secrets: secrets
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
      }
    }
    template: {
      containers: [
        {
          name: 'fe'
          image: '${registryServer}/${ghcrImageNamespace}/zdd-fe:${imageTag}'
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: [
            { name: 'BFF_BASE_URL', value: bffUrl }
            { name: 'FE_VERSION', value: imageTag }
          ]
          probes: [
            { type: 'Liveness', httpGet: { path: '/health', port: 8080 }, periodSeconds: 10 }
            { type: 'Readiness', httpGet: { path: '/ready', port: 8080 }, periodSeconds: 5 }
          ]
        }
      ]
      scale: { minReplicas: 1, maxReplicas: 1 }
    }
  }
}

resource be 'Microsoft.App/containerApps@2024-03-01' = {
  name: 'be'
  location: location
  identity: identityBlock
  properties: {
    environmentId: acaEnvironment.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Multiple'
      maxInactiveRevisions: 5
      registries: registries
      secrets: secrets
      ingress: {
        external: false
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
        traffic: [
          { revisionName: 'be--${initialRevisionSuffix}', weight: 100 }
        ]
      }
    }
    template: {
      revisionSuffix: initialRevisionSuffix
      terminationGracePeriodSeconds: 120
      containers: [
        {
          name: 'be'
          image: '${registryServer}/${ghcrImageNamespace}/zdd-be:${imageTag}'
          resources: { cpu: json('0.5'), memory: '1Gi' }
          env: backendEnv
          probes: probes
        }
      ]
      scale: { minReplicas: backendReplicas, maxReplicas: backendReplicas }
    }
  }
}

resource bff 'Microsoft.App/containerApps@2024-03-01' = {
  name: 'bff'
  location: location
  identity: identityBlock
  properties: {
    environmentId: acaEnvironment.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Multiple'
      maxInactiveRevisions: 5
      registries: registries
      secrets: secrets
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
        traffic: [
          { revisionName: 'bff--${initialRevisionSuffix}', weight: 100 }
        ]
      }
    }
    template: {
      revisionSuffix: initialRevisionSuffix
      terminationGracePeriodSeconds: 120
      containers: [
        {
          name: 'bff'
          image: '${registryServer}/${ghcrImageNamespace}/zdd-bff:${imageTag}'
          resources: { cpu: json('0.5'), memory: '1Gi' }
          env: concat(backendEnv, [
            { name: 'BE_BASE_URL', value: beUrl }
            { name: 'FE_ORIGIN', value: feUrl }
          ])
          probes: probes
        }
      ]
      scale: { minReplicas: backendReplicas, maxReplicas: backendReplicas }
    }
  }
}

output feUrl string = feUrl
output bffUrl string = bffUrl
output beUrl string = beUrl
