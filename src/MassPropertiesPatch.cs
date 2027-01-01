using HarmonyLib;

namespace RuntimeWeldPrototype
{
    /// <summary>
    /// Stock KSP deliberately resets each physical part's Rigidbody mass and
    /// center of mass in FlightIntegrator.UpdateMassStats. A welded vessel
    /// maintains per-island aggregate Rigidbodies, so correct them immediately
    /// after the stock update (and after any other mod's Postfix such as
    /// KSPCommunityFixes) before the rest of physics integration runs.
    /// </summary>
    [HarmonyPatch(typeof(FlightIntegrator), "UpdateMassStats")]
    internal static class MassPropertiesPatch
    {
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(FlightIntegrator __instance)
        {
            if (__instance != null && __instance.Vessel != null)
            {
                WeldRegistry.UpdateMassProperties(__instance.Vessel);
            }
        }
    }
}
