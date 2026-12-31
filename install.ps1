param(
    [string]$KspRoot = $(if ($env:KSP_ROOT) { $env:KSP_ROOT } else { "C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program" }),
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug"
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path

& (Join-Path $projectRoot "build.ps1") -KspRoot $KspRoot -Configuration $Configuration

$gameData = Join-Path $KspRoot "GameData"
$harmonySource = Join-Path $projectRoot "third_party\HarmonyKSP\GameData\000_Harmony"
$harmonyTarget = Join-Path $gameData "000_Harmony"
$modSource = Join-Path $projectRoot "dist\GameData\RuntimeWeldPrototype"
$modTarget = Join-Path $gameData "RuntimeWeldPrototype"

if (-not (Test-Path -LiteralPath (Join-Path $KspRoot "KSP_x64.exe"))) {
    throw "KSP_x64.exe was not found at '$KspRoot'."
}

if (-not (Test-Path -LiteralPath $harmonyTarget)) {
    Copy-Item -LiteralPath $harmonySource -Destination $harmonyTarget -Recurse
}

if (-not (Test-Path -LiteralPath $modTarget)) {
    New-Item -ItemType Directory -Path $modTarget | Out-Null
}

Copy-Item -Path (Join-Path $modSource "*") -Destination $modTarget -Recurse -Force
Write-Host "Installed RuntimeWeldPrototype and HarmonyKSP into '$gameData'."
