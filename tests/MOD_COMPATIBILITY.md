# TrueWeld Mod Compatibility Matrix & Testing Guide (KSP 1.12.5)

This document catalogs how TrueWeld interacts with KSP 1.12.5 DLCs and
community mods, defines the physics and Harmony invariants that must hold, and
specifies automated and manual test scenarios for each compatibility tier.

> **Status note:** Entries for Breaking Ground (`Serenity`), Making History,
> LunaMultiplayer `0.29.2`, KSPCommunityFixes, ModularFlightIntegrator,
> FullAutoStrut, SimpleAdjustableFairings, B9PartSwitch, TweakScale, MechJeb2,
> and StationPartsExpansionRedux reflect **verified KSP 1.12.5 IL audits**.
> Tier 3 mods and mods not yet locally installed remain documented for
> community mod-tester verification.

---

## 1. TrueWeld Runtime Surface & Invariants

Any mod compatibility evaluation starts from the exact KSP APIs and Harmony
targets TrueWeld touches:

### Harmony Patch Targets (Core — Required)
| Patch Class | Target | Kind | Purpose |
| --- | --- | --- | --- |
| `MassPropertiesPatch` | `FlightIntegrator.UpdateMassStats` | Postfix | Reapply compound Rigidbody `mass`, `centerOfMass`, and `rootPart.physicsMass` after stock resets part mass stats. |
| `InertiaPropertiesPatch` | `Part.ValidateInertiaTensor` | Postfix | Restore compound principal moments & rotation after stock applies the root part's cached tensor. |
| `VesselPhysicsStatsPatch` | `VesselPrecalculate.CalculatePhysicsStats` | Postfix | Recompute `vessel.CoM`, `CoMD`, `localCoM`, `totalMass`, `MOI`, and `angularMomentum` across welded bodies. |
| `AutoStrutCyclePatch` | `Part.CycleAutoStrut` | Prefix | Suppress autostrut rebuilds on welded vessels without mutating saved `autoStrutMode`. |
| `AutoStrutSecurePatch` | `Part.SecureAutoStruts` | Prefix | Return empty enumerator while welded so deferred autostrut coroutines never create world-anchored joints. |

### Harmony Patch Targets (Feature — Optional)
| Patch Class | Target | Kind | Purpose |
| --- | --- | --- | --- |
| `DockingNodeVelocityPatch` | `ModuleDockingNode.<SetupFSM>b__...` | Transpiler | Redirect direct `Part.rb` reads inside the capture predicate to the effective root Rigidbody. |
| `DockingNodeRotationPatch` | `ModuleDockingNode.UpdateAlignmentRotation` | Prefix | Skip inapplicable rotation-joint updates on physicsless ports. |
| `DockingNodeSameVesselPatch` | `ModuleDockingNode.DockToSameVessel` | Prefix | Guard same-vessel docking while welded (creates joints between physicsless ports). |
| `GrappleNodeVelocityPatch` | `ModuleGrappleNode.<SetupFSM>b__...` | Prefix + Transpiler | Redirect `Part.rb` read and block same-vessel grapple contact while welded. |
| `GrappleNodeTransformPatch` | `ModuleGrappleNode.updateGrappleTransform` | Prefix | Guard null/terminated `pivotJoint` dereferences on physicsless grapple parts. |
| `GrappleNodeCapturePatch` | `ModuleGrappleNode.Grapple(Part, Part)` | Prefix | Promote grapple parts or restore stock physics *before* stock builds its pose dictionary. |
| `GrappleNodeSameVesselPatch` | `ModuleGrappleNode.GrappleSameVessel` | Prefix | Block same-vessel grappling while welded. |
| `ProceduralFairingPatch` | `ModuleProceduralFairing.JettisonPanels` | Prefix + Transpiler | Redirect `Part.rb` reads and `worldCenterOfMass` to the welded body / fairing base CoM. |
| `FlightIntegratorTimingPatch` | `FlightIntegrator.FixedUpdate` | Prefix + Postfix | Telemetry timing only (when actively benchmarking). |

### Core Physics & Ownership Invariants
1. **Body/collider ownership:** Every enabled collider on a demoted part must
   report `attachedRigidbody == islandRoot.rb`.
