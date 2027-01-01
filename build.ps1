param(
    [string]$KspRoot = $(if ($env:KSP_ROOT) { $env:KSP_ROOT } else { "C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program" }),
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug"
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$harmonySource = Join-Path $projectRoot "third_party\HarmonyKSP\GameData\000_Harmony\0Harmony.dll"
$harmonyTargetDirectory = Join-Path $projectRoot "lib"
$harmonyTarget = Join-Path $harmonyTargetDirectory "0Harmony.dll"
$compiler = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$managed = Join-Path $KspRoot "KSP_x64_Data\Managed"

if (-not (Test-Path -LiteralPath $harmonySource)) {
    throw "The vendored HarmonyKSP dependency is missing from third_party\HarmonyKSP."
}

if (-not (Test-Path -LiteralPath $harmonyTargetDirectory)) {
    New-Item -ItemType Directory -Path $harmonyTargetDirectory | Out-Null
}

Copy-Item -LiteralPath $harmonySource -Destination $harmonyTarget -Force

$outputDirectory = Join-Path $projectRoot "bin\$Configuration"
if (-not (Test-Path -LiteralPath $outputDirectory)) {
    New-Item -ItemType Directory -Path $outputDirectory | Out-Null
}

$outputDll = Join-Path $outputDirectory "RuntimeWeldPrototype.dll"
$outputPdb = Join-Path $outputDirectory "RuntimeWeldPrototype.pdb"
$optimize = if ($Configuration -eq "Release") { "/optimize+" } else { "/optimize-" }
$defineSymbols = if ($Configuration -eq "Debug") { "/define:DEBUG;TRACE" } else { "/define:TRACE" }

$compilerArguments = @(
    "/nologo",
    "/noconfig",
    "/target:library",
    "/nostdlib+",
    "/debug+",
    "/debug:pdbonly",
    $optimize,
    $defineSymbols,
    "/out:$outputDll",
    "/pdb:$outputPdb",
    "/reference:$(Join-Path $managed 'mscorlib.dll')",
    "/reference:$(Join-Path $managed 'System.dll')",
    "/reference:$(Join-Path $managed 'System.Core.dll')",
    "/reference:$(Join-Path $managed 'Assembly-CSharp.dll')",
    "/reference:$(Join-Path $managed 'UnityEngine.dll')",
    "/reference:$(Join-Path $managed 'UnityEngine.CoreModule.dll')",
    "/reference:$(Join-Path $managed 'UnityEngine.IMGUIModule.dll')",
    "/reference:$(Join-Path $managed 'UnityEngine.PhysicsModule.dll')",
    "/reference:$(Join-Path $managed 'UnityEngine.ProfilerModule.dll')",
    "/reference:$(Join-Path $managed 'UnityEngine.UI.dll')",
    "/reference:$harmonyTarget",
    (Join-Path $projectRoot "src\AssemblyInfo.cs"),
    (Join-Path $projectRoot "src\AutoStrutPatch.cs"),
    (Join-Path $projectRoot "src\BackgroundLogger.cs"),
    (Join-Path $projectRoot "src\DockingNodePatch.cs"),
    (Join-Path $projectRoot "src\FlightIntegratorTimingPatch.cs"),
    (Join-Path $projectRoot "src\GrappleNodePatch.cs"),
    (Join-Path $projectRoot "src\InertiaPropertiesPatch.cs"),
    (Join-Path $projectRoot "src\IslandPartitioner.cs"),
    (Join-Path $projectRoot "src\MassPropertiesPatch.cs"),
    (Join-Path $projectRoot "src\ModCompat.cs"),
    (Join-Path $projectRoot "src\MultiplayerCompat.cs"),
    (Join-Path $projectRoot "src\ProceduralFairingPatch.cs"),
    (Join-Path $projectRoot "src\RoboticsCompat.cs"),
    (Join-Path $projectRoot "src\RuntimeWeldController.cs"),
    (Join-Path $projectRoot "src\RuntimeWeldSettings.cs"),
    (Join-Path $projectRoot "src\StockInertia.cs"),
    (Join-Path $projectRoot "src\TelemetryRecorder.cs"),
    (Join-Path $projectRoot "src\VesselPhysicsStatsPatch.cs"),
    (Join-Path $projectRoot "src\WeldRegistry.cs"),
    (Join-Path $projectRoot "src\WheelCompat.cs")
)

& $compiler $compilerArguments

if ($LASTEXITCODE -ne 0) {
    throw "Build failed with exit code $LASTEXITCODE."
}

$distPlugins = Join-Path $projectRoot "dist\GameData\RuntimeWeldPrototype\Plugins"
if (-not (Test-Path -LiteralPath $distPlugins)) {
    New-Item -ItemType Directory -Path $distPlugins | Out-Null
}

Copy-Item -LiteralPath $outputDll -Destination $distPlugins -Force
$distPdb = Join-Path $distPlugins "RuntimeWeldPrototype.pdb"
if ($Configuration -eq "Debug") {
    Copy-Item -LiteralPath $outputPdb -Destination $distPdb -Force
} elseif (Test-Path -LiteralPath $distPdb) {
    Remove-Item -LiteralPath $distPdb -Force
}

Write-Host "Built ($Configuration) dist\GameData\RuntimeWeldPrototype\Plugins\RuntimeWeldPrototype.dll"
