# Changelog

## 0.3.0-beta.3 - public beta release

- **Fix Issue #2 — suppress autostruts across weld/dock/stage transitions
  (`AutoStrutPatch.cs`, `RuntimeWeldController.cs`):** Track vessels actively
  transitioning through coupling, manual welding, or topology reconciliation via
  `weldTransitioningVessels` (`IsVesselWeldTransitioning`), and suppress
  `Part.CycleAutoStrut` / `Part.SecureAutoStruts` whenever a vessel is welded,
  transitioning, has demoted non-root parts (with `autoStrutMode != Off`), or
  the target part itself is a demoted non-stock-physicsless part. Clear the
  transition flag right before `RestoreStockPhysics` Pass 4/5 so stock
  `ResetJoints()` cleanly re-enables autostruts.
- **Purge stray uncached Rigidbodies & harden joint preparation
  (`RuntimeWeldController.cs`):** Collect `doomedRbIds` from all
  `GetComponents<Rigidbody>()` in `PrepareVesselForWeld`, always iterate
  `vessel.parts` directly in `DestroyPhysicsJointComponents` (removing the
  transform-mismatch fast path), purge stray/stale `Rigidbody` components on
  non-root/non-boundary parts in `DemotePreparedParts` (clearing `part.rb` when
  non-FULL and logging uncached stray bodies), and clean stray uncached
  Rigidbodies on `StockPhysicsless` non-root parts before `RestoreStockPhysics`
  Pass 1.
- **Restore stock physics on convergence failure or weld exceptions
  (`RuntimeWeldController.cs`):** Add `force` parameter to
  `RestoreStockPhysics`, recreate missing attach joints and reset joints for
  every non-root attached physical part in Pass 4 (without double-calling), and
  invoke `RestoreStockPhysics(..., force: true)` + record
  `autoWeldSkipSignatures` on convergence failure or exceptions across
  `PrepareVesselForWeld`, `DemotePreparedParts`, and
  `RepairLogicalTransformHierarchy` in both `Weld()` and
  `ReconcileTopologyWhenSettled()`.
- **Verified on Release `0.3.0-beta.3` (`94AD67302D7323E21D4882F53E6227F6D5C16D546436495A8705696100F911B4`, 122,368 B):**
  - `Issue2Lab` (4 scenarios, `.research\beta3-run\01-issue2lab-*`): `executedScenarios=4`, `nonConvergence=0`, `LOG_ERRORS=0`, `FALLBACK_WARNINGS=0`, `sessionERROR=0`.
    - `dock_welded_with_autostruts` (12p station / 11 autostruts + 9p probe / 8 autostruts): pre-dock `1/0/0/0/0/0` `comErr=0.00000`; merged 21p welded in 5 steps (`mass=22.0875/22.0875`, `comErr=0.00000`, `maxDrift=0.000000m`); undock split `1/0/0/0/0/0` each; redock 21p `1/0/0/0/0/0` `comErr=0.00000`. (Minor test-craft SAS/RCS overshoot `peak=0.0162 rad/s` damping `0.009389 -> 0.002899 -> 0.002135 rad/s`, `idleFuel=0.0188`; not a weld/drift issue.)
    - `staging_boosters_with_autostruts` (15p w/ 2x `ModuleAnchoredDecoupler`, 2x `strutConnector`, 14 autostruts): core (5p) + both radial boosters (5p each) converged in 0 steps to `1/0/0/0/0/0`, `comErr=0.00000`, `didNotConverge=0`.
    - `stray_uncached_rb_recovery` (`bodies=2 uncached=1`): `Weld(v)` purged stray RB (`[WARN] Purged 1 uncached stray Rigidbody component`) and converged to `1/0/0/0/0/0`, `comErr=0.00000`.
    - `restore_stock_physics_force` (`bodies=2 uncached=1 attachJ=0`): `RestoreStockPhysics(..., force: true)` returned `True`, `welded=False bodies=8 attachJ=7 diff=1 uncached=0 demotedPhys=0 worldAnchoredJ=0 brokenPhys=0`, `maxDrift=0.000001m`.
  - `DockLab` (`.research\beta3-run\02-docklab-*`): `DONE failures=0`, 20/20 STEER/HOLD PASS, max peak `7.98e-5 rad/s`, `idleFuel=0` on all 20/20, `didNotConverge=0`, `missingInertia=0`, `partJointErr=0`, `sessionERROR=0`, `sessionWARN=0`.
  - `WheelLab` (`.research\beta3-run\03-wheellab-*`): `LOG_ERRORS=0`, `FALLBACK_WARNINGS=0`, `didNotConverge=0`, `sessionERROR=0`, `sessionWARN=0`. Rover 12p->5 bodies/4 attachJ PASS (`fwd=18.057`, `steer=90.51°`, `brake=21.300->0.002`, `rev=20.196`); lander gear cycle `1.000 -> 0.471 -> 1.000` (identical pre-existing `WheelLab` runway-gear behavior as `beta.1` baseline).