2. **Joint hygiene:** Zero internal `PartJoint` / `UnityEngine.Joint` components
   within a rigid island; zero world-anchored (`connectedBody == null`) joints;
   boundary joints connect physical island roots only.
3. **Mass & inertia conservation:** Each island root `rb.mass` matches the sum
   of `part.mass + part.resourceMass` across its member parts; `rb.centerOfMass`
   matches the mass-weighted CoM; `vessel.MOI` matches the parallel-axis sum
   about `vessel.CoM`.
4. **No hard third-party dependencies:** `RuntimeWeldPrototype.dll` references
   only KSP/Unity/System assemblies and `0Harmony.dll`. All optional mod
   detection and adapters use pure reflection.
5. **Clean stock restoration:** Disabling welding or coupling to an ineligible
   vessel restores real `Rigidbody` components, original cached inertia, point
   velocities (`v + w × r`), `attachJoint`s, and compound struts.
6. **ProtoVessel fidelity:** Saved/serialized `Part.PhysicsSignificance` config
   flags remain intact so vessels reload cleanly without TrueWeld installed and
   sync safely across multiplayer clients.

---

## 2. Compatibility Matrix (Tier 1–3)

### Tier Definitions
- **Tier 1 (Core / High-Popularity):** Must work seamlessly with zero manual
  workarounds; covered by automated labs and CI/QA release gates.
- **Tier 2 (Common Gameplay & Physics Mods):** Expected to coexist cleanly via
  reflection adapters, boundary rules, or safe Harmony ordering.
- **Tier 3 (Specialized / Niche / High-Complexity):** Documented behavior,
  explicit fallback or manual testing guidance for mod testers.

