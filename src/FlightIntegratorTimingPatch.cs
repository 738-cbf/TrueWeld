using System.Diagnostics;
using HarmonyLib;

namespace RuntimeWeldPrototype
{
    /// <summary>
    /// Measures KSP's managed per-vessel FlightIntegrator work. This does not
    /// include the native PhysX solver, so it is reported separately from the
    /// whole-frame and fixed-step throughput metrics.
    /// </summary>
    [HarmonyPatch(typeof(FlightIntegrator), "FixedUpdate")]
    internal static class FlightIntegratorTimingPatch
    {
        private static void Prefix(FlightIntegrator __instance, out long __state)
        {
            __state = 0L;
            if (__instance != null && TelemetryRecorder.ShouldTimeFlightIntegrator(__instance.Vessel))
            {
                __state = Stopwatch.GetTimestamp();
            }
        }

        private static void Postfix(FlightIntegrator __instance, long __state)
        {
            if (__state != 0L && __instance != null)
            {
                TelemetryRecorder.RecordFlightIntegratorTicks(
                    __instance.Vessel,
                    Stopwatch.GetTimestamp() - __state);
            }
        }
    }
}
