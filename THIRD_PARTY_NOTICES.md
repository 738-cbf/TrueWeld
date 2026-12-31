# Third-party notices

## HarmonyKSP / Harmony

The prototype depends on the community KSP distribution of Harmony 2:

- https://github.com/KSPModdingLibs/HarmonyKSP
- https://github.com/pardeike/Harmony

HarmonyKSP and Harmony are distributed under the MIT License. The unmodified
KSP distribution and its license are vendored under `third_party/HarmonyKSP`;
the build and install scripts stage files from there.

## Reference implementations reviewed

The following projects were reviewed for public API usage and design precedent;
their source is not copied into this prototype:

- KSP Community Fixes (MIT): https://github.com/KSPModdingLibs/KSPCommunityFixes
- Kerbal Joint Reinforcement Continued (GNU GPL v3):
  https://github.com/KSP-RO/Kerbal-Joint-Reinforcement-Continued
- UbioWeld Continuum (see upstream repository for its multi-license terms):
  https://github.com/net-lisias-ksp/UbioWeldContinuum