### Summary Table
| Tier | Mod / DLC | Risk | Primary Interaction Vector | Target Strategy |
| --- | --- | --- | --- | --- |
| 1 | **Breaking Ground (`Serenity`)** | High | `BaseServo` / `ModuleRoboticServo*` create `servoJoint`s and move child hierarchies (`movingPartObject`). | Multi-island partitioning at servo boundaries; keep KAL-1000 (`ModuleRoboticController`) welded inside parent island. |
| 1 | **Making History (`EnginePlate2`, etc.)** | Medium | Engine plates use internal decoupler/shroud logic and commonly carry `autoStrutMode = Grandparent/Heaviest/Root`. | Suppress autostrut rebuilds while welded; verify staging/separation and shroud release. |
| 1 | **LunaMultiplayer (`LMP`)** | Critical | Remote vessel locking, `VesselPositionSystem` transforms/velocities, `ProtoVessel` reload/sync, subspace warp. | Reflection adapter (`MultiplayerCompat`): never weld/fight remote-locked vessels; preserve stock `ProtoVessel` fields; re-weld on local lock acquisition. |
| 1 | **KSPCommunityFixes (`KSPCF`)** | High | `FlightIntegratorPerf` uses `PatchType.Override` (priority 400) on `FlightIntegrator.UpdateMassStats` and `VesselPrecalculate.CalculatePhysicsStats`; `DockingPortRotationDriftAndFixes` prefixes `UpdateAlignmentRotation`; `RoboticsDrift` patches `BaseServo`; `AutoStrutDrift` postfixes `Part.SecureAutoStrut`. | Verified IL: Postfixes still run — apply `[HarmonyPriority(Priority.Last)]` on `MassPropertiesPatch` / `VesselPhysicsStatsPatch` and `[HarmonyPriority(Priority.First)]` on `DockingNodeRotationPatch`. |
| 1 | **ModularFlightIntegrator (`MFI`)** | High | Subclasses `FlightIntegrator` and overrides 30 virtual methods. | Verified IL: all 30 overrides (including `UpdateMassStats` and `FixedUpdate`) call `base`; audited at runtime via `ModCompat.LogHarmonyAudit`. |
| 1 | **MechJeb2** | Medium | Zero Harmony patches. Reads `part.rb`, `part.physicalSignificance`, and drives attitude from `vessel.MOI` / `VesselState.MoI`. | Multi-island parallel-axis `vessel.MOI` in `VesselPhysicsStatsPatch` keeps Smart A.S.S. stable without oscillation or drift. |
| 1 | **B9PartSwitch** | High | Zero Harmony patches. `PartCoMOffsetModifier` mutates `part.CoMOffset` directly; `ModuleB9PartSwitch.UpdateOnSwitch()` fires `onVesselWasModified`. | Tracked via `ModCompat.CheckDynamicMutation` / `NotifyVesselModified` to invalidate cached `StockInertia` and recompute mass/CoM/MOI. |
| 1 | **FullAutoStrut / KJR Next** | High | Verified IL: `FullAutoStrut` has zero Harmony patches and only calls `part.UpdateAutoStrut()` in editor `OnPartEvent` (Low risk). KJR Next creates extra `ConfigurableJoint`s at runtime. | Suppress autostrut & extra joint creation on welded islands; avoid rebuild wars during stock-physics restore/coupling. |
| 1 | **ReStock / ReStockPlus** | Low–Med | Replaces models, colliders, drag cubes, and fairing/engine plate rigs; generally preserves stock module names. | Verify collider ownership, `CoMOffset`, `StockInertia` capture, and fairing jettison on ReStock parts. |
| 2 | **TweakScale (`Scale.dll`)** | High | Zero Harmony patches. `TweakScale.CallUpdaters()` mutates `part.mass` directly and implements `IPartMassModifier.GetModuleMass`. | Tracked via `ModCompat.CheckDynamicMutation` to invalidate cached inertia and recompute mass/CoM/MOI on scale updates. |
| 2 | **SimpleAdjustableFairings (`SAF`)** | Medium | Zero Harmony patches. `Deploy()` reads `part.get_Rigidbody()` (walks up safely) and mutates `part.CoMOffset` directly via `PartExtensions.ModifyCoM`. | Tracked via `ModCompat.CheckDynamicMutation` to recompute mass/CoM/MOI on deploy / `onVesselWasModified`. |
| 2 | **StationPartsExpansionRedux (`SSPX`)** | Low–Med | Verified IL (`HabUtils.dll`): `ModuleDeployableCentrifuge` has **NO separate Rigidbody or Joint** — only transform rotation + `GetModuleMass()` (`DeployedMassModifier`). | No island boundary required; tracked via `ModCompat` for dynamic mass/inertia update when deployed mass changes. |
| 2 | **KIS / KAS / EVA Construction** | High | Live part attachment/detachment, winches/cables/harpoons creating cross-vessel joints, EVA construction modifying `vessel.parts`. | Detect topology/part-list mutation; restore stock physics for EVA construction or winch joints; re-weld when settled. |
| 3 | **PhysicsRangeExtender (`PRE`)** | Medium | Extends physics/unpack bubble to tens/hundreds of km, loading many vessels simultaneously. | Ensure auto-weld queues throttle gracefully and respect floating-origin / unpacked transitions across large `VesselsLoaded`. |
| 3 | **FAR (Ferram Aerospace Research)** | High | Voxelizes vessel geometry and applies custom aero forces/torques; may read `part.rb` or collider transforms. | Verify voxel rebuild after weld/stage/dock, confirm `Part.AddForce*` routing, and test atmospheric flight vs stock. |
| 3 | **KER (Kerbal Engineer Redux)** | Low | Read-only mass, stage delta-V, TWR, resource queries. | Confirm logical `part.mass`/`resourceMass` and staging tree remain accurate (no double-counted mass). |
| 3 | **Trajectories** | Low–Med | Predicts atmospheric reentry/aerobraking using `vessel.totalMass`, `CoM`, and drag models. | Confirm `vessel.totalMass` and `CoM` match compound physics during drain and staging. |

---

## 3. Detailed Mod Notes & Interaction Vectors

### 3.1 Breaking Ground (`Serenity`) — Tier 1, Risk: High
- **Interaction vector:** Robotic hinges, pistons, rotors, and rotation servos
  own `servoJoint`s and drive moving child hierarchies (`movingPartObject`).
  Demoting parts across a servo boundary destroys the articulation joint and
  freezes or explodes the mechanism.
