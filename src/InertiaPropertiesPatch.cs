using HarmonyLib;

namespace RuntimeWeldPrototype
{
    /// <summary>
    /// KSP validates every physical Part's cached inertia tensor each fixed
    /// update. A welded island root has a cached tensor that only describes its
    /// own original part, so restore the aggregate island tensor after stock
    /// has applied the root-part value.
    /// </summary>
    [HarmonyPatch(typeof(Part), "ValidateInertiaTensor")]
    internal static class InertiaPropertiesPatch
    {
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Part __instance)
        {
            if (__instance != null && __instance.vessel != null)
            {
                WeldRegistry.RestoreInertiaProperties(__instance);
            }
        }
    }
}