## 0.3.0-beta.2 - public beta release

- **Fix LMP launch-pad welding (`MultiplayerCompat.cs`):** Allow the local
  player's own active vessel (`ReferenceEquals(vessel, FlightGlobals.ActiveVessel)`)
  to auto-weld inside the LunaMultiplayer safety bubble (matching LMP's own
  `Vessel_Load.PrefixLoad`, which skips `ActiveVessel`). Non-active vessels
  inside the safety bubble remain deferred, and remote-vessel, warp, removal,
  and pending proto-reload guards are unchanged.
- **Automatic retry for deferred LMP vessels (`RuntimeWeldController.cs`):**
  Re-check vessels recorded in `lmpSkipReasons` once per second (with zero
  per-frame allocations when no vessels are deferred) and prune unloaded or
  already-welded entries so transient deferrals (e.g., warp or proto reload)
  clear and auto-weld automatically without requiring another game event.
- **Fix stuck `"Scanning loaded craft..."` UI status (`RuntimeWeldController.cs`):**
  Clear both `autoWeldSkipSignatures` and `lmpSkipReasons` when toggling
  **Enable TrueWeld** back on, immediately report the active vessel's actual
  state (`Welded` / `Deferred` / `Skipped` / `Ready`), update `status` on
  active-vessel defer/skip/queue and `OnVesselChange`.
- **Expand `tests/MultiplayerLab.cs`:** Add live KSC LaunchPad safety-bubble
  verification confirming `inBubble=True`, `shouldSkip=False`, and immediate
  auto-weld (`bodies=1`, `joints=0`, `comErr=0.00000`) before transitioning to
  orbit for proto/warp/reload checks.
- **Verified on Release `0.3.0-beta.2` (`4060FD4F...`):**
  - `MultiplayerLab` (live LMP `0.29.2` server): 28/29 checks PASS (only the
    pre-existing upstream LMP `SafetyBubbleSystem.FillUpPositions()` NRE on
    `onNetworkStatusChanged`), including LaunchPad safety-bubble auto-weld
    (`steps=0`, `bodies=1`, `attachJ=0`, `unityJ=0`, `comErr=0.00000`), orbital
    weld, `PROTO_CHECK valid=True trueWeldLeak=False`, subspace warp, and
    `OwnVesselReloader` auto-reweld.
  - `Issue1Lab` (4 scenarios): `DONE failures=0`, `LOG_ERRORS=0`, `0` drift,
    `0` broken bodies.
  - `DockLab` (5-case matrix): `DONE failures=0`, 20/20 STEER/HOLD, max peak
    `0.000125 rad/s`, `0` idle fuel, `0` in-flight exceptions.

## 0.3.0-beta.1 - public beta release

- **Multi-island rigid-cluster welding (`IslandPartitioner.cs`, `WeldRegistry.cs`,
  `StockInertia.cs`):** Partition craft into rigid welded islands separated only
  at active articulation boundaries. Pure rigid vessels still produce 1 single
  island rooted at `vessel.rootPart` (`0.3.0-alpha.16` parity).
- **Wheels & landing gear (`WheelCompat.cs`):** Keep `ModuleWheelBase` parts as
  physical leaf islands attached to their parent welded island's `Rigidbody` and
  refresh `KSPWheelController.tgtRb` after welding/restoration. A 12-part rover
  with 4 wheels welds down to 5 bodies and 4 attach joints while preserving full
  suspension, motor drive, steering, braking, and gear retraction.