- **Invariants:**
  - Non-articulating controller parts (`ModuleRoboticController` / KAL-1000) may
    be welded into their parent rigid island.
  - Articulating servos form rigid island boundaries: parent and child rigid
    clusters remain separate physical bodies connected by the servo's native
    joint.
  - Locking/unlocking a servo must not trigger an erroneous full-vessel collapse
    or orphan child colliders.
- **Tests:** Automated `RoboticsLab` (`-trueweld-robotics-lab`): hull + arm
  (`hinge_01`, `piston_01`, `rotoServo_02`), probe dock/undock onto robotic
  station, actuation + lock/unlock cycles, zero NaN/explosions/exceptions.

### 3.2 Making History (`EnginePlate2` + Autostruts) — Tier 1, Risk: Medium
- **Interaction vector:** `EnginePlate2` combines decoupler, shroud, and
  multi-node attachment behavior. Players frequently configure
  `autoStrutMode = Grandparent`, `Heaviest`, or `Root` on engine plates and
  attached tanks.
- **Invariants:**
  - Welding suppresses autostrut rebuilds without clearing saved
    `autoStrutMode`.
  - Staging an `EnginePlate2` cleanly separates the lower stage, maintains
    compound mass/MOI on both halves, and leaves zero world-anchored joints.
  - Rails warp pack/unpack does not regenerate autostrut `ConfigurableJoint`s.
- **Tests:** Automated `ModCompatLab` check (when `SquadExpansion\MakingHistory`
  is installed): spawn vessel with `EnginePlate2` + autostruts, verify auto-weld
  (1 body, 0 physics joints), warp pack/unpack, stage separation, verify
  0 errors and accurate post-stage mass/CoM/MOI.

### 3.3 LunaMultiplayer (`LMP 0.29.2`) — Tier 1, Risk: Critical
- **Interaction vector:** LMP manages vessel ownership locks, continuously
  applies position/rotation/velocity updates to remote vessels, reloads vessels
  from `ProtoVessel` snapshots, and orchestrates subspace timewarp and safety
  bubbles.
- **Invariants:**
  - Remote-controlled / locked-by-other vessels are never welded or mutated by
    TrueWeld.
  - `Part.PhysicsSignificance` (config int) stays untouched so `ProtoVessel`
    snapshots stay 100% stock-compatible for unmodified clients.
  - Acquiring local control lock allows safe auto-weld; releasing or syncing
    from server never deadlocks or creates stale `WeldRegistry` references.
- **Tests:** Automated `MultiplayerLab` (`-trueweld-mp-lab`) against a live LMP
  server + server log assertions.

### 3.4 KSPCommunityFixes (`KSPCF`) — Tier 1, Risk: High
- **Verified IL findings:** KSPCF registers patches dynamically via
  `BasePatch.AddPatch(PatchType, ...)`. `Performance.FlightIntegratorPerf` uses
  `PatchType.Override (5)` (Priority 400) on
  `VesselPrecalculate.CalculatePhysicsStats`, `FlightIntegrator.UpdateMassStats`,
  `Integrate`, `UpdateAerodynamics`, `UpdateOcclusion*`, `PrecalcRadiation`,
  `GetSunArea`, and `GetBodyArea`. It also overlaps:
  - `BugFixes.DockingPortRotationDriftAndFixes` → `ModuleDockingNode.UpdateAlignmentRotation` (Prefix, priority 400).
  - `BugFixes.RoboticsDrift` → `BaseServo` (`OnStart`, `OnDestroy`, `RecurseCoordUpdate`, `OnSave`, `ModifyLocked`, `OnPartPack`).
  - `BugFixes.TweakableWheelsAutostrut` → `ModuleWheelBase.OnStart` (Prefix + Transpiler; no conflict with TrueWeld).
  - `AutoStrutDrift` → `Part.SecureAutoStrut` (Postfix; skipped while welded since TrueWeld suppresses `CycleAutoStrut`/`SecureAutoStruts`).
- **Invariants & recommended hookups:**
  - Add `[HarmonyPriority(Priority.Last)]` on `MassPropertiesPatch` and
    `VesselPhysicsStatsPatch` so TrueWeld Postfixes always execute after KSPCF.
  - Add `[HarmonyPriority(Priority.First)]` on `DockingNodeRotationPatch` so
    TrueWeld skips inapplicable rotation-joint updates on physicsless ports
    before KSPCF's Prefix runs.
  - Zero Harmony patch exceptions or double-transpiler failures on Flight load.
