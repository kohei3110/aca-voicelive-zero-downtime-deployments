param jobName string
param backendAppName string
param registryName string
param storageName string
param githubPrincipalId string
param jobPrincipalId string

resource job 'Microsoft.App/jobs@2025-07-01' existing = {
  name: jobName
}
resource backend 'Microsoft.App/containerApps@2025-07-01' existing = {
  name: backendAppName
}
resource registry 'Microsoft.ContainerRegistry/registries@2023-07-01' existing = {
  name: registryName
}
resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: storageName
}
resource blobs 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' existing = {
  parent: storage
  name: 'default'
}
resource drains 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' existing = {
  parent: blobs
  name: 'revision-drains'
}

resource jobOperator 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: guid(resourceGroup().id, job.id, 'deployment-job-operator')
  properties: {
    roleName: '${jobName}-start-${uniqueString(resourceGroup().id)}'
    description: 'Start and observe the private deployment Job. Starting this Job is a privileged deployment operation.'
    type: 'CustomRole'
    assignableScopes: [resourceGroup().id]
    permissions: [
      {
        actions: [
          'Microsoft.App/jobs/read'
          'Microsoft.App/jobs/start/action'
          'Microsoft.App/jobs/executions/read'
          'Microsoft.App/jobs/execution/read'
        ]
        notActions: []
      }
    ]
  }
}

resource backendOperator 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: guid(resourceGroup().id, backend.id, 'backend-deployment-operator')
  properties: {
    roleName: '${jobName}-backend-${uniqueString(resourceGroup().id)}'
    description: 'Deploy templates, set traffic, inspect and retire backend revisions.'
    type: 'CustomRole'
    assignableScopes: [resourceGroup().id]
    permissions: [
      {
        actions: [
          'Microsoft.App/containerApps/read'
          'Microsoft.App/containerApps/write'
          'Microsoft.App/containerApps/revisions/read'
          'Microsoft.App/containerApps/revisions/deactivate/action'
        ]
        notActions: []
      }
    ]
  }
}

resource githubStart 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(job.id, githubPrincipalId, jobOperator.id)
  scope: job
  properties: {
    principalId: githubPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: jobOperator.id
  }
}

resource githubPush 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(registry.id, githubPrincipalId, 'deployment-acr-push')
  scope: registry
  properties: {
    principalId: githubPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '8311e382-0749-4cb8-b61a-304f252e45ec')
  }
}

resource backendWrite 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(backend.id, jobPrincipalId, backendOperator.id)
  scope: backend
  properties: {
    principalId: jobPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: backendOperator.id
  }
}

resource drainWrite 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(drains.id, jobPrincipalId, 'deployment-drain-write')
  scope: drains
  properties: {
    principalId: jobPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'ba92f5b4-2d11-453d-a403-e96b0029c9fe')
  }
}
