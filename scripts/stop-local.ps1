# Stops the processes that run-local.ps1 started and the containers that setup-local.ps1 started.
# -Remove also deletes the containers (and so all local data). The images stay.
param([switch]$Remove)
$pids = Join-Path $PSScriptRoot 'logs/pids.txt'
if (Test-Path $pids) {
    # /T stops the child processes too (the .NET worker under func, the servers under the SWA CLI).
    foreach ($id in Get-Content $pids) { taskkill /PID $id /T /F 2>$null | Out-Null }
    Remove-Item $pids
    Write-Host 'Stopped the Functions host and the SWA CLI.'
}
foreach ($name in 'squirrel-azurite', 'squirrel-cosmos', 'squirrel-postgres') {
    if (docker ps -a -q --filter "name=^$name$") {
        if ($Remove) { docker rm -f $name | Out-Null } else { docker stop $name | Out-Null }
        Write-Host "$(if ($Remove) { 'Removed' } else { 'Stopped' }) $name."
    }
}
