param(
    [string]$KspRoot = $(if ($env:KSP_ROOT) { $env:KSP_ROOT } else { "C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program" }),
    [string]$Version = "0.3.0-alpha.15",
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path

if (-not $SkipBuild) {
    & (Join-Path $projectRoot "build.ps1") -KspRoot $KspRoot -Configuration Release
    if ($LASTEXITCODE -ne 0) {
        throw "Release build failed with exit code $LASTEXITCODE."
    }
}

$distDll = Join-Path $projectRoot "dist\GameData\RuntimeWeldPrototype\Plugins\RuntimeWeldPrototype.dll"
if (-not (Test-Path -LiteralPath $distDll)) {
    throw "Missing Release DLL at $distDll. Run without -SkipBuild first."
}

$harmonyDir = Join-Path $projectRoot "third_party\HarmonyKSP\GameData\000_Harmony"
$harmonyLicense = Join-Path $projectRoot "third_party\HarmonyKSP\LICENSE"
$notices = Join-Path $projectRoot "THIRD_PARTY_NOTICES.md"

foreach ($required in @($harmonyDir, $harmonyLicense, $notices)) {
    if (-not (Test-Path -LiteralPath $required)) {
        throw "Required packaging input missing: $required"
    }
}

$stageRoot = Join-Path $projectRoot "obj\package-staging"
$packageName = "TrueWeld-$Version"
$stageDir = Join-Path $stageRoot $packageName
$zipPath = Join-Path $projectRoot "dist\$packageName.zip"

if (Test-Path -LiteralPath $stageRoot) {
    Remove-Item -LiteralPath $stageRoot -Recurse -Force
}
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}

$outHarmony = Join-Path $stageDir "GameData\000_Harmony"
$outPlugins = Join-Path $stageDir "GameData\RuntimeWeldPrototype\Plugins"
New-Item -ItemType Directory -Force -Path $outHarmony, $outPlugins | Out-Null

Copy-Item -Path (Join-Path $harmonyDir "*") -Destination $outHarmony -Recurse -Force
Copy-Item -LiteralPath $harmonyLicense -Destination (Join-Path $outHarmony "LICENSE") -Force
Copy-Item -LiteralPath $distDll -Destination (Join-Path $outPlugins "RuntimeWeldPrototype.dll") -Force
Copy-Item -LiteralPath $notices -Destination (Join-Path $stageDir "THIRD_PARTY_NOTICES.md") -Force

$testerReadme = @"
TrueWeld $Version (Alpha Tester Build)
Target: Stock Kerbal Space Program 1.12.5 (Windows x64)

=== INSTALL ===
1. Test on a COPY of your KSP install or a disposable Sandbox save.
2. Copy the GameData\ folder from this zip into your KSP root folder (next to KSP_x64.exe).
   - If you already have GameData\000_Harmony\ from CKAN or another mod, keep the newer version instead of overwriting it.
3. Launch KSP. In flight, you should see a small collapsible "TrueWeld $Version" window.

=== HOW IT WORKS ===
- Eligible ships are automatically welded on load into 1 rigid compound physics body (0 internal joints), preserving stock mass, center of mass, and per-part inertia.
- Docking ports and locked-pivot Klaws (Advanced Grabbing Unit) automatically reweld on capture and split cleanly on undock/release.
- Staging, radial boosters, procedural fairings, and minor part destruction (e.g. losing a solar panel) stay tracked automatically.
- Rails timewarp suppresses autostrut rebuilding so joints do not leak on unpack.
- Always press F5 (quicksave) before testing. Pressing F9 / reloading the craft restores full stock multi-body physics.

=== MENU ===
- Only one toggle is exposed in this alpha build: "Enable TrueWeld" (plus "-" / "+" to collapse the window).
- Turning it off stops new welds immediately; F5/F9 restores stock physics on already-welded craft.

=== CURRENTLY UNSUPPORTED (automatically skipped and left stock) ===
- Wheels / landing gear
- Robotics / servos
- Launch clamps (craft automatically welds once clamps are staged off)
- EVA Kerbals, asteroids, comets, external command seats
- Unlocked Klaw pivots (lock pivot before welding)
- Same-vessel multi-port docking or grappling (blocked with a warning)
- 1-part vessels/debris (already 1 rigid body)

=== SENDING FEEDBACK / BUG REPORTS ===
Logging runs automatically in the background (no action needed).
If anything breaks, feels weird, or crashes, please send:
1. GameData\RuntimeWeldPrototype\PluginData\trueweld-session.log
2. KSP.log (from your KSP root folder)
3. A short note on what craft you were flying and what you did (dock/undock/stage/warp/etc.).

See THIRD_PARTY_NOTICES.md and GameData\000_Harmony\LICENSE for HarmonyKSP licensing (MIT).
"@

[System.IO.File]::WriteAllText(
    (Join-Path $stageDir "README_TESTER.txt"),
    $testerReadme.Replace("`n", "`r`n"),
    (New-Object System.Text.UTF8Encoding($false)))

Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $stageDir,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $true)

Write-Host "Packaged $zipPath"
