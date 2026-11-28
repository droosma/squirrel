# Starts Azurite and the Cosmos DB emulator (vNext) in Docker and creates the queue, database and container.
# Creates src/Squirrel.Api/local.settings.json for the emulators if it does not exist. Local use only.
# The API allows only the local user id "dev-user" (Auth__AllowedUsers = aad:dev-user); enter that user ID in the SWA CLI login form.
# Needs: Docker, Azure CLI (az, only for the local queue).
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

Wait-Until 'Azurite' { (Invoke-WebRequest 'http://127.0.0.1:10001/' -SkipHttpErrorCheck -TimeoutSec 2).StatusCode -gt 0 }
Wait-Until 'Cosmos emulator' { (Invoke-RestMethod 'http://127.0.0.1:8080/ready' -SkipHttpErrorCheck -TimeoutSec 2).ready }

az storage queue create --name captures --connection-string 'UseDevelopmentStorage=true' --only-show-errors -o none
if ($LASTEXITCODE) { throw 'Could not create the queue "captures".' }
docker exec squirrel-cosmos cosmoshell.sh -c 'mkdb squirrel; mkcon items /id --database=squirrel' | Out-Null
if ($LASTEXITCODE) { throw 'Could not create the Cosmos database "squirrel" and container "items".' }
Write-Host 'Queue "captures" and Cosmos container "squirrel/items" exist.'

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
