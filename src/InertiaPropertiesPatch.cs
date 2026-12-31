using HarmonyLib;

namespace RuntimeWeldPrototype
{
    /// <summary>
    /// KSP validates every physical Part's cached inertia tensor each fixed
    /// update. A welded vessel has one physical root whose cached tensor only
    /// describes that original part, so restore the compound-vessel tensor after
    /// stock has applied the root-part value.
    /// </summary>
    [HarmonyPatch(typeof(Part), "ValidateInertiaTensor")]
    internal static class InertiaPropertiesPatch
    {
        private static void Postfix(Part __instance)
        {
            if (__instance != null && __instance.vessel != null &&
                __instance.vessel.rootPart == __instance)
            {
                WeldRegistry.RestoreInertiaProperties(__instance.vessel);
            }
        }
    }
}
