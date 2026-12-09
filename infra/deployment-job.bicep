param location string = resourceGroup().location
param environmentId string
param registryName string
param registryServer string
param storageName string
param controllerImage string
param backendAppName string = 'voice-feature-relay'
param jobName string = 'voice-feature-deploy'
param githubRepository string = 'kohei3110/aca-voicelive-zero-downtime-deployments'
param githubEnvironment string = 'azure-feature-demo'

resource githubIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: '${jobName}-github'
  location: location
}

resource federation 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2023-01-31' = {
  parent: githubIdentity
  name: 'github-environment'
  properties: {
    issuer: 'https://token.actions.githubusercontent.com'
    subject: 'repo:${githubRepository}:environment:${githubEnvironment}'
    audiences: ['api://AzureADTokenExchange']
  }
}

resource jobIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: '${jobName}-identity'
  location: location
}

module pull './deployment-job-pull.bicep' = {
  name: '${jobName}-pull'
  params: {
    registryName: registryName
    jobPrincipalId: jobIdentity.properties.principalId
  }
}

resource job 'Microsoft.App/jobs@2025-07-01' = {
  name: jobName
  location: location
  dependsOn: [pull]
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${jobIdentity.id}': {}
    }
  }
  properties: {
    environmentId: environmentId
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Manual'
      replicaTimeout: 3000
      replicaRetryLimit: 0
      manualTriggerConfig: {
        parallelism: 1
        replicaCompletionCount: 1
      }
      registries: [
        { server: registryServer, identity: jobIdentity.id }
      ]
    }
    template: {
      containers: [
        {
          name: 'deployer'
          image: controllerImage
          command: ['/opt/deployer/bin/python', '/app/deploy_backend.py']
          // A start request must supply an immutable image and release suffix.
          args: []
          env: [
            { name: 'AZURE_CLIENT_ID', value: jobIdentity.properties.clientId }
            { name: 'DEPLOY_SUBSCRIPTION', value: subscription().subscriptionId }
            { name: 'DEPLOY_GROUP', value: resourceGroup().name }
            { name: 'DEPLOY_APP', value: backendAppName }
            { name: 'DRAIN_STORAGE_URL', value: 'https://${storageName}.blob.${environment().suffixes.storage}/' }
            { name: 'REGISTRY_SERVER', value: registryServer }
            { name: 'AZURE_DEFAULTS_GROUP', value: '' }
          ]
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
        }
      ]
    }
  }
}

module roles './deployment-job-roles.bicep' = {
  name: '${jobName}-roles'
  params: {
    jobName: job.name
    backendAppName: backendAppName
    registryName: registryName
    storageName: storageName
    githubPrincipalId: githubIdentity.properties.principalId
    jobPrincipalId: jobIdentity.properties.principalId
  }
}

output githubClientId string = githubIdentity.properties.clientId
output tenantId string = subscription().tenantId
output subscriptionId string = subscription().subscriptionId
output deploymentJobName string = job.name
output deploymentIdentityClientId string = jobIdentity.properties.clientId
