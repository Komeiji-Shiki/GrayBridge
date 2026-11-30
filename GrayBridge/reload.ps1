# Close the game, rebuild the plugin, start the game again and wait for the plugin to answer.
# Takes the same -GameDir / -BepInExDir defaults as build.ps1.
param(
    [string]$GameDir,
    [string]$BepInExDir,
    [int]$Port = 18766
)
$ErrorActionPreference = 'Stop'
$local = Join-Path $PSScriptRoot 'local.settings.ps1'
if (Test-Path -LiteralPath $local) { . $local }
if (-not $GameDir) { $GameDir = if ($LocalGameDir) { $LocalGameDir } else { $env:PB3_GAME_DIR } }
if (-not $GameDir) { throw 'Pass -GameDir or set PB3_GAME_DIR.' }
$name = 'Poly Bridge 3'

Get-Process -Name $name -ErrorAction SilentlyContinue | Stop-Process -Force
while (Get-Process -Name $name -ErrorAction SilentlyContinue) { Start-Sleep -Milliseconds 200 }
Start-Sleep -Milliseconds 500

$buildArgs = @{ GameDir = $GameDir }
if ($BepInExDir) { $buildArgs.BepInExDir = $BepInExDir }
& "$PSScriptRoot\build.ps1" @buildArgs
Start-Process -FilePath (Join-Path $GameDir "$name.exe") -WorkingDirectory $GameDir

$deadline = (Get-Date).AddSeconds(90)
while ((Get-Date) -lt $deadline) {
    try {
        $status = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/status" -TimeoutSec 2 -NoProxy
        Write-Output "plugin up, state=$($status.state)"
        exit 0
    } catch {
        Start-Sleep -Milliseconds 500
    }
}
throw 'plugin did not answer within 90 seconds'
