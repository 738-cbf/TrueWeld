using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace RuntimeWeldPrototype
{
    /// <summary>
    /// A physicsless docking port still needs its stock FSM for acquisition,
    /// magnetic alignment, capture, and undocking. The FSM routes forces through
    /// Part.AddForce*, which already reaches the welded root body. Its capture
    /// predicate has two direct Part.rb velocity reads, so redirect only those
    /// reads to the vessel's effective root body.
    /// </summary>
    [HarmonyPatch]
    internal static class DockingNodeVelocityPatch
    {
        private static readonly FieldInfo PartRigidbodyField =
            AccessTools.Field(typeof(Part), "rb");
        private static readonly MethodInfo EffectiveRigidbodyMethod =
            AccessTools.Method(typeof(DockingNodeVelocityPatch), "GetEffectiveRigidbody");
        private static readonly MethodInfo CheckDockContactMethod =
            AccessTools.Method(typeof(ModuleDockingNode), "CheckDockContact");

        private static bool Prepare()
        {
            return ResolveTargetMethod() != null;
        }

        private static MethodBase TargetMethod()
        {
            return ResolveTargetMethod();
        }

        internal static MethodBase ResolveTargetMethod()
        {
            if (PartRigidbodyField == null)
            {
                return null;
            }

            MethodInfo preferred = AccessTools.Method(typeof(ModuleDockingNode), "<SetupFSM>b__142_19");
            if (MatchesDockingPredicate(preferred, requireCheckDockContact: false, minRbLoads: 1))
            {
                return preferred;
            }

            MethodInfo[] methods = typeof(ModuleDockingNode).GetMethods(
                BindingFlags.Instance | BindingFlags.NonPublic);
            MethodInfo fallback = null;
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo candidate = methods[i];
                if (MatchesDockingPredicate(candidate, requireCheckDockContact: true, minRbLoads: 1))
                {
                    return candidate;
                }

                if (fallback == null &&
                    MatchesDockingPredicate(candidate, requireCheckDockContact: false, minRbLoads: 2))
                {
                    fallback = candidate;
                }
            }

            return fallback;
        }

        private static bool MatchesDockingPredicate(
            MethodInfo method,
            bool requireCheckDockContact,
            int minRbLoads)
        {
            if (method == null || method.ReturnType != typeof(bool))
            {
                return false;
            }

            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length != 1 || parameters[0].ParameterType != typeof(KFSMState))
            {
                return false;
            }

            try
            {
                List<CodeInstruction> instructions = PatchProcessor.GetOriginalInstructions(method);
                int rbLoads = 0;
                bool callsCheckDockContact = false;
                for (int i = 0; i < instructions.Count; i++)
                {
                    CodeInstruction instruction = instructions[i];
                    if (instruction.opcode == OpCodes.Ldfld &&
                        Equals(instruction.operand, PartRigidbodyField))
                    {
                        rbLoads++;
                    }
                    else if (CheckDockContactMethod != null &&
                             (instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) &&
                             Equals(instruction.operand, CheckDockContactMethod))
                    {
                        callsCheckDockContact = true;
                    }
                }

                return rbLoads >= minRbLoads && (!requireCheckDockContact || callsCheckDockContact);
            }
            catch
            {
                return false;
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Ldfld &&
                    Equals(instruction.operand, PartRigidbodyField))
                {
                    CodeInstruction replacement =
                        new CodeInstruction(OpCodes.Call, EffectiveRigidbodyMethod);
                    replacement.labels.AddRange(instruction.labels);
                    replacement.blocks.AddRange(instruction.blocks);
                    yield return replacement;
                }
                else
                {
                    yield return instruction;
                }
            }
        }

        internal static Rigidbody GetEffectiveRigidbody(Part part)
        {
            if (part == null)
            {
                return null;
            }

            if (part.rb != null)
            {
                return part.rb;
            }

            Rigidbody islandRb = part.Rigidbody;
            if (islandRb != null)
            {
                return islandRb;
            }

            Vessel vessel = part.vessel;
            if (vessel != null && vessel.rootPart != null)
            {
                return vessel.rootPart.rb;
            }

            return null;
        }
    }

    /// <summary>
    /// Stock keeps its docking-port rotation updater enabled when TrueWeld
    /// deliberately reactivates a physicsless port's FSM. Acquisition and
    /// capture remain active; only the inapplicable joint-rotation update is
    /// skipped while the port has no Rigidbody of its own.
    /// </summary>
    [HarmonyPatch(typeof(ModuleDockingNode), "UpdateAlignmentRotation")]
    internal static class DockingNodeRotationPatch
    {
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(ModuleDockingNode __instance)
        {
            return __instance == null ||
                   __instance.part == null ||
                   __instance.part.rb != null;
        }
    }

    /// <summary>
    /// Same-vessel docking creates a PartJoint directly between two physicsless
    /// ports on a welded vessel, which triggers PartJoint errors and Debug.Break().
    /// </summary>
    [HarmonyPatch(typeof(ModuleDockingNode), "DockToSameVessel", new[] { typeof(ModuleDockingNode) })]
    internal static class DockingNodeSameVesselPatch
    {
        private static bool Prefix(ModuleDockingNode __instance)
        {
            if (__instance != null && __instance.part != null &&
                WeldRegistry.IsWelded(__instance.part.vessel))
            {
                string message = "Blocked same-vessel docking on welded vessel " +
                                 __instance.part.vessel.vesselName + " (unsupported in alpha).";
                Debug.LogWarning("[RuntimeWeld] " + message);
                BackgroundLogger.Log("WARN", message);
                ScreenMessages.PostScreenMessage("TrueWeld: " + message, 6f, ScreenMessageStyle.UPPER_CENTER);
                return false;
            }

            return true;
        }
    }
}