- **Breaking Ground robotics (`RoboticsCompat.cs`):** Support `BaseServo` /
  `IRoboticServo` hinges, pistons, rotors, and rotation servos (`Assembly-CSharp`
  reflection, zero DLC DLL reference) by preserving each servo root, `servoRb`
  (`movingPartRB`), and `servoJoint`, while welding rigid upstream hulls and
  downstream arm subtrees into clusters. KAL-1000 (`ModuleRoboticController`)
  welds directly into its parent island. Docking a welded craft to a robotic
  station now welds into rigid islands instead of falling back to stock.
- **Unlocked Klaw pivots:** Preserved as articulation boundaries (locked pivots
  continue to weld across).
- **Multi-island physics stats & convergence:** Generalize `InertiaPropertiesPatch`,
  `MassPropertiesPatch`, `VesselPhysicsStatsPatch` (parallel-axis CoM/MOI across
  all island roots and `Part.servoRb`), `DockingNodePatch`,
  `ProceduralFairingPatch`, `CountTransformParentMismatches`, and
  `CountPhysicsJoints`. Allow detached physical island root transforms so
  non-root wheel/servo islands converge cleanly.
- **LunaMultiplayer `0.29.2` compatibility (`MultiplayerCompat.cs`):** Pure
  reflection compat layer (zero hard reference to `LmpClient.dll`). Detects LMP
  connection, control/update locks, safety bubbles, pending removals/reloads,
  and remote vessels; skips welding remote vessels, restores stock physics on
  lock loss, auto-rewelds on local lock acquire, and keeps `ProtoVessel`
  snapshots 100% stock-compatible.
- **Mod compatibility layer & matrix (`ModCompat.cs`, `tests/MOD_COMPATIBILITY.md`):**
  Pure reflection detection for KSPCommunityFixes, ModularFlightIntegrator,
  FullAutoStrut, SimpleAdjustableFairings, B9PartSwitch, TweakScale, MechJeb2,
  StationPartsExpansionRedux, ReStock, Making History, Serenity, and
  LunaMultiplayer. Added `[HarmonyPriority(Priority.Last)]` on
  `MassPropertiesPatch`, `VesselPhysicsStatsPatch`, and `InertiaPropertiesPatch`
  (plus `Priority.First` on `DockingNodeRotationPatch`), Harmony co-resident
  audit logging, and dynamic `(mass, CoMOffset, localScale)` mutation tracking
  triggering mass/inertia recomputes.
- **Issue #1 closed** as resolved per testing (now upgraded from stock fallback
  to full multi-island welding on robotic/wheeled stations).
- **Verified across 7 opt-in suites on Release `0.3.0-beta.1` (`9A452C0E...`):**
  - `DockLab` (5-case matrix): `DONE failures=0`, 20/20 STEER/HOLD, max peak
    `7.10e-5 rad/s`, `0` idle fuel, `0` exceptions.
  - `AlphaLab` (9 cases): baseline match, `LOG_ERRORS=0`, `FALLBACK_WARNINGS=0`,
    grapple 0 & 1 PASS.
  - `Issue1Lab` (4 scenarios w/ `KerbalSeat` + disabled mode): `DONE failures=0`,
    `LOG_ERRORS=0`, `0` drift, `0` broken bodies.
  - `WheelLab` (12p rover + 10p gear lander): `LOG_ERRORS=0`, `FALLBACK_WARNINGS=0`,
    `5/5` bodies, `grounded=4`, `upDot=1.000`, fwd `18.044 m/s`, steer `91.04°`,
    brake `21.340 -> 0.002 m/s`, rev `20.583 m/s`, gear `1.000 -> 0.471 -> 1.000`.
  - `RoboticsLab` (12p 6-island 3-servo station + 4p probe): `DONE failures=0`,
    `LOG_ERRORS=0`, docked & undocked welded probe onto live robotic station
    (`6/6` bodies, `3 servoRbs`, zero stock fallback), `disp=4.886m`,
    `hinge=45.00°`, `piston=0.800m`, `roto=60.00°`, lock/unlock cycle PASS.
  - `MultiplayerLab` (live LMP `0.29.2` server): 24/24 checks PASS,
    `PROTO_CHECK valid=True trueWeldLeak=False`, `OwnVesselReloader` auto-reweld,
    subspace warp & server persistence verified, `FALLBACK_WARNINGS=0`.
  - `ModCompatLab` (`MakingHistory`, `KSPCommunityFixes`,
    `ModularFlightIntegrator`, `FullAutoStrut`, `B9PartSwitch`, `MechJeb2`,
    `ReStock`): Harmony audit, MFI, KSPCF, FullAutoStrut, ReStock, MechJeb2
    Smart A.S.S. (`KILLROT` `0.3354 -> 0.0005`), and Making History
    `EnginePlate2` (Initial/Warp/Stage) all PASS, `FALLBACK_WARNINGS=0`.

