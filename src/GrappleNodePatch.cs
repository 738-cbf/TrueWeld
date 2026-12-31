using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace RuntimeWeldPrototype
{
    /// <summary>
    /// ModuleGrappleNode keeps its FSM running on a physicsless part. Its contact
    /// predicate has one direct Part.rb velocity read (on this.part); otherPart
    /// already uses Part.get_Rigidbody(). Redirect Part.rb to the welded root body
    /// and block same-vessel grapple contact while welded.
    /// </summary>
    [HarmonyPatch]
    internal static class GrappleNodeVelocityPatch
    {
        private static readonly FieldInfo PartRigidbodyField =
            AccessTools.Field(typeof(Part), "rb");
        private static readonly FieldInfo OtherPartField =
            AccessTools.Field(typeof(ModuleGrappleNode), "otherPart");
        private static readonly MethodInfo PartGetRigidbodyMethod =
            AccessTools.PropertyGetter(typeof(Part), "Rigidbody");
        private static readonly MethodInfo EffectiveRigidbodyMethod =
            AccessTools.Method(typeof(DockingNodeVelocityPatch), "GetEffectiveRigidbody");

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

            MethodInfo preferred = AccessTools.Method(typeof(ModuleGrappleNode), "<SetupFSM>b__50_13");
            if (MatchesGrapplePredicate(preferred, requireGetRigidbody: false))
            {
                return preferred;
            }

            MethodInfo[] methods = typeof(ModuleGrappleNode).GetMethods(
                BindingFlags.Instance | BindingFlags.NonPublic);
            MethodInfo fallback = null;
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo candidate = methods[i];
                if (MatchesGrapplePredicate(candidate, requireGetRigidbody: true))
                {
                    return candidate;
                }

                if (fallback == null && MatchesGrapplePredicate(candidate, requireGetRigidbody: false))
                {
                    fallback = candidate;
                }
            }

            return fallback;
        }

        private static bool MatchesGrapplePredicate(MethodInfo method, bool requireGetRigidbody)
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
                bool loadsRb = false;
                bool callsGetRigidbody = false;
                for (int i = 0; i < instructions.Count; i++)
                {
                    CodeInstruction instruction = instructions[i];
                    if (instruction.opcode == OpCodes.Ldfld &&
                        Equals(instruction.operand, PartRigidbodyField))
                    {
                        loadsRb = true;
                    }
                    else if (PartGetRigidbodyMethod != null &&
                             (instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) &&
                             Equals(instruction.operand, PartGetRigidbodyMethod))
                    {
                        callsGetRigidbody = true;
                    }
                }

                return loadsRb && (!requireGetRigidbody || callsGetRigidbody);
            }
            catch
            {
                return false;
            }
        }

        private static bool Prefix(ModuleGrappleNode __instance, ref bool __result)
        {
            if (__instance == null || __instance.part == null)
            {
                return true;
            }

            if (DockingNodeVelocityPatch.GetEffectiveRigidbody(__instance.part) == null)
            {
                __result = false;
                return false;
            }

            Vessel vessel = __instance.part.vessel;
            Part otherPart = OtherPartField != null
                ? OtherPartField.GetValue(__instance) as Part
                : null;
            if (otherPart != null && otherPart.vessel == vessel &&
                (WeldRegistry.IsWelded(vessel) || __instance.part.rb == null))
            {
                __result = false;
                return false;
            }

            return true;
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
    }

    /// <summary>
    /// Defense-in-depth guard: updateGrappleTransform dereferences pivotJoint
    /// without a null check and reads joint references during LateUpdate.
    /// Skip it while the grapple part has no Rigidbody of its own.
    /// </summary>
    [HarmonyPatch(typeof(ModuleGrappleNode), "updateGrappleTransform")]
    internal static class GrappleNodeTransformPatch
    {
        private static bool Prefix(ModuleGrappleNode __instance)
        {
            return __instance != null &&
                   __instance.part != null &&
                   __instance.part.rb != null;
        }
    }

    /// <summary>
    /// ModuleGrappleNode.Grapple saves world poses of all FULL-physics parts
    /// into a dictionary before calling Part.Couple(), then restores them after
    /// coupling. If a welded grapple part is promoted (or a welded vessel is
    /// restored to stock physics) inside onPartCouple instead of before Grapple()
    /// builds that dictionary, restoring its pose throws KeyNotFoundException.
    /// Handle both cases up front here.
    /// </summary>
    [HarmonyPatch(typeof(ModuleGrappleNode), "Grapple", new[] { typeof(Part), typeof(Part) })]
    internal static class GrappleNodeCapturePatch
    {
        private static void Prefix(ModuleGrappleNode __instance, Part other, Part dockerSide)
        {
            if (__instance == null || __instance.part == null || other == null)
            {
                return;
            }

            Vessel fromVessel = __instance.part.vessel;
            Vessel toVessel = other.vessel;
            if (fromVessel == null || toVessel == null || fromVessel == toVessel)
            {
                return;
            }

            bool tracked = WeldRegistry.IsWelded(fromVessel) ||
                           WeldRegistry.IsWelded(toVessel) ||
                           RuntimeWeldController.HasDemotedPhysicalParts(fromVessel) ||
                           RuntimeWeldController.HasDemotedPhysicalParts(toVessel);
            if (!tracked)
            {
                return;
            }

            string skipReason;
            if (!RuntimeWeldController.CanAutoReweldCouple(fromVessel, toVessel, out skipReason))
            {
                RuntimeWeldController.RestoreStockPhysics(fromVessel, skipReason);
                RuntimeWeldController.RestoreStockPhysics(toVessel, skipReason);
                return;
            }

            PromoteBeforeGrapple(__instance.part, __instance.part == dockerSide);
            PromoteBeforeGrapple(other, other == dockerSide);
        }

        private static void PromoteBeforeGrapple(Part part, bool isDockerSide)
        {
            if (part == null || part.rb != null || part.vessel == null || !WeldRegistry.IsWelded(part.vessel))
            {
                return;
            }

            part.PromoteToPhysicalPart();
            if (!isDockerSide && part.parent != null)
            {
                part.CreateAttachJoint(part.attachMode);
            }
        }
    }

    /// <summary>
    /// Same-vessel grappling creates a PartJoint directly between physicsless
    /// parts on a welded vessel. Block it cleanly with a message.
    /// </summary>
    [HarmonyPatch(typeof(ModuleGrappleNode), "GrappleSameVessel", new[] { typeof(Part) })]
    internal static class GrappleNodeSameVesselPatch
    {
        private static bool Prefix(ModuleGrappleNode __instance)
        {
            if (__instance != null && __instance.part != null &&
                WeldRegistry.IsWelded(__instance.part.vessel))
            {
                string message = "Blocked same-vessel grapple on welded vessel " +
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