- **Tests:** Automated `ModCompatLab` check: inspect Harmony patch lists on
  every TrueWeld target method for unexpected/conflicting owners; verify
  auto-weld, CoM/MOI accuracy, rails warp, and staging with 0 Harmony errors.

### 3.5 ModularFlightIntegrator (`MFI`) — Tier 1, Risk: High
- **Verified IL findings:** `ModularFI.ModularFlightIntegrator` overrides 30
  virtual `FlightIntegrator` methods; **all 30 call `base`** (including
  `UpdateMassStats` and `FixedUpdate`). No skipped Postfixes.
- **Invariants:**
  - Detect MFI at runtime via reflection (`ModCompat.HasModularFlightIntegrator`).
  - Log `ModularFI.ModularFlightIntegrator.UpdateMassStats` override status via
    `ModCompat.LogHarmonyAudit` to catch future-version regressions.
  - Confirm `rb.mass` matches logical mass and `rb.centerOfMass` matches
    weighted CoM across multiple physics steps and resource drain.
- **Tests:** Automated `ModCompatLab` check: verify `rb.mass` and
  `rb.centerOfMass` across fixed updates while MFI is present.

### 3.6 MechJeb2 — Tier 1, Risk: Medium
- **Interaction vector:** MechJeb2's attitude controller (`Smart A.S.S.`),
  ascent guidance, and vessel-info readouts rely on `vessel.MOI`, `vessel.CoM`,
  `vessel.totalMass`, available torque, and RCS thrust. Incorrect MOI causes
  severe oscillation, tumbling, or runaway RCS burn.
- **Invariants:**
  - `VesselPhysicsStatsPatch` keeps `vessel.MOI`, `vessel.CoM`, and
    `vessel.totalMass` synchronized with PhysX.
  - Reaction wheel torque and RCS translation act through the compound
    Rigidbody cleanly.
- **Tests:** Automated `ModCompatLab` check: enable `Smart A.S.S.` (reflection
  API) on a welded craft with reaction wheels/RCS, command hold (e.g., prograde
  or kill rot), confirm bounded peak angular velocity, low drift, and 0
  exceptions.

### 3.7 B9PartSwitch — Tier 1, Risk: High
- **Interaction vector:** `ModuleB9PartSwitch` swaps tank types, structural
  meshes, colliders, dry mass, `CoMOffset`, and resources in flight or on spawn
  (e.g., after `OnStart` / `Start()`).
- **Invariants:**
  - If `B9PartSwitch` mutates mass/CoM on a part *after* `StockInertia.Capture`,
    cached inertia or mass must be invalidated and recomputed.
  - Swapped mesh/collider hierarchies must remain attached to the island root's
    `Rigidbody` (`colliderBodyMismatches == 0`).
- **Tests:** Automated `ModCompatLab` check: spawn a part with
  `ModuleB9PartSwitch`, verify initial weld mass/CoM/MOI and collider ownership,
  and verify clean mass/inertia update after subtype mutation (if triggered in
  flight) or after spawn initialization.

### 3.8 FullAutoStrut / KJR Next — Tier 1, Risk: Low (FullAutoStrut) / High (KJR Next)
- **Verified IL findings (`FullAutoStrut`):** Zero Harmony patches; only calls
  `part.UpdateAutoStrut()` from editor `OnPartEvent` (not flight).
- **Interaction vector (`KJR Next`):**
  - **KJR Next** creates stiffening `ConfigurableJoint`s between parts and
    manages joint-easing coroutines across physics unfreeze/dock/stage.
- **Invariants:**
  - While welded, zero reinforcement or autostrut joints are created on
    demoted parts (`physicsJoints == 0` within rigid islands).
  - During `RestoreStockPhysics()` (e.g., coupling to an ineligible vessel),
    joint ownership cleanly returns to stock/KJR without infinite rebuild loops.
- **Tests:** Automated `ModCompatLab` check: with `FullAutoStrut` present, weld
  a multi-part vessel, trigger rails warp pack/unpack and staging, assert
  `physicsJoints == 0`, zero world-anchored joints, and zero errors/exceptions.
  Manual QA scenario for KJR Next (if not installed in automated rig).

