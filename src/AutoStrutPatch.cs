using System.Collections;
using HarmonyLib;

namespace RuntimeWeldPrototype
{
    /// <summary>
    /// Vessel.GoOffRails -> Part.Unpack -> Part.ResetJoints, docking, staging, and
    /// topology transitions call CycleAutoStrut / SecureAutoStruts, which attempt to
    /// create ConfigurableJoints on physicsless or demoted parts (leaking
    /// world-anchored joints, injecting uncached Rigidbodies, or calling Debug.Break()).
    /// Suppress autostrut rebuild while a vessel is welded, transitioning through a
    /// weld/couple/reconcile cycle, or still carries demoted non-root parts, without
    /// mutating the player's saved autoStrutMode values.
    /// </summary>
    internal static class AutoStrutSuppression
    {
        internal static bool ShouldSuppressAutoStruts(Part part)
        {
            if (part == null || part.vessel == null)
            {
                return false;
            }

            Vessel vessel = part.vessel;
            if (WeldRegistry.IsWelded(vessel))
            {
                return true;
            }

            if (RuntimeWeldController.IsVesselWeldTransitioning(vessel))
            {
                return true;
            }

            if (part != vessel.rootPart && part.rb == null && !StockInertia.IsStockPhysicsless(part))
            {
                return true;
            }

            if (part.autoStrutMode != Part.AutoStrutMode.Off &&
                RuntimeWeldController.HasDemotedPhysicalParts(vessel))
            {
                return true;
            }

            return false;
        }
    }

    [HarmonyPatch(typeof(Part), "CycleAutoStrut")]
    internal static class AutoStrutCyclePatch
    {
        private static bool Prefix(Part __instance)
        {
            return !AutoStrutSuppression.ShouldSuppressAutoStruts(__instance);
        }
    }

    [HarmonyPatch(typeof(Part), "SecureAutoStruts")]
    internal static class AutoStrutSecurePatch
    {
        private static bool Prefix(Part __instance, ref IEnumerator __result)
        {
            if (AutoStrutSuppression.ShouldSuppressAutoStruts(__instance))
            {
                __result = EmptyEnumerator();
                return false;
            }

            return true;
        }

        private static IEnumerator EmptyEnumerator()
        {
            yield break;
        }
    }
}
