# Starts the Functions host (port 7071) and the SWA CLI (port 4280) in the background.
# The SWA CLI serves web/ and proxies /api to the Functions host, with emulated auth and route rules.
# Run setup-local.ps1 first. Logs and process ids go to scripts/logs/. Stop with stop-local.ps1.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$logs = New-Item -ItemType Directory -Force (Join-Path $PSScriptRoot 'logs')
$pids = Join-Path $logs 'pids.txt'
if (Test-Path $pids) { throw 'Already running (scripts/logs/pids.txt exists). Run stop-local.ps1 first.' }

# The npm "func" package does not work on win-arm64. Use the x64 Core Tools that Visual Studio installs, else "func" on PATH.
$func = Get-ChildItem "$env:LOCALAPPDATA/AzureFunctionsTools/Releases/*/cli_x64/func.exe" -ErrorAction SilentlyContinue |
    Where-Object { $_.Directory.Parent.Name -match '^\d+\.\d+\.\d+$' } | Sort-Object { [version]$_.Directory.Parent.Name } | Select-Object -Last 1 -ExpandProperty FullName
if (-not $func) { $func = (Get-Command func -ErrorAction Stop).Source }

if (-not (Test-Path (Join-Path $PSScriptRoot 'node_modules'))) { npm ci --prefix $PSScriptRoot --no-fund --no-audit }
$swa = Join-Path $PSScriptRoot 'node_modules/@azure/static-web-apps-cli/dist/cli/bin.js'

$api = Start-Process $func -ArgumentList 'start', '--port', '7071' -WorkingDirectory (Join-Path $root 'src/Squirrel.Api') `
    -RedirectStandardOutput (Join-Path $logs 'func.log') -RedirectStandardError (Join-Path $logs 'func.err.log') -WindowStyle Hidden -PassThru
$web = Start-Process node -ArgumentList $swa, 'start', 'web', '--api-devserver-url', 'http://localhost:7071', '--port', '4280' -WorkingDirectory $root `
    -RedirectStandardOutput (Join-Path $logs 'swa.log') -RedirectStandardError (Join-Path $logs 'swa.err.log') -WindowStyle Hidden -PassThru
"$($api.Id)`n$($web.Id)" | Set-Content $pids -NoNewline

# 127.0.0.1, not localhost: on this machine a localhost (::1) connect to func.exe stalls for seconds.
foreach ($url in 'http://127.0.0.1:7071/api/captures', 'http://127.0.0.1:4280/') {
    for ($i = 0; ; $i++) {
        try { Invoke-WebRequest $url -SkipHttpErrorCheck -TimeoutSec 2 | Out-Null; break }
        catch { if ($i -ge 90) { throw "$url does not answer. See scripts/logs/." }; Start-Sleep 2 }
    }
}
Write-Host 'Squirrel runs at http://localhost:4280 (log in: http://localhost:4280/.auth/login/aad, user name "dev@localhost").'