### 3.9 ReStock / ReStockPlus — Tier 1, Risk: Low–Med
- **Interaction vector:** ReStock swaps stock `.mu` models, collider layouts,
  engine shrouds, and procedural fairing rigs while generally preserving stock
  `PartModule` types.
- **Invariants:**
  - Compound collider ownership stays 100% on the island root (`colliderBodyMismatches == 0`).
  - `StockInertia` captures valid tensors with zero collider fallbacks.
  - Fairing jettison works identically on welded ReStock fairing bases.
- **Tests:** Automated `ModCompatLab` check: spawn vessel using ReStock-patched
  stock parts (pod, tank, engine, fairing if present), weld, verify 1 body,
  0 joints, 0 collider mismatches, 0 inertia fallbacks, and clean fairing/stage
  behavior.

### 3.10 TweakScale — Tier 2, Risk: High
- **Interaction vector:** `TweakScale` rescales `part.transform`, `mass`,
  `CoMOffset`, resources, and sometimes attachment node positions at load or
  when cloned/spawned.
- **Invariants:**
  - Scale mutations must invalidate cached `StockInertia` and trigger mass/CoM/
    MOI recomputation.
  - TrueWeld must not capture `StockInertia` using pre-scale values when a
    TweakScale module is still applying its initial rescale.
- **Tests:** Automated `ModCompatLab` check (when installed): inspect scaled
  part mass vs `rb.mass`, verify CoM/MOI accuracy, zero inertia fallbacks, and
  clean rescale invalidation via `ModCompat`.

### 3.11 SimpleAdjustableFairings (`SAF`) — Tier 2, Risk: Medium
- **Verified IL findings:** Zero Harmony patches.
  `ModuleSimpleAdjustableFairing.Deploy()` reads `part.get_Rigidbody()` (which
  walks up `part.parent` safely on demoted parts) and calls
  `PartExtensions.ModifyCoM(Part)`, which mutates `part.CoMOffset` directly.
- **Invariants:**
  - Deploying an SAF fairing on a welded vessel must never throw
    `NullReferenceException` on a demoted fairing base's `part.rb`.
  - `ModCompat.CheckDynamicMutation` / `NotifyVesselModified` detects the
    `CoMOffset` shift and triggers mass/CoM/inertia recompute.
- **Tests:** Automated `ModCompatLab` check (when installed) + manual mod-tester
  deploy test in vacuum and atmosphere.

### 3.12 StationPartsExpansionRedux (`SSPX`) — Tier 2, Risk: Low–Med
- **Verified IL findings (`HabUtils.dll`):**
  `HabUtils.ModuleDeployableCentrifuge : HabUtils.ModuleDeployableHabitat` has
  **no separate Rigidbody or Joint** — only transform rotation plus
  `GetModuleMass()` (`DeployedMassModifier`).
- **Invariants:**
  - Does not require an island boundary (`ModCompat.RequiresIslandBoundary`
    returns `false`).
  - Dynamic mass/inertia updates refresh cleanly when deployed mass changes.
- **Tests:** Manual / `ModCompatLab` (when installed): verify detection,
  accurate mass/CoM/MOI, and spin/deploy cycle without explosions or collider
  mismatches.

### 3.13 KIS / KAS / EVA Construction — Tier 2, Risk: High
- **Interaction vector:** Stock EVA Construction adds/removes parts on a live
  vessel and recalculates joints. KIS/KAS add inventory-spawned parts, fuel
  lines, struts, winches, and harpoons that form cross-vessel physical joints.
- **Invariants:**
  - Any cross-vessel joint (winch/harpoon/connector) or live EVA construction
    attach/detach must trigger either immediate stock-physics restoration or a
    safe topology reconciliation pass.
- **Tests:** Manual mod-tester scenario: attach/remove a part via EVA
  Construction on a welded station; connect/disconnect a KAS winch between two
  welded vessels; verify 0 orphaned Rigidbodies and 0 exceptions.

### 3.14 PhysicsRangeExtender (`PRE`) — Tier 3, Risk: Medium
- **Interaction vector:** Unpacks many vessels simultaneously across large
  distances, triggering mass auto-weld scans and floating-origin shifts.
