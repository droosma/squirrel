# Starts Azurite, the Cosmos DB emulator (vNext) and PostgreSQL in Docker. Creates the queues, the Cosmos database and container,
# and applies the EF Core migrations to the Postgres database "squirrel" (127.0.0.1:5433, user and password "squirrel").
# Creates src/Squirrel.Api/local.settings.json for the emulators if it does not exist. Local use only.
# The API allows only the local user id "dev-user" (Auth__AllowedUsers = aad:dev-user); enter that user ID in the SWA CLI login form.
# Needs: Docker, the .NET SDK, Azure CLI (az, only for the local queues).
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

function Start-Container($name, [string[]]$runArgs) {
    $state = docker ps -a --filter "name=^$name$" --format '{{.State}}'
    if (-not $state) { docker run -d --name $name @runArgs | Out-Null }
    elseif ($state -ne 'running') { docker start $name | Out-Null }
    if ($LASTEXITCODE) { throw "Could not start container $name." }
}

function Wait-Until($what, [scriptblock]$test) {
    for ($i = 0; $i -lt 90; $i++) {
        try { if (& $test) { Write-Host "$what is ready."; return } } catch { }
        Start-Sleep -Seconds 2
    }
    throw "$what is not ready after 180 seconds."
}

Start-Container 'squirrel-azurite' @('-p', '10000:10000', '-p', '10001:10001', '-p', '10002:10002',
    'mcr.microsoft.com/azure-storage/azurite:latest',
    'azurite', '--blobHost', '0.0.0.0', '--queueHost', '0.0.0.0', '--tableHost', '0.0.0.0', '--skipApiVersionCheck', '--loose')
# The .NET Cosmos SDK does not support the emulator's default http mode, so start it with https.
Start-Container 'squirrel-cosmos' @('-p', '8081:8081', '-p', '8080:8080', '-p', '1234:1234',
    'mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:vnext-preview', '--protocol', 'https')

# Local-only password: the port listens on 127.0.0.1 only.
Start-Container 'squirrel-postgres' @('-p', '127.0.0.1:5433:5432', '-e', 'POSTGRES_USER=squirrel', '-e', 'POSTGRES_PASSWORD=squirrel',
    '-e', 'POSTGRES_DB=squirrel', 'postgres:18-alpine')

Wait-Until 'Azurite' { (Invoke-WebRequest 'http://127.0.0.1:10001/' -SkipHttpErrorCheck -TimeoutSec 2).StatusCode -gt 0 }
Wait-Until 'Cosmos emulator' { (Invoke-RestMethod 'http://127.0.0.1:8080/ready' -SkipHttpErrorCheck -TimeoutSec 2).ready }

Wait-Until 'Postgres' { docker exec squirrel-postgres pg_isready -U squirrel -d squirrel -q; $LASTEXITCODE -eq 0 }

foreach ($queue in 'captures', 'captures-poison') {
    az storage queue create --name $queue --connection-string 'UseDevelopmentStorage=true' --only-show-errors -o none
    if ($LASTEXITCODE) { throw "Could not create the queue ""$queue""." }
}
docker exec squirrel-cosmos cosmoshell.sh -c 'mkdb squirrel; mkcon items /id --database=squirrel' | Out-Null
if ($LASTEXITCODE) { throw 'Could not create the Cosmos database "squirrel" and container "items".' }
Write-Host 'Queues "captures" and "captures-poison" and Cosmos container "squirrel/items" exist.'

dotnet tool restore --tool-manifest (Join-Path $root 'dotnet-tools.json') | Out-Null
dotnet ef database update --project (Join-Path $root 'src/Squirrel.Adapters') --connection 'Host=127.0.0.1;Port=5433;Database=squirrel;Username=squirrel;Password=squirrel'
if ($LASTEXITCODE) { throw 'Could not apply the migrations to the Postgres database "squirrel".' }
Write-Host 'Postgres database "squirrel" is up to date.'

$settings = Join-Path $root 'src/Squirrel.Api/local.settings.json'
if (-not (Test-Path $settings)) {
    # Well-known emulator key (public, not a secret). The emulator uses a self-signed certificate.
    $key = 'C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU9DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw=='
    $json = Get-Content (Join-Path $root 'src/Squirrel.Api/local.settings.json.example') -Raw | ConvertFrom-Json
    $json.Values.Cosmos__ConnectionString = "AccountEndpoint=https://localhost:8081/;AccountKey=$key;DisableServerCertificateValidation=True"
    ($json | ConvertTo-Json -Depth 5) -replace "`r`n", "`n" | Set-Content $settings -NoNewline
    Write-Host "Created $settings."
}
else {
    # Settings files from before the immutable-id allow-list (D35): set the local user id.
    $json = Get-Content $settings -Raw | ConvertFrom-Json
    if (-not $json.Values.Auth__AllowedUsers -or $json.Values.Auth__AllowedUsers -eq 'aad:dev@localhost') {
        $json.Values | Add-Member -NotePropertyName Auth__AllowedUsers -NotePropertyValue 'aad:dev-user' -Force
        ($json | ConvertTo-Json -Depth 5) -replace "`r`n", "`n" | Set-Content $settings -NoNewline
        Write-Host "Set Auth__AllowedUsers in $settings."
    }
}