## 0.3.0-alpha.16 - shareable alpha build

- Fix Issue #1: restore full stock multi-body physics synchronously via a 5-pass
  `RestoreStockPhysics()` helper whenever a welded vessel couples to an
  ineligible craft (e.g., wheels, robotics, launch clamps, unlocked Klaw pivot,
  or when TrueWeld is disabled), or when topology reconciliation sees a vessel
  become ineligible or EVA.
- Previously, skipping re-weld promoted only the coupling port and untracked
  the vessel while leaving its remaining parts demoted (`NONE`), allowing
  KSP's `Part.CycleAutoStrut()` / `SecureAutoStruts()` to add
  `ConfigurableJoint`s across `NONE -> NONE` pairs and inject uncached
  unmanaged `Rigidbody` components and world-anchored joints.
- Restore stock physics before `ModuleGrappleNode.Grapple()` builds its
  physical-part pose dictionaries (`GrappleNodeCapturePatch.Prefix`) when the
  couple cannot re-weld, preventing `KeyNotFoundException` during Klaw capture.
- Add `StockInertia.IsStockPhysicsless()` and `TryRestoreOriginalInertia()` so
  restoration leaves genuinely stock-physicsless parts demoted while detaching
  transforms, promoting top-down, resetting `mass`/`physicsMass`/CoM/inertia
  tensor & rotation/velocity, rebuilding `attachJoint`s, and restoring
  `CModuleStrut` targets.
- Add opt-in `tests/Issue1Lab.cs` (`-trueweld-issue1-lab`) covering forward
  dock, reverse dock, cross-vessel Klaw grapple, and docking while disabled
  against a vessel containing `roverWheel2`.
- Verified on Release `0.3.0-alpha.16` (`51DE73CA...`):
  - `Issue1Lab`: `15` failures / `3` errors on `0.3.0-alpha.15` -> `0` failures /
    `0` errors / `0` fallbacks on `0.3.0-alpha.16` (`bodies - attachJoints == 1`,
    `0` demoted physical parts, `0` uncached bodies, `0` world-anchored joints,
    `0.00000` drift, clean auto-reweld on undock/release with SAS peak
    `5.15e-5 rad/s` and `0` idle fuel).
  - Full 5-case `DockLab` regression: `DONE failures=0`, 20/20 STEER/HOLD,
    max peak `0.000116 rad/s`, `0` idle fuel, `0` exceptions.

## 0.3.0-alpha.15 - shareable alpha build

- Add automatic vessel welding on flight load, unpack, vessel change, and
  eligibility change (e.g., once launch clamps are staged off). Suppressed
  only in `-trueweld-lab` regression mode or when disabled in the UI.
- Add streamlined collapsible Release UI showing only **Enable TrueWeld** plus
  compact body/joint/FPS status (developer controls remain `#if DEBUG`). Lock
  Release builds so `Enable TrueWeld` governs auto-reweld and detached-vessel
  tracking regardless of stale `settings.cfg` values.
- Add automatic background session logging (`BackgroundLogger.cs`) writing
  timestamped session, Harmony, weld, topology, error, and 30-second health
  entries to `PluginData\trueweld-session.log` (2 MB rotation).
- Add cross-vessel locked-pivot `ModuleGrappleNode` (Klaw) support via
  `GrappleNodePatch.cs` (`GetEffectiveRigidbody` velocity read, pre-capture
  promotion before `Grapple()` saves part poses, `updateGrappleTransform` guard,
  same-vessel grapple guard), proper `NoJoint`-then-`Terminate()` pivot cleanup
  guarded by `pivot.isValid && pivot.driveMode != NoJoint`, and grapple undock
  root promotion in `OnPartUndock`.
- Suppress `Part.CycleAutoStrut` and `Part.SecureAutoStruts` on welded vessels
  (`AutoStrutPatch.cs`) so rails timewarp / unpack cannot leak world-anchored
  `ConfigurableJoint`s or call `Debug.Break()`.