- **Invariants:**
  - `QueueEligibleLoadedVessels` does not spike frame time or corrupt
    distant vessels during floating-origin shifts.
- **Tests:** Manual mod-tester scenario: load 5+ vessels within 50 km with PRE
  enabled; verify smooth auto-weld, clean warp, and no NaN positions.

### 3.15 FAR / KER / Trajectories — Tier 3, Risk: Low–High
- **FAR (High):** Verify voxelization matches compound geometry, aerodynamic
  stability matches stock control launch, and zero NREs occur after staging or
  fairing deploy.
- **KER (Low):** Verify displayed total mass, stage delta-V, and TWR match
  unwelded control craft (within 0.1%).
- **Trajectories (Low–Med):** Verify predicted impact point and periapsis match
  unwelded control craft on an identical reentry profile.

---

## 4. Automated Verification (`ModCompatLab`)

`tests/ModCompatLab.cs` is an opt-in, disposable flight test runner (never
bundled in the release DLL) activated with `-trueweld-compat-lab`.

### How It Works
1. Inspects `AssemblyLoader.loadedAssemblies` and `GameData` folders to detect
   which Tier 1/2 mods are actually installed in the running KSP instance.
2. Runs a baseline **Harmony conflict audit** across every TrueWeld patch
   target method (verifying zero patch exceptions and logging any co-resident
   patches from other Harmony owners such as KSPCF or FullAutoStrut).
3. Runs targeted checks for each detected mod:
   - `MakingHistory`: `EnginePlate2` + autostruts weld, warp pack/unpack, stage.
   - `KSPCommunityFixes`: patch coexistence, mass/CoM/MOI accuracy, warp cycle.
   - `ModularFlightIntegrator`: verifies `MassPropertiesPatch` / MFI override
     integrity across resource drain and fixed updates.
   - `B9PartSwitch`: checks subtype module detection, mass/CoM/collider
     invariants, and `ModCompat` inertia invalidation.
   - `MechJeb2`: enables Smart A.S.S. attitude hold (via reflection) and checks
     bounded angular rate & drift on a welded craft.
   - `FullAutoStrut`: weld + rails warp + staging with zero leaked autostrut
     joints.
   - `ReStock`: welds stock/ReStock-replaced parts, checks collider ownership
     and zero inertia fallbacks.
   - `TweakScale` / `SimpleAdjustableFairings` / `StationPartsExpansionRedux`:
     targeted reflection & lifecycle checks whenever installed.
4. Emits `[ModCompatLab] DONE failures=<N> checks=<M> skipped=<S>` and exits
   cleanly.

### Compiling & Running
```powershell
$testKsp = 'C:\Path\To\KSP'
$plugins = Join-Path $testKsp 'GameData\RuntimeWeldPrototype\Plugins'
& 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe' /nologo /target:library `
  "/out:$plugins\ModCompatLab.dll" "/lib:$testKsp\KSP_x64_Data\Managed" `
  /reference:Assembly-CSharp.dll,UnityEngine.dll,UnityEngine.CoreModule.dll,UnityEngine.PhysicsModule.dll,UnityEngine.UI.dll `
  "/reference:$plugins\0Harmony.dll" `
  "/reference:$plugins\RuntimeWeldPrototype.dll" tests\ModCompatLab.cs

# Launch KSP with opt-in flag:
# KSP_x64.exe -monitor 1 -trueweld-compat-lab
```
(Remove `ModCompatLab.dll` and the disposable save folder after completion.)

---

## 5. Community Mod-Tester Checklist

When reporting a mod compatibility issue, include:
1. Exact mod list and versions (`KSP.log` header + `GameData/` listing).
2. `GameData/RuntimeWeldPrototype/PluginData/trueweld-session.log`.
3. `KSP.log` covering the reproduction (load, weld, stage, dock, warp, or
   part switch).
4. Minimal craft file reproducing the issue and expected vs actual behavior
   (body count, joint count, CoM/MOI shift, wobble, exception, or crash).
5. Whether disabling TrueWeld (`F5`/`F9`) resolves the issue on the same mod
   stack.
