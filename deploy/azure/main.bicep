targetScope = 'resourceGroup'

@description('Short prefix for every resource name.')
@minLength(3)
@maxLength(12)
param prefix string = 'lab'

param location string = resourceGroup().location

@description('Image tag published by the images workflow.')
param imageTag string = 'latest'

@description('Registry path of the published images, without the service name.')
param imagePrefix string = 'ghcr.io/hengtan/event-sourcing-lab'

param postgresAdminLogin string = 'labadmin'

@secure()
param postgresAdminPassword string

@description('At least 32 bytes. Generate with: openssl rand -base64 48')
@secure()
@minLength(32)
param authSigningKey string

var suffix = uniqueString(resourceGroup().id)
var topics = [
  'orders'
  'inventory'
  'payments'
  'invoices'
  'notifications'
]

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: '${prefix}-id-${suffix}'
  location: location
}

resource logs 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: '${prefix}-logs-${suffix}'
  location: location
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
  }
}

resource vault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: '${prefix}kv${suffix}'
  location: location
  properties: {
    tenantId: subscription().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enableSoftDelete: true
    enablePurgeProtection: true
    publicNetworkAccess: 'Enabled'
  }
}

resource signingKey 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: vault
  name: 'auth-signing-key'
  properties: {
    value: authSigningKey
  }
}

var keyVaultSecretsUser = '4633458b-17de-408a-b874-0445c86b69e6'
resource secretsRead 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: vault
  name: guid(vault.id, identity.id, keyVaultSecretsUser)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', keyVaultSecretsUser)
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource serviceBus 'Microsoft.ServiceBus/namespaces@2022-10-01-preview' = {
  name: '${prefix}-sb-${suffix}'
  location: location
  sku: { name: 'Standard', tier: 'Standard' }
  properties: {
    disableLocalAuth: true
    minimumTlsVersion: '1.2'
  }
}

resource topic 'Microsoft.ServiceBus/namespaces/topics@2022-10-01-preview' = [for name in topics: {
  parent: serviceBus
  name: 'lab.${name}'
  properties: {
    requiresDuplicateDetection: true
    duplicateDetectionHistoryTimeWindow: 'PT10M'
    defaultMessageTimeToLive: 'P7D'
  }
}]

resource subscription 'Microsoft.ServiceBus/namespaces/topics/subscriptions@2022-10-01-preview' = [for (name, i) in topics: {
  parent: topic[i]
  name: 'ledger'
  properties: {
    maxDeliveryCount: 5
    deadLetteringOnMessageExpiration: true
    lockDuration: 'PT1M'
  }
}]

var serviceBusDataSender = '69a216fc-b8fb-44d8-bc22-1f3c2cd27a39'
var serviceBusDataReceiver = '4f6d3b9b-027b-4f4d-a68c-f9ee9a2a1e7f'
resource busSend 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: serviceBus
  name: guid(serviceBus.id, identity.id, serviceBusDataSender)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', serviceBusDataSender)
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}
resource busReceive 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: serviceBus
  name: guid(serviceBus.id, identity.id, serviceBusDataReceiver)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', serviceBusDataReceiver)
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource postgres 'Microsoft.DBforPostgreSQL/flexibleServers@2024-08-01' = {
  name: '${prefix}-pg-${suffix}'
  location: location
  sku: { name: 'Standard_B1ms', tier: 'Burstable' }
  properties: {
    version: '16'
    administratorLogin: postgresAdminLogin
    administratorLoginPassword: postgresAdminPassword
    storage: { storageSizeGB: 32 }
    backup: { backupRetentionDays: 14, geoRedundantBackup: 'Disabled' }
    highAvailability: { mode: 'Disabled' }
  }
}

resource ledgerDb 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2024-08-01' = {
  parent: postgres
  name: 'ledger'
}

resource environment 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: '${prefix}-env-${suffix}'
  location: location
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logs.properties.customerId
        sharedKey: logs.listKeys().primarySharedKey
      }
    }
  }
}

resource ledger 'Microsoft.App/containerApps@2024-03-01' = {
  name: '${prefix}-ledger'
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${identity.id}': {} }
  }
  properties: {
    managedEnvironmentId: environment.id
    configuration: {
      ingress: { external: false, targetPort: 8080, transport: 'http' }
      secrets: [
        { name: 'auth-signing-key', keyVaultUrl: signingKey.properties.secretUri, identity: identity.id }
        { name: 'postgres-connection', value: 'Host=${postgres.properties.fullyQualifiedDomainName};Database=ledger;Username=${postgresAdminLogin};Password=${postgresAdminPassword};SSL Mode=Require' }
      ]
    }
    template: {
      containers: [
        {
          name: 'ledger'
          image: '${imagePrefix}/ledger:${imageTag}'
          resources: { cpu: json('0.5'), memory: '1Gi' }
          env: [
            { name: 'Auth__SigningKey', secretRef: 'auth-signing-key' }
            { name: 'Broker__Provider', value: 'ServiceBus' }
            { name: 'Postgres__ConnectionString', secretRef: 'postgres-connection' }
          ]
          probes: [
            { type: 'Readiness', httpGet: { path: '/health', port: 8080 } }
            { type: 'Liveness', httpGet: { path: '/health', port: 8080 } }
          ]
        }
      ]
      scale: { minReplicas: 1, maxReplicas: 3 }
    }
  }
  dependsOn: [ secretsRead ]
}

resource agentTools 'Microsoft.App/containerApps@2024-03-01' = {
  name: '${prefix}-agenttools'
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${identity.id}': {} }
  }
  properties: {
    managedEnvironmentId: environment.id
    configuration: {
      ingress: { external: false, targetPort: 8080, transport: 'http' }
      secrets: [
        { name: 'auth-signing-key', keyVaultUrl: signingKey.properties.secretUri, identity: identity.id }
      ]
    }
    template: {
      containers: [
        {
          name: 'agenttools'
          image: '${imagePrefix}/agenttools:${imageTag}'
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: [
            { name: 'Auth__SigningKey', secretRef: 'auth-signing-key' }
            { name: 'Ledger__BaseUrl', value: 'https://${ledger.properties.configuration.ingress.fqdn}' }
          ]
        }
      ]
      scale: { minReplicas: 1, maxReplicas: 1 }
    }
  }
}

output ledgerFqdn string = ledger.properties.configuration.ingress.fqdn
output serviceBusNamespace string = serviceBus.name
output keyVaultName string = vault.name
