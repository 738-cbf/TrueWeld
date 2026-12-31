# TrueWeld roadmap

This file tracks work required to move from the current prototype to a public
beta. Items are ordered by dependency and risk rather than promised release.

## Current staging / shareable alpha: 0.3.0-alpha.15

- [x] Dock two initially welded vessels and confirm the combined vessel settles
  to one Rigidbody and zero physics joints without SAS instability or drift.
- [x] Confirm `KSP.log` contains the docking capture/merge messages followed by
  a successful `[RuntimeWeld][Topology]` snapshot, with no
  `ModuleDockingNode.get_RotationJoint` exception and with both
  `transformMismatches=0` and `colliderBodyMismatches=0`.
- [x] Undock into two rigid compounds and redock. Exercise the same cycle
  with only the approaching or receiving vessel welded.
- [x] Fly both craft independently after undock (20/20 STEER/HOLD pairs in
  `DockLab`, `0` idle fuel, `0` exceptions).
- [x] Support automatic initial weld on load/unpack/eligibility, streamlined
  Enable/Disable Release UI, and automatic background session logging.
- [x] Support locked-pivot cross-vessel `ModuleGrappleNode` (Klaw) capture,
  hold, and release (2/2 cycles passed in `AlphaLab`).
- [x] Suppress autostrut rebuilds across rails timewarp / unpack and recover
  cleanly from leaf-part destruction (`onPartDie`).
- [ ] Exercise a larger station with ports off the root, SAS already active on
  approach, and free-flight docking.

## Next topology work

- [ ] Check automation-off docking, packed/unpacked transitions, rapid
  undock during reconciliation and round-trip save/reload of docked craft.
- [ ] Add same-vessel multi-port docking and undocking handling.
- [ ] Handle uncontrolled joint failure, part destruction, and crash breakup.
- [ ] Define behavior for fuel-line, strut, autostrut, and same-vessel collision
  relationships across every topology transaction.
- [ ] Add recovery and rollback when a topology operation cannot reach a valid
  one-body state.
- [ ] Add per-vessel opt-out in addition to persistent global automation toggles.
- [x] Beta: expose a persistent menu toggle to automatically weld eligible
  vessels on load. (Shipped early in `0.3.0-alpha.15`.)

## Physics fidelity

- [x] Replace the now-preserved uniform-density `ResetInertiaTensor()` output with an aggregate
  inertia tensor calculated from per-part masses, centers, and orientations.
  (`StockInertia.cs`, double-precision Jacobi diagonalization.)
- [x] Validate center-of-mass and MOI accuracy during asymmetric fuel drain
  (stock Ariane 5: `comErr=6.3 mm`, `maxMoiRelErr=0.34%` on 114 t).
- [ ] Verify torque, RCS, engine gimbal, aerodynamic force, buoyancy, collision,
  and thermal-force behavior against stock controls.
- [ ] Decide how flexible or intentionally non-rigid subassemblies opt out.

## Performance and telemetry

- [ ] Replace the every-fixed-step full part scan with dirty tracking or
  incremental mass/resource updates; the current scan costs about 0.36 ms per
  physics step on the tested 500-part vessel.
- [ ] Record topology event duration, reweld duration, and result counts in the
  benchmark CSV.
- [ ] Add a test case that drops below 1.0x simulation rate before welding to
  measure recovered physics headroom.
- [ ] Build repeatable craft and test protocols for regression comparisons.

## Mod compatibility and public API

- [ ] Publish stable before/after weld and topology transaction events.
- [ ] Provide a small API for eligibility vetoes, temporary unweld requests, and
  module-specific compatibility adapters.
- [ ] Detect optional mods without hard dependencies and log active compatibility
  modes and Harmony patch conflicts.
- [ ] Test stock, KSP Community Fixes, joint reinforcement, both together, and a
  representative visual/performance mod stack.
- [ ] Ensure joint reinforcement owns joints during any stock-physics transition
  without either mod repeatedly rebuilding the other's work.
- [ ] Audit custom `PartModule` behavior and maintain a configurable allow/deny
  mechanism with safe vessel-level fallback.

## Beta packaging and maintenance

- [ ] Finalize the TrueWeld assembly, namespace, and GameData folder migration
  without leaving duplicate prototype DLLs installed.
- [ ] Choose and add a project license before making the repository public.
- [ ] Add version metadata, CKAN/netkan packaging, dependency declarations, and
  clean upgrade/uninstall behavior.
- [ ] Add automated builds plus static checks; keep runtime KSP flight tests as a
  documented manual gate.
- [ ] Write user documentation, compatibility notes, known limitations, and a
  useful support-log checklist.
