# Build GrayBridge.dll against the game's own assemblies and copy it into BepInEx\plugins.
#   .\build.ps1 -GameDir "D:\Games\Poly Bridge 3" [-BepInExDir "...\BepInEx"] [-NoInstall]
# Defaults come from local.settings.ps1 next to this script (git-ignored), then from the
# PB3_GAME_DIR / PB3_BEPINEX_DIR environment variables.
param(
    [string]$GameDir,
    [string]$BepInExDir,
    [switch]$NoInstall
)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$local = Join-Path $here 'local.settings.ps1'
if (Test-Path -LiteralPath $local) { . $local }
if (-not $GameDir) { $GameDir = if ($LocalGameDir) { $LocalGameDir } else { $env:PB3_GAME_DIR } }
if (-not $BepInExDir) { $BepInExDir = if ($LocalBepInExDir) { $LocalBepInExDir } elseif ($env:PB3_BEPINEX_DIR) { $env:PB3_BEPINEX_DIR } else { Join-Path $GameDir 'BepInEx' } }
if (-not $GameDir) { throw 'Pass -GameDir (the folder that contains "Poly Bridge 3_Data") or set PB3_GAME_DIR.' }

$managed = Join-Path $GameDir 'Poly Bridge 3_Data\Managed'
if (-not (Test-Path -LiteralPath $managed)) { throw "Not a Poly Bridge 3 folder: $GameDir" }
if (-not (Test-Path -LiteralPath (Join-Path $BepInExDir 'core\BepInEx.dll'))) { throw "BepInEx 5 not found in $BepInExDir" }

$out = Join-Path $here 'bin\GrayBridge.dll'
New-Item -ItemType Directory -Force (Join-Path $here 'bin') | Out-Null

$sdk = (dotnet --list-sdks | Select-Object -Last 1) -replace '^(\S+) \[(.*)\]$', '$2\$1'
$csc = Join-Path $sdk 'Roslyn\bincore\csc.dll'

$rsp = @('-noconfig', '-nostdlib+', '-target:library', '-optimize+', '-debug-', '-deterministic', '-nowarn:CS0618,CS1701,CS1702',
    "-out:`"$out`"", "`"$here\Plugin.cs`"", "`"$here\Actions.cs`"")
Get-ChildItem -LiteralPath $managed -Filter '*.dll' | ForEach-Object { $rsp += "-r:`"$($_.FullName)`"" }
$rsp += "-r:`"$BepInExDir\core\BepInEx.dll`""
$rsp += "-r:`"$BepInExDir\core\0Harmony.dll`""
$rspPath = Join-Path $here 'bin\build.rsp'
[IO.File]::WriteAllLines($rspPath, $rsp, (New-Object Text.UTF8Encoding $false))

dotnet $csc "@$rspPath"
if ($LASTEXITCODE -ne 0) { throw "csc failed with exit code $LASTEXITCODE" }

if ($NoInstall) {
    Write-Output "built: $out"
} else {
    $plugins = Join-Path $BepInExDir 'plugins'
    New-Item -ItemType Directory -Force $plugins | Out-Null
    Copy-Item -LiteralPath $out -Destination (Join-Path $plugins 'GrayBridge.dll') -Force
    Write-Output "built and installed: $((Get-Item $out).Length) bytes -> $plugins"
}
