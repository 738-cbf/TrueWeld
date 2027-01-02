<p align="center">
  <img src="assets/logo.svg" alt="TrueWeld logo" width="720"/>
</p>

<p align="center">
  <a href="../../releases"><img src="https://img.shields.io/badge/KSP-1.12.5-4265f4.svg?style=flat" alt="KSP 1.12.5"/></a>
  <a href="../../releases"><img src="https://img.shields.io/github/v/release/738-cbf/TrueWeld?include_prereleases&style=flat&logo=github&logoColor=white" alt="Latest release"/></a>
  <a href="../../releases"><img src="https://img.shields.io/github/downloads/738-cbf/TrueWeld/total?style=flat&logo=github&logoColor=white" alt="Total downloads"/></a>
  <img src="https://img.shields.io/badge/status-beta-blue.svg?style=flat" alt="Beta"/>
</p>

<p align="center">
  <a href="../../releases/latest"><strong>&#x2B07; Download Latest Beta Release</strong></a>
</p>

---

# TrueWeld

*Single-rigidbody runtime vessel welding for [Kerbal Space Program (KSP)](https://kerbalspaceprogram.com) 1.12.5.*

TrueWeld keeps KSP's logical part tree, modules, resources, and controls intact while replacing internal joints and per-part `Rigidbody` components with one compound `Rigidbody` per rigid craft.

### Main features

- [x] Automatic rigid-island welding on flight load and unpack
- [x] Stock-matched per-part mass, center of mass, and inertia tensor reconstruction (`StockInertia`, double-precision Jacobi diagonalization)
- [x] Multi-island support for wheels, landing gear, unlocked Klaw pivots, and Breaking Ground robotics (hinges, pistons, rotors, servos; KAL-1000 welds into hull)
- [x] Automatic rewelding on cross-vessel docking and Klaw (`ModuleGrappleNode`) capture — including docking welded craft to robotic stations
- [x] Clean vessel splitting across undocking, decoupling, radial boosters, procedural fairings, and grapple release
- [x] LunaMultiplayer (`0.29.2`) compatibility: reflection-only lock/bubble/remote-vessel awareness and stock-compatible `ProtoVessel` sync
- [x] Mod compatibility layer (`KSPCommunityFixes`, `ModularFlightIntegrator`, `MakingHistory`, `MechJeb2`, `B9PartSwitch`, `TweakScale`, `SimpleAdjustableFairings`, `ReStock`, `FullAutoStrut`, `SSPX`) — see [tests/MOD_COMPATIBILITY.md](./tests/MOD_COMPATIBILITY.md)
- [x] Rails timewarp autostrut suppression so joints do not reappear on unpack
- [x] Automatic recovery after minor leaf-part destruction
- [x] Minimal collapsible in-flight **Enable TrueWeld** toggle and automatic background session logging (`PluginData/trueweld-session.log`)
- [ ] Same-vessel multi-port docking and grappling
- [ ] EVA Kerbals, external command seats, and asteroids/comets
- [ ] CKAN packaging

---

### Installation

1. Download the latest `TrueWeld-*.zip` from the [Releases](../../releases/latest) page.
2. Extract the `GameData/` folder into your KSP root directory (next to `KSP_x64.exe`).
   - If you already have `GameData/000_Harmony/` installed via CKAN or another mod, keep the newer version instead of overwriting it.
3. Launch KSP. Back up your save or press **F5** before testing; **F9** / reloading restores full stock multi-body physics.
4. In flight, use the collapsible **TrueWeld** window (`-` / `+`) to toggle **Enable TrueWeld** on or off.

> **Note:** Disabling TrueWeld stops new welds immediately. Reload a save (**F5** / **F9**) to revert already-welded craft back to stock multi-body physics.

---

### This is in beta!

- **Supported:** KSP 1.12.5 vacuum flight, staging, radial boosters, procedural fairings, standard cross-vessel docking ports, Klaws (locked and unlocked pivots), wheels & landing gear (physical leaf islands), Breaking Ground robotics/servos (multi-island clusters), LunaMultiplayer `0.29.2`, and verified Tier 1/2 mods (`MakingHistory`, `KSPCommunityFixes`, `ModularFlightIntegrator`, `MechJeb2`, `ReStock`, `FullAutoStrut`, `B9PartSwitch`).
- **Still stock, not included in weld:** Launch clamps (auto-welds once staged off), EVA Kerbals, asteroids/comets, external command seats (`KerbalSeat`), and 1-part vessels/debris.
- **Blocked with warning:** Same-vessel multi-port docking and grappling on welded craft.

---

### Bug reports

Logging runs automatically in the background. When reporting an issue, please attach:

1. `GameData/RuntimeWeldPrototype/PluginData/trueweld-session.log`
2. `KSP.log` (from your KSP root directory)
3. A short description of the craft and what triggered the issue (load, dock, undock, stage, warp, etc.).
   *You may also attach the craft file if relevant.*

---

### Building from source

```powershell
# Build Release DLL (no .pdb staged into dist/)
.\build.ps1 -KspRoot "<path-to-KSP>" -Configuration Release

# Package a self-contained release zip under dist/
.\package.ps1 -KspRoot "<path-to-KSP>" -Version "0.3.0-beta.2"
```

---

### Credits & notices

TrueWeld bundles [HarmonyKSP](https://github.com/KSPModdingLibs/HarmonyKSP) (MIT License) for runtime patching. See [THIRD_PARTY_NOTICES.md](./THIRD_PARTY_NOTICES.md) for details.