- Fix `OnPartUndock` when `node.vesselInfo == null` (falls back to `port`),
  maintain single-body compound mass/inertia immediately across decoupler
  ejection ticks, recover in place on leaf-part destruction (`onPartDie` +
  `WeldRegistry`), and wrap weld/topology coroutines in `try/finally` with
  post-yield liveness/unpacked/validation checks.
- Guard `StockInertia.Capture` against double-counting stock-physicsless parts
  promoted into detached roots, and upgrade Jacobi diagonalization to
  double precision (`24` iterations).
- Harden Harmony patching with dynamic predicate lookup and per-class
  `try/catch`, null-safe `ValidateParts` (also rejecting `ModuleAsteroid`,
  `ModuleComet`, `KerbalSeat`, and unlocked claw pivots), same-vessel docking
  guard, assembly-relative `PluginData` paths, and `TelemetryRecorder` safety
  fixes (`FlightDriver.Pause`, `try/finally` in `Finish()`).
- Update `build.ps1` to omit `.pdb` from `dist\` on Release builds and add
  `package.ps1` to generate a self-contained tester zip.
- Verified on Release `0.3.0-alpha.15` (`CDD28C13...`): full 5-case `DockLab`
  matrix passed (`DONE failures=0`, 20/20 STEER/HOLD, max peak `0.000110 rad/s`,
  `0` idle fuel, `0` exceptions, `23/23` clean `topology+10-fixed`), plus
  `AlphaLab` verified auto-weld on load, background logging, rails warp +
  autostruts, leaf-part destruction, Enable/Disable toggle, 2-cycle cross-vessel
  Klaw grapple/release, and stock Ariane 5 (45p) asymmetric drain
  (`comErr=6.3 mm`, `maxMoiRelErr=0.34%`), fairing jettison, radial boosters,
  and stack decoupling.

## 0.3.0-alpha.14 - local staging build

- Replace Unity's uniform-density compound collider inertia estimate with
  `StockInertia.cs`, capturing each physical part's principal moments/axes
  before demotion (preserving KSP's 1 t floor), applying parallel-axis offsets
  around the mass-weighted CoM, and diagonalizing via Jacobi rotations.
- Fixes post-undock SAS+RCS oscillation on welded probes. Full 5-case `DockLab`
  matrix passed (`DONE failures=0`, 20/20 STEER/HOLD, max peak `0.000130 rad/s`,
  `0` idle fuel, `23/23` clean `topology+10-fixed`).

## 0.3.0-alpha.13 - local staging build

- Reproduce the alpha.12 failure on a 15 + 15 part rendezvous. A real
  Rigidbody on the target port was missing from KSP's Part.rb cache and
  retained 16 colliders. Toggling colliders could not remove that body.
- Promote welded ports through KSP before stock coupling, restore the target
  port's parent joint, then consolidate the merged craft. Remove the collider
  disable/enable workaround. Match completion to the specific port pair.
- Promote the departing root before stock undocking and handle the separate
  vessel split event so both compounds recover mass and inertia tracking.
- Count actual Unity bodies during validation and snapshot diagnostics. Sample
  UI counts at 4 Hz instead of scanning the vessel on every GUI event.
- Add the opt-in DockLab regression test outside the distributed plugin.

## 0.3.0-alpha.12 - local staging build

- Reverse the collider migration order: unregister every collider owned by a
  body scheduled for removal while that source Rigidbody and its native PhysX
  actor are still alive; only re-enable those colliders after joint removal,
  body destruction, hierarchy adoption, and physics synchronization complete.

## 0.3.0-alpha.11 - local staging build

- Force residual colliders from an absorbed docking vessel to unregister from
  their stale native Rigidbody and re-register beneath the surviving compound
  body by disabling and re-enabling only the misbound colliders across physics
  synchronization boundaries.

## 0.3.0-alpha.10 - local staging build

- Defer docking hierarchy adoption until the absorbed vessel Rigidbody has
  actually been destroyed at the end of the frame, then explicitly synchronize
  Unity physics before validating collider ownership and mass properties.
- Include the owning parts and residual Rigidbody/static state for orphaned
  colliders in physics snapshots if convergence still fails.

## 0.3.0-alpha.9 - local staging build

- Rebuild the Unity Transform hierarchy from KSP's logical part tree after a
  docking merge, including the physicsless docking-port link that stock
  `Part.setParent()` intentionally leaves unchanged.
- Require every active part collider to resolve to the surviving root Rigidbody
  before accepting a manual or automatic weld as complete.
- Discover, count, report, and remove all Unity 3D `Joint` subclasses rather
  than only `ConfigurableJoint`: configurable, fixed, hinge, spring, and
  character joints are now covered by the same consolidation pass.
- Clear the additional `PartJoint` wrappers used by compound struts and
  same-vessel docking, alongside existing attachment, autostrut, and procedural
  fairing cleanup. Wheels, robotics, claws, and launch clamps remain rejected.

## 0.3.0-alpha.8 - local staging build

- Remove every remaining Unity `ConfigurableJoint` during reconciliation,
  including docking capture/rotation joints not exposed through
  `Part.attachJoint`, before demoting either source vessel root.
- Skip the stock docking alignment-rotation joint updater on physicsless ports;
  acquisition, magnetic alignment, capture, and undocking remain active.
- Use an ASCII status separator so failure messages render correctly in KSP.

## 0.3.0-alpha.7 - local staging build

- Keep stock `ModuleDockingNode` acquisition and capture FSMs active on welded,
  physicsless docking-port parts.
- Route the docking capture predicate's direct velocity reads to each vessel's
  welded root Rigidbody while leaving stock magnetic forces and alignment in
  control.
- Reconcile a completed cross-vessel docking merge back to one Rigidbody and
  reuse the existing decoupling transaction for undocking both results.

## 0.3.0-alpha.6 - local staging build

- Route stock procedural-fairing jettison motion reads through the welded root
  Rigidbody when the fairing base is physicsless, preventing the deployment
  `NullReferenceException` without promoting an extra vessel body.
- Preserve the fairing base's logical world center when calculating panel
  rotational velocity and ejection behavior.

## 0.3.0-alpha.5 - local staging build

- Remove the stock procedural fairing's private payload-bracing `PartJoint`
  before demoting the fairing base; this secondary joint is not exposed through
  `Part.attachJoint` and previously caused Unity to retain the fairing Rigidbody.
- Count actual Unity `ConfigurableJoint` components in the window, physics
  snapshots, and weld convergence checks so secondary joints cannot appear as
  a false zero-joint result.

## 0.3.0-alpha.4 - local staging build

- Split welding into joint-removal and Rigidbody-removal passes separated by
  frame barriers, preventing Unity from retaining a body whose
  `ConfigurableJoint` was still pending destruction.
- Reject an incomplete weld unless it reaches exactly one Rigidbody and zero
  attachment joints instead of applying whole-vessel mass to a partial weld.
- Include the names, flight IDs, centers, and root marker of surviving physical
  parts in physics snapshots and failed-weld diagnostics.
- Correct `Vessel.CoM`, `Vessel.CoMD`, and `Vessel.localCoM` to the welded
  Rigidbody's aggregate world center after stock derives them from the root
  part's original center; this keeps the camera and control systems aligned
  with the actual PhysX pivot.

## 0.3.0-alpha.3 - local staging build

- Correct welded `Vessel.MOI` after stock applies an extra parallel-axis term
  between the root transform and the already-centered compound Rigidbody.
- Recalculate vessel angular momentum from the corrected MOI so SAS and other
  control modules see the same rotational model as PhysX.

## 0.3.0-alpha.2 - local staging build

- Preserve the compound-vessel inertia tensor after stock KSP validates the
  welded root part's original per-part tensor every fixed update.
- Add automatic post-decoupling physics snapshots at two and ten fixed steps,
  plus a manual snapshot button for comparing resulting vessels in `KSP.log`.
- Fix loading persisted topology toggles from the root `settings.cfg` node.

## 0.3.0-alpha.1 - local staging build

- Preserve single-Rigidbody welding across stock staging and decoupling.
- Re-register the original vessel and optionally every detached stage or debris
  vessel after a two-fixed-step topology settling window.
- Add persistent in-flight toggles for automatic decoupling recovery and
  detached-vessel tracking.
- Keep docking, undocking, wheels, robotics, claws, EVA, and launch clamps
  outside the supported prototype scope.

## 0.2.1 - initial GitHub baseline

- Add controlled before/after flight telemetry and cumulative CSV logging.
- Fix stale runtime weld and telemetry state across flight-scene reloads.
- Validate the single-Rigidbody approach on 12-, 54-, and 500-part craft.
