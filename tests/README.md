# DockLab integration test

This is a local, opt-in KSP 1.12.5 test, excluded from the mod build. Use a
disposable installation with the default TrueWeld automation options enabled.
The fixture is private and not distributed.

1. Build and install TrueWeld. Make a **new** save folder named
   `saves\TrueWeldLab` with empty `Ships\VAB` and `Ships\SPH` directories.
   Copy the pre-weld rendezvous (`Testing\quicksave #1.sfs`) there as
   `fixture.sfs`. The runner expects Docking Test A and B, 15 parts each,
   active vessel index 10 and the port flight IDs in DockLab.cs. KSP writes
   persistent.sfs in this folder during the run.
2. From the project folder, compile the test separately. Adjust the path as needed.

```powershell
$testKsp = 'C:\Path\To\KSP'
$plugins = Join-Path $testKsp 'GameData\RuntimeWeldPrototype\Plugins'
& 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe' /nologo /target:library `
  "/out:$plugins\DockLab.dll" "/lib:$testKsp\KSP_x64_Data\Managed" `
  /reference:Assembly-CSharp.dll,UnityEngine.dll,UnityEngine.CoreModule.dll,UnityEngine.PhysicsModule.dll,UnityEngine.UI.dll `
  "/reference:$plugins\RuntimeWeldPrototype.dll" tests\DockLab.cs
```

3. Launch `KSP_x64.exe -monitor 1 -trueweld-lab` from the testing installation.
   Add `-hold-only` for the focused manual-weld-after-docking case. Leave the
   controls alone and keep fuel consumption enabled. The full run loads the
   fixture five times (0 unwelded, 4 weld after docking, 1 both pre-welded,
   2 A only, 3 B only). Each run has two dock/undock cycles. The driver aligns
   the ports 0.55 m apart at 0.15 m/s closing speed and lets stock capture.
   It tests the merged craft under torque and RCS translation, then undocks.
   It moves the craft apart and tests B then A independently with SAS and RCS
   enabled, commanding pitch and yaw in both directions via OnFlyByWire.
   STEER records actual movement. HOLD measures peak and RMS spin and fuel
   consumed during the final eight seconds without input.
4. Expect `[DockLab] DONE failures=0` and automatic game exit. Check the log
   for exceptions and inertia fallbacks. Expect 20 STEER/HOLD pairs (four
   focused), eight welded captures (two focused) and one body per welded
   half. The unwelded control must retain stock joints. A missing DONE is not a pass.
   If needed, creating `stop.lab` in the lab save requests exit during a run.
5. After exit, move DockLab.dll and the disposable save out of the installation.
   Never ship the runner or the save.
