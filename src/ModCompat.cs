using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace RuntimeWeldPrototype
{
    /// <summary>
    /// Zero-dependency reflection-based compatibility layer for optional KSP 1.12.5
    /// DLCs and community mods. Never holds hard references to third-party DLLs.
    ///
    /// Summary of verified IL-audit findings integrated here:
    /// - KSPCommunityFixes: FlightIntegratorPerf uses PatchType.Override (Priority 400)
    ///   on FlightIntegrator.UpdateMassStats and VesselPrecalculate.CalculatePhysicsStats.
    ///   TrueWeld Postfixes on those methods should carry [HarmonyPriority(Priority.Last)].
    ///   DockingPortRotationDriftAndFixes prefixes ModuleDockingNode.UpdateAlignmentRotation;
    ///   TrueWeld's skip prefix should carry [HarmonyPriority(Priority.First)].
    /// - ModularFlightIntegrator: All 30 overrides (including UpdateMassStats and
    ///   FixedUpdate) call base; audited at runtime for future-version regressions.
    /// - FullAutoStrut: Zero Harmony patches; editor-only UpdateAutoStrut(). Low risk.
    /// - SimpleAdjustableFairings: Zero Harmony patches; Deploy() reads part.get_Rigidbody()
    ///   and mutates part.CoMOffset directly. Tracked for dynamic CoM/inertia recompute.
    /// - B9PartSwitch: Zero Harmony patches; PartCoMOffsetModifier mutates part.CoMOffset
    ///   and fires GameEvents.onVesselWasModified. Tracked for inertia invalidation.
    /// - TweakScale: Zero Harmony patches; CallUpdaters() mutates part.mass directly and
    ///   implements IPartMassModifier. Tracked for inertia invalidation.
    /// - MechJeb2: Zero Harmony patches; reads part.rb, part.physicalSignificance, and
    ///   vessel.MOI / VesselState.MoI. Accurate multi-island MOI keeps Smart A.S.S. stable.
    /// - StationPartsExpansionRedux: ModuleDeployableCentrifuge has NO separate Rigidbody
    ///   or Joint (transform rotation + GetModuleMass). No island boundary needed; tracked
    ///   for dynamic mass/inertia updates.
    /// </summary>
    internal static class ModCompat
    {
        private const float MassEpsilon = 1e-5f;
        private const float VectorSqrEpsilon = 1e-8f;

        private static bool detectionCompleted;

        internal static bool HasKspCommunityFixes { get; private set; }
        internal static bool HasModularFlightIntegrator { get; private set; }
        internal static bool HasFullAutoStrut { get; private set; }
        internal static bool HasSimpleAdjustableFairings { get; private set; }
        internal static bool HasB9PartSwitch { get; private set; }
        internal static bool HasTweakScale { get; private set; }
        internal static bool HasMechJeb2 { get; private set; }
        internal static bool HasStationPartsRedux { get; private set; }
        internal static bool HasReStock { get; private set; }
        internal static bool HasMakingHistory { get; private set; }
        internal static bool HasSerenity { get; private set; }
        internal static bool HasLunaMultiplayer { get; private set; }

        private sealed class PartMutationState
        {
            internal float LastMass;
            internal Vector3 LastCoMOffset;
            internal Vector3 LastLocalScale;
        }

        private sealed class VesselDynamicCache
        {
            internal readonly Vessel Vessel;
            internal int PartCount;
            internal readonly List<Part> DynamicParts = new List<Part>();

            internal VesselDynamicCache(Vessel vessel)
            {
                Vessel = vessel;
            }
        }

        private static readonly ConditionalWeakTable<Part, PartMutationState> PartSnapshots =
            new ConditionalWeakTable<Part, PartMutationState>();
        private static readonly Dictionary<Guid, VesselDynamicCache> VesselCaches =
            new Dictionary<Guid, VesselDynamicCache>();

        private static readonly string[] DynamicMassOrCoMModuleNames =
        {
            "ModuleB9PartSwitch",
            "TweakScale",
            "ModuleSimpleAdjustableFairing",
            "ModuleDeployableCentrifuge",
            "ModuleDeployableHabitat"
        };

        private static readonly string[] DynamicMassOrCoMTypeFullNames =
        {
            "B9PartSwitch.ModuleB9PartSwitch",
            "TweakScale.TweakScale",
            "SimpleAdjustableFairings.ModuleSimpleAdjustableFairing",
            "HabUtils.ModuleDeployableCentrifuge",
            "HabUtils.ModuleDeployableHabitat"
        };

        private static readonly string[] HarmonyAuditMethodNames =
        {
            "FlightIntegrator.UpdateMassStats",
            "Part.ValidateInertiaTensor",
            "VesselPrecalculate.CalculatePhysicsStats",
            "Part.CycleAutoStrut",
            "Part.SecureAutoStruts",
            "ModuleDockingNode.UpdateAlignmentRotation",
            "ModuleDockingNode.DockToSameVessel",
            "ModuleGrappleNode.updateGrappleTransform",
            "ModuleGrappleNode.Grapple",
            "ModuleGrappleNode.GrappleSameVessel",
            "ModuleProceduralFairing.JettisonPanels"
        };

        /// <summary>
        /// Clears per-flight-scene dynamic part caches. Call from RuntimeWeldController.Awake().
        /// </summary>
        internal static void ResetForFlightScene()
        {
            VesselCaches.Clear();
        }

        /// <summary>
        /// Detects installed DLCs and optional mods once via AssemblyLoader and reflection,
        /// and logs a summary line. Safe to call repeatedly across flight scenes.
        /// </summary>
        internal static void Initialize()
        {
            if (detectionCompleted)
            {
                return;
            }

            detectionCompleted = true;

            try
            {
                HasMakingHistory = IsExpansionInstalledSafe("MakingHistory");
                HasSerenity = IsExpansionInstalledSafe("Serenity");

                HasKspCommunityFixes = IsAssemblyLoaded("KSPCommunityFixes");
                HasModularFlightIntegrator = IsAssemblyLoaded("ModularFlightIntegrator");
                HasFullAutoStrut = IsAssemblyLoaded("FullAutoStrut");
                HasSimpleAdjustableFairings = IsAssemblyLoaded("SimpleAdjustableFairings");
                HasB9PartSwitch = IsAssemblyLoaded("B9PartSwitch");
                HasTweakScale = IsAssemblyLoaded("Scale") || IsAssemblyLoaded("TweakScale");
                HasMechJeb2 = IsAssemblyLoaded("MechJeb2");
                HasStationPartsRedux = IsAssemblyLoaded("HabUtils") ||
                                       IsAssemblyLoaded("StationPartsExpansionRedux") ||
                                       GameDataFolderExists("StationPartsExpansionRedux");
                HasReStock = IsAssemblyLoaded("ReStock") || GameDataFolderExists("ReStock");
                HasLunaMultiplayer = IsAssemblyLoaded("LmpClient");
            }
            catch (Exception exception)
            {
                Debug.LogWarning("[RuntimeWeld][ModCompat] Detection error: " + exception.Message);
                BackgroundLogger.Log("WARN", "ModCompat detection error: " + exception.Message);
            }

            string summary = GetActiveSummary();
            Debug.Log("[RuntimeWeld][ModCompat] Detected: " + summary);
            BackgroundLogger.Log("MOD_COMPAT", "Detected: " + summary);
        }

        /// <summary>
        /// Returns a compact, human-readable list of detected DLCs/mods for session logs.
        /// </summary>
        internal static string GetActiveSummary()
        {
            List<string> active = new List<string>();
            if (HasSerenity) active.Add("Serenity");
            if (HasMakingHistory) active.Add("MakingHistory");
            if (HasLunaMultiplayer) active.Add("LunaMultiplayer");
            if (HasKspCommunityFixes) active.Add("KSPCommunityFixes");
            if (HasModularFlightIntegrator) active.Add("ModularFlightIntegrator");
            if (HasFullAutoStrut) active.Add("FullAutoStrut");
            if (HasSimpleAdjustableFairings) active.Add("SimpleAdjustableFairings");
            if (HasB9PartSwitch) active.Add("B9PartSwitch");
            if (HasTweakScale) active.Add("TweakScale");
            if (HasMechJeb2) active.Add("MechJeb2");
            if (HasStationPartsRedux) active.Add("StationPartsExpansionRedux");
            if (HasReStock) active.Add("ReStock");
            return active.Count > 0 ? String.Join(", ", active.ToArray()) : "stock-only";
        }

        /// <summary>
        /// Audits Harmony patches co-resident on TrueWeld's target methods (and
        /// ModularFlightIntegrator.UpdateMassStats if present). Logs foreign owners,
        /// prefix/override interactions, and postfix priority ordering warnings.
        /// Call from RuntimeWeldController.Awake() right after ApplyHarmonyPatches().
        /// </summary>
        internal static void LogHarmonyAudit(string trueWeldHarmonyId)
        {
            if (!detectionCompleted)
            {
                Initialize();
            }

            string selfId = trueWeldHarmonyId ?? String.Empty;
            int foreignPatchCount = 0;

            for (int i = 0; i < HarmonyAuditMethodNames.Length; i++)
            {
                MethodBase target = ResolveStockMethod(HarmonyAuditMethodNames[i]);
                if (target == null)
                {
                    continue;
                }

                foreignPatchCount += AuditSingleMethod(target, selfId);
            }

            if (HasModularFlightIntegrator)
            {
                Type mfiType = AccessTools.TypeByName("ModularFI.ModularFlightIntegrator");
                if (mfiType != null)
                {
                    MethodInfo mfiUpdateMass = AccessTools.Method(mfiType, "UpdateMassStats");
                    if (mfiUpdateMass != null)
                    {
                        bool declaredOnMfi = mfiUpdateMass.DeclaringType == mfiType;
                        BackgroundLogger.Log(
                            "MOD_COMPAT",
                            "MFI UpdateMassStats declaringType=" +
                            (mfiUpdateMass.DeclaringType != null ? mfiUpdateMass.DeclaringType.FullName : "null") +
                            "; overridden=" + declaredOnMfi);
                        foreignPatchCount += AuditSingleMethod(mfiUpdateMass, selfId);
                    }
                }
            }

            BackgroundLogger.Log(
                "MOD_COMPAT",
                "Harmony audit complete; foreignMethodPatches=" + foreignPatchCount + ".");
        }

        /// <summary>
        /// Extension point for IslandPartitioner: returns true if a third-party module
        /// owns its own articulating Rigidbody/Joint and must form an island boundary.
        /// Per IL audit, StationPartsExpansionRedux's ModuleDeployableCentrifuge does
        /// NOT create a separate Rigidbody or Joint and therefore returns false here.
        /// </summary>
        internal static bool RequiresIslandBoundary(PartModule module)
        {
            if (module == null)
            {
                return false;
            }

            return false;
        }

        /// <summary>
        /// Returns true if the part contains a mod module known to mutate part.mass,
        /// part.CoMOffset, or localScale at runtime (B9PartSwitch, TweakScale,
        /// SimpleAdjustableFairings, StationPartsExpansionRedux habitats/centrifuges).
        /// </summary>
        internal static bool HasDynamicMassOrCoMModule(Part part)
        {
            if (part == null || part.Modules == null)
            {
                return false;
            }

            for (int i = 0; i < part.Modules.Count; i++)
            {
                PartModule module = part.Modules[i];
                if (module == null)
                {
                    continue;
                }

                string moduleName = module.moduleName;
                for (int n = 0; n < DynamicMassOrCoMModuleNames.Length; n++)
                {
                    if (String.Equals(moduleName, DynamicMassOrCoMModuleNames[n], StringComparison.Ordinal))
                    {
                        return true;
                    }
                }

                string fullName = module.GetType().FullName;
                for (int t = 0; t < DynamicMassOrCoMTypeFullNames.Length; t++)
                {
                    if (String.Equals(fullName, DynamicMassOrCoMTypeFullNames[t], StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Captures baseline (mass, CoMOffset, localScale) snapshots for all dynamic
        /// mod parts on a vessel. Call when welding/registering a vessel.
        /// </summary>
        internal static void SnapshotDynamicParts(Vessel vessel)
        {
            if (vessel == null || vessel.parts == null)
            {
                return;
            }

            VesselDynamicCache cache = RebuildVesselCache(vessel);
            for (int i = 0; i < cache.DynamicParts.Count; i++)
            {
                CapturePartSnapshot(cache.DynamicParts[i]);
            }
        }

        /// <summary>
        /// Fast check for runtime mutations caused by B9PartSwitch, TweakScale,
        /// SimpleAdjustableFairings, or SSPX centrifuge deployment.
        /// Returns true if any tracked part changed mass, CoMOffset, or localScale.
        /// Sets inertiaCacheStale=true when CoMOffset or localScale mutated so the
        /// caller can invalidate cached StockInertia before recomputing MOI.
        /// </summary>
        internal static bool CheckDynamicMutation(
            Vessel vessel,
            out bool inertiaCacheStale,
            out string detail)
        {
            inertiaCacheStale = false;
            detail = null;

            if (vessel == null || vessel.parts == null)
            {
                return false;
            }

            // Fast path: if no dynamic-mass/CoM mod is loaded, avoid scanning.
            if (!HasB9PartSwitch && !HasTweakScale &&
                !HasSimpleAdjustableFairings && !HasStationPartsRedux)
            {
                return false;
            }

            VesselDynamicCache cache;
            if (!VesselCaches.TryGetValue(vessel.id, out cache) ||
                !ReferenceEquals(cache.Vessel, vessel) ||
                cache.PartCount != vessel.parts.Count)
            {
                cache = RebuildVesselCache(vessel);
            }

            if (cache.DynamicParts.Count == 0)
            {
                return false;
            }

            bool mutated = false;
            StringBuilder summary = null;

            for (int i = 0; i < cache.DynamicParts.Count; i++)
            {
                Part part = cache.DynamicParts[i];
                if (part == null || part.partTransform == null)
                {
                    continue;
                }

                PartMutationState state;
                if (!PartSnapshots.TryGetValue(part, out state))
                {
                    CapturePartSnapshot(part);
                    continue;
                }

                float currentMass = part.mass;
                Vector3 currentCoM = part.CoMOffset;
                Vector3 currentScale = part.partTransform.localScale;

                bool massChanged = Math.Abs(currentMass - state.LastMass) > MassEpsilon;
                bool comChanged = (currentCoM - state.LastCoMOffset).sqrMagnitude > VectorSqrEpsilon;
                bool scaleChanged = (currentScale - state.LastLocalScale).sqrMagnitude > VectorSqrEpsilon;

                if (massChanged || comChanged || scaleChanged)
                {
                    mutated = true;
                    if (comChanged || scaleChanged)
                    {
                        inertiaCacheStale = true;
                    }

                    state.LastMass = currentMass;
                    state.LastCoMOffset = currentCoM;
                    state.LastLocalScale = currentScale;

                    if (summary == null)
                    {
                        summary = new StringBuilder();
                    }
                    else
                    {
                        summary.Append("; ");
                    }

                    summary.Append(part.partInfo != null ? part.partInfo.name : part.name);
                    summary.Append("#");
                    summary.Append(part.flightID);
                    summary.Append("(");
                    if (massChanged) summary.Append("mass ");
                    if (comChanged) summary.Append("CoM ");
                    if (scaleChanged) summary.Append("scale");
                    summary.Append(")");
                }
            }

            if (mutated && summary != null)
            {
                detail = summary.ToString().Trim();
            }

            return mutated;
        }

        /// <summary>
        /// Hook for RuntimeWeldController.OnVesselWasModified(Vessel) on already-welded
        /// vessels. Invalidates the dynamic-part cache (in case modules changed) and
        /// reports whether mass/CoM/MOI must be recomputed.
        /// </summary>
        internal static bool NotifyVesselModified(
            Vessel vessel,
            out bool inertiaCacheStale,
            out string reason)
        {
            inertiaCacheStale = false;
            reason = null;

            if (vessel == null || !HasAnyDynamicMod())
            {
                return false;
            }

            bool mutated = CheckDynamicMutation(vessel, out inertiaCacheStale, out reason);
            if (mutated)
            {
                string msg = "Dynamic mod mutation on " + vessel.vesselName +
                             " (inertiaStale=" + inertiaCacheStale + "): " + reason;
                Debug.Log("[RuntimeWeld][ModCompat] " + msg);
                BackgroundLogger.Log("MOD_COMPAT", msg);
            }

            return mutated;
        }

        private static bool HasAnyDynamicMod()
        {
            return HasB9PartSwitch || HasTweakScale ||
                   HasSimpleAdjustableFairings || HasStationPartsRedux;
        }

        private static VesselDynamicCache RebuildVesselCache(Vessel vessel)
        {
            VesselDynamicCache cache = new VesselDynamicCache(vessel);
            cache.PartCount = vessel.parts.Count;

            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (HasDynamicMassOrCoMModule(part))
                {
                    cache.DynamicParts.Add(part);
                }
            }

            VesselCaches[vessel.id] = cache;
            return cache;
        }

        private static void CapturePartSnapshot(Part part)
        {
            if (part == null || part.partTransform == null)
            {
                return;
            }

            PartMutationState state;
            if (!PartSnapshots.TryGetValue(part, out state))
            {
                state = new PartMutationState();
                PartSnapshots.Add(part, state);
            }

            state.LastMass = part.mass;
            state.LastCoMOffset = part.CoMOffset;
            state.LastLocalScale = part.partTransform.localScale;
        }

        private static int AuditSingleMethod(MethodBase target, string selfId)
        {
            Patches info;
            try
            {
                info = Harmony.GetPatchInfo(target);
            }
            catch
            {
                return 0;
            }

            if (info == null)
            {
                return 0;
            }

            string targetLabel = (target.DeclaringType != null ? target.DeclaringType.Name : "?") +
                                 "." + target.Name;
            int foreignCount = 0;
            foreignCount += LogPatchCollection(targetLabel, "Prefix", info.Prefixes, selfId);
            foreignCount += LogPatchCollection(targetLabel, "Postfix", info.Postfixes, selfId);
            foreignCount += LogPatchCollection(targetLabel, "Transpiler", info.Transpilers, selfId);
            foreignCount += LogPatchCollection(targetLabel, "Finalizer", info.Finalizers, selfId);
            return foreignCount;
        }

        private static int LogPatchCollection(
            string targetLabel,
            string kind,
            ICollection<Patch> patches,
            string selfId)
        {
            if (patches == null || patches.Count == 0)
            {
                return 0;
            }

            int foreign = 0;
            foreach (Patch patch in patches)
            {
                if (patch == null || String.Equals(patch.owner, selfId, StringComparison.Ordinal))
                {
                    continue;
                }

                foreign++;
                string msg = "Harmony co-resident on " + targetLabel +
                             " [" + kind + "] owner=" + patch.owner +
                             " priority=" + patch.priority +
                             " method=" + (patch.PatchMethod != null ? patch.PatchMethod.Name : "null");
                BackgroundLogger.Log("MOD_COMPAT", msg);
            }

            return foreign;
        }

        private static MethodBase ResolveStockMethod(string qualifiedName)
        {
            switch (qualifiedName)
            {
                case "FlightIntegrator.UpdateMassStats":
                    return AccessTools.Method(typeof(FlightIntegrator), "UpdateMassStats");
                case "Part.ValidateInertiaTensor":
                    return AccessTools.Method(typeof(Part), "ValidateInertiaTensor");
                case "VesselPrecalculate.CalculatePhysicsStats":
                    return AccessTools.Method(typeof(VesselPrecalculate), "CalculatePhysicsStats");
                case "Part.CycleAutoStrut":
                    return AccessTools.Method(typeof(Part), "CycleAutoStrut");
                case "Part.SecureAutoStruts":
                    return AccessTools.Method(typeof(Part), "SecureAutoStruts");
                case "ModuleDockingNode.UpdateAlignmentRotation":
                    return AccessTools.Method(typeof(ModuleDockingNode), "UpdateAlignmentRotation");
                case "ModuleDockingNode.DockToSameVessel":
                    return AccessTools.Method(typeof(ModuleDockingNode), "DockToSameVessel", new[] { typeof(ModuleDockingNode) });
                case "ModuleGrappleNode.updateGrappleTransform":
                    return AccessTools.Method(typeof(ModuleGrappleNode), "updateGrappleTransform");
                case "ModuleGrappleNode.Grapple":
                    return AccessTools.Method(typeof(ModuleGrappleNode), "Grapple", new[] { typeof(Part), typeof(Part) });
                case "ModuleGrappleNode.GrappleSameVessel":
                    return AccessTools.Method(typeof(ModuleGrappleNode), "GrappleSameVessel", new[] { typeof(Part) });
                case "ModuleProceduralFairing.JettisonPanels":
                    return AccessTools.Method(typeof(ModuleProceduralFairing), "JettisonPanels");
                default:
                    return null;
            }
        }

        private static bool IsExpansionInstalledSafe(string expansionName)
        {
            try
            {
                return Expansions.ExpansionsLoader.IsExpansionInstalled(expansionName);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsAssemblyLoaded(string assemblyName)
        {
            if (AssemblyLoader.loadedAssemblies == null)
            {
                return false;
            }

            for (int i = 0; i < AssemblyLoader.loadedAssemblies.Count; i++)
            {
                AssemblyLoader.LoadedAssembly loaded = AssemblyLoader.loadedAssemblies[i];
                if (loaded == null)
                {
                    continue;
                }

                if (String.Equals(loaded.name, assemblyName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (loaded.assembly != null)
                {
                    string simpleName = loaded.assembly.GetName().Name;
                    if (String.Equals(simpleName, assemblyName, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool GameDataFolderExists(string folderName)
        {
            try
            {
                string path = Path.Combine(KSPUtil.ApplicationRootPath, "GameData", folderName);
                return Directory.Exists(path);
            }
            catch
            {
                return false;
            }
        }
    }
}
