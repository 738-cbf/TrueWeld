using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace RuntimeWeldPrototype
{
    /// <summary>
    /// Stock fairing deployment reads motion directly from the fairing base's
    /// Rigidbody before creating the jettisoned panel objects. A welded fairing
    /// base is physicsless, so route those reads to the compound root body while
    /// preserving the fairing base's logical center for rotational velocity.
    /// </summary>
    [HarmonyPatch(typeof(ModuleProceduralFairing), "JettisonPanels")]
    internal static class ProceduralFairingPatch
    {
        private static readonly FieldInfo PartRigidbodyField =
            AccessTools.Field(typeof(Part), "rb");
        private static readonly MethodInfo EffectiveRigidbodyMethod =
            AccessTools.Method(typeof(ProceduralFairingPatch), "GetEffectiveRigidbody");
        private static readonly MethodInfo WorldCenterGetter =
            AccessTools.PropertyGetter(typeof(Rigidbody), "worldCenterOfMass");
        private static readonly MethodInfo AdjustWorldCenterMethod =
            AccessTools.Method(typeof(ProceduralFairingPatch), "AdjustWorldCenter");

        private static void Prefix(ModuleProceduralFairing __instance)
        {
            if (UsesWeldedRootBody(__instance))
            {
                Debug.Log("[RuntimeWeld] Routing procedural fairing deployment through welded root Rigidbody.");
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            if (PartRigidbodyField == null || EffectiveRigidbodyMethod == null ||
                WorldCenterGetter == null || AdjustWorldCenterMethod == null)
            {
                throw new MissingMemberException(
                    "Could not locate the stock procedural-fairing Rigidbody accessors.");
            }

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
                    continue;
                }

                yield return instruction;

                if (instruction.opcode == OpCodes.Callvirt &&
                    Equals(instruction.operand, WorldCenterGetter))
                {
                    // The root body's world center is the vessel CoM. Stock
                    // needs the fairing base center here to add its rotational
                    // point velocity to the ejected panels.
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call, AdjustWorldCenterMethod);
                }
            }
        }

        private static Rigidbody GetEffectiveRigidbody(Part part)
        {
            if (part == null)
            {
                return null;
            }

            if (part.rb != null)
            {
                return part.rb;
            }

            Vessel vessel = part.vessel;
            if (WeldRegistry.IsWelded(vessel))
            {
                Rigidbody islandRb = part.Rigidbody;
                if (islandRb != null)
                {
                    return islandRb;
                }

                if (vessel.rootPart != null)
                {
                    return vessel.rootPart.rb;
                }
            }

            return null;
        }

        private static Vector3 AdjustWorldCenter(
            Vector3 rigidbodyWorldCenter,
            ModuleProceduralFairing fairing)
        {
            if (!UsesWeldedRootBody(fairing))
            {
                return rigidbodyWorldCenter;
            }

            Part part = fairing.part;
            return part.partTransform.TransformPoint(part.CoMOffset);
        }

        private static bool UsesWeldedRootBody(ModuleProceduralFairing fairing)
        {
            if (fairing == null || fairing.part == null || fairing.part.rb != null)
            {
                return false;
            }

            Vessel vessel = fairing.part.vessel;
            return WeldRegistry.IsWelded(vessel) && vessel.rootPart != null &&
                   vessel.rootPart.rb != null;
        }
    }
}
