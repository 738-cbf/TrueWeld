using HarmonyLib;

namespace RuntimeWeldPrototype
{
    /// <summary>
    /// Stock KSP deliberately resets each physical part's Rigidbody mass and
    /// center of mass in FlightIntegrator.UpdateMassStats.  A welded vessel has
    /// only its root Rigidbody, so correct our aggregate properties immediately
    /// after the stock update and before the rest of the physics integration.
    /// </summary>
    [HarmonyPatch(typeof(FlightIntegrator), "UpdateMassStats")]
    internal static class MassPropertiesPatch
    {
        private static void Postfix(FlightIntegrator __instance)
        {
            if (__instance != null && __instance.Vessel != null)
            {
                WeldRegistry.UpdateMassProperties(__instance.Vessel);
            }
        }
    }
}
