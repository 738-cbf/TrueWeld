using System.Collections;
using HarmonyLib;

namespace RuntimeWeldPrototype
{
    /// <summary>
    /// Vessel.GoOffRails -> Part.Unpack -> Part.ResetJoints calls CycleAutoStrut,
    /// which starts SecureAutoStruts and attempts to create ConfigurableJoints on
    /// physicsless welded parts (leaking world-anchored joints or calling
    /// Debug.Break()). Suppress autostrut rebuild while a vessel is welded without
    /// mutating the player's saved autoStrutMode values.
    /// </summary>
    [HarmonyPatch(typeof(Part), "CycleAutoStrut")]
    internal static class AutoStrutCyclePatch
    {
        private static bool Prefix(Part __instance)
        {
            return __instance == null || !WeldRegistry.IsWelded(__instance.vessel);
        }
    }

    [HarmonyPatch(typeof(Part), "SecureAutoStruts")]
    internal static class AutoStrutSecurePatch
    {
        private static bool Prefix(Part __instance, ref IEnumerator __result)
        {
            if (__instance != null && WeldRegistry.IsWelded(__instance.vessel))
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
