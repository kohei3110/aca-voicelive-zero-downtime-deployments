param location string = resourceGroup().location
param environmentId string
param identityId string
param registryServer string
param image string

resource job 'Microsoft.App/jobs@2024-03-01' = {
  name: 'voice-poc-oom-probe'
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${identityId}': {}
    }
  }
  properties: {
    environmentId: environmentId
    configuration: {
      triggerType: 'Manual'
      replicaTimeout: 120
      replicaRetryLimit: 0
      manualTriggerConfig: {
        parallelism: 1
        replicaCompletionCount: 1
      }
      registries: [
        {
          server: registryServer
          identity: identityId
        }
      ]
    }
    template: {
      containers: [
        {
          name: 'oom-probe'
          image: image
          command: [
            'python'
            '/app/oom_worker.py'
          ]
          args: [
            '768'
          ]
          resources: {
            cpu: json('0.25')
            memory: '0.5Gi'
          }
        }
      ]
    }
  }
}

output jobName string = job.name
