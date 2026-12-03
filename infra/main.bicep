// Squirrel capture path (DESIGN.md D8, D9, D10, D17). Deploy into the resource group rg-squirrel-prod.
// Every resource has no fixed monthly cost: SWA Free, Cosmos DB free tier, Storage pay per use.

@description('Region for all resources. SWA Free supports westeurope.')
param location string = resourceGroup().location

@description('Cosmos DB region. West Europe and North Europe refuse new accounts for this subscription (capacity), so use the nearest region that allows them.')
param cosmosLocation string = 'germanywestcentral'

@description('Users the API allows: comma-separated provider:userId entries with the SWA userId (Auth:AllowedUsers, docs/capture-contract.md). Empty denies everyone.')
param allowedUsers string

@description('Shared database throughput. The Cosmos DB free tier covers 1000 RU/s.')
@maxValue(1000)
param databaseThroughput int = 1000

var suffix = uniqueString(resourceGroup().id)
var databaseName = 'squirrel'
var containerName = 'items'
var queueName = 'captures'

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2025-04-15' = {
  name: 'cosmos-squirrel-${suffix}'
  location: cosmosLocation
  kind: 'GlobalDocumentDB'
  properties: {
    databaseAccountOfferType: 'Standard'
    enableFreeTier: true
    // Hard cap so the account can never bill beyond the free tier.
    capacity: {
      totalThroughputLimit: 1000
    }
    consistencyPolicy: {
      defaultConsistencyLevel: 'Session'
    }
    locations: [
      {
        locationName: cosmosLocation
        failoverPriority: 0
        isZoneRedundant: false
      }
    ]
    minimalTlsVersion: 'Tls12'
    // Managed Functions have no managed identity (D17), so the API uses the account key.
    disableLocalAuth: false
  }
}

resource database 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2025-04-15' = {
  parent: cosmos
  name: databaseName
  properties: {
    resource: {
      id: databaseName
    }
    options: {
      throughput: databaseThroughput
    }
  }
}

resource container 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2025-04-15' = {
  parent: database
  name: containerName
  properties: {
    resource: {
      id: containerName
      partitionKey: {
        paths: ['/id']
        kind: 'Hash'
      }
    }
  }
}

resource storage 'Microsoft.Storage/storageAccounts@2025-01-01' = {
  name: 'stsquirrel${suffix}'
  location: location
  kind: 'StorageV2'
  sku: {
    name: 'Standard_LRS'
  }
  properties: {
    accessTier: 'Hot'
    allowBlobPublicAccess: false
    minimumTlsVersion: 'TLS1_2'
    supportsHttpsTrafficOnly: true
  }
}

resource queueService 'Microsoft.Storage/storageAccounts/queueServices@2025-01-01' = {
  parent: storage
  name: 'default'
}

resource queues 'Microsoft.Storage/storageAccounts/queueServices/queues@2025-01-01' = [
  for name in [queueName, '${queueName}-poison']: {
    parent: queueService
    name: name
  }
]

resource site 'Microsoft.Web/staticSites@2024-11-01' = {
  name: 'swa-squirrel'
  location: location
  sku: {
    name: 'Free'
    tier: 'Free'
  }
  properties: {}
}

// Config keys match src/Squirrel.Api/Program.cs ("__" maps to ":").
resource appSettings 'Microsoft.Web/staticSites/config@2024-11-01' = {
  parent: site
  name: 'appsettings'
  properties: {
    Cosmos__ConnectionString: cosmos.listConnectionStrings().connectionStrings[0].connectionString
    Cosmos__ConnectionMode: 'Gateway'
    Cosmos__DatabaseName: databaseName
    Cosmos__ContainerName: containerName
    Storage__ConnectionString: 'DefaultEndpointsProtocol=https;AccountName=${storage.name};AccountKey=${storage.listKeys().keys[0].value};EndpointSuffix=${environment().suffixes.storage}'
    Storage__QueueName: queueName
    Auth__AllowedUsers: allowedUsers
  }
}

output staticWebAppName string = site.name
output defaultHostname string = site.properties.defaultHostname
output cosmosAccountName string = cosmos.name
output storageAccountName string = storage.name
