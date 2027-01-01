using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

// Local opt-in mod compatibility verification suite for TrueWeld.
// Activated only by command-line flag "-trueweld-compat-lab".
// Uses pure reflection (zero hard third-party DLL references).
// Never include in distribution builds.
[KSPAddon(KSPAddon.Startup.MainMenu, true)]
public class ModCompatLab : MonoBehaviour
{
    private const string SaveFolderName = "TrueWeldCompatLab";
    private static readonly WaitForFixedUpdate Step = new WaitForFixedUpdate();

    private int failures;
    private int checksRun;
    private int skippedMods;
    private bool inTestPhase;
    private bool running;
    private readonly List<string> logErrors = new List<string>();
    private readonly List<string> fallbackWarnings = new List<string>();
    private uint nextFlightId = 100000;

    private static Assembly ModAssembly
    {
        get { return typeof(RuntimeWeldPrototype.RuntimeWeldController).Assembly; }
    }

    private static void Log(string message)
    {
        Debug.Log("[ModCompatLab] " + message);
    }

    private void Check(bool condition, string message)
    {
        checksRun++;
        if (condition)
        {
            return;
        }

        failures++;
        Log("FAIL " + message);
    }

    private void Start()
    {
        string[] args = Environment.GetCommandLineArgs();
        if (!args.Contains("-trueweld-compat-lab"))
        {
            Destroy(gameObject);
            return;
        }

        DontDestroyOnLoad(gameObject);
        running = true;
        Application.logMessageReceived += OnLogMessage;
        StartCoroutine(RunSuite());
    }

    private void OnDestroy()
    {
        Application.logMessageReceived -= OnLogMessage;
    }

    private void Update()
    {
        if (running && HighLogic.SaveFolder == SaveFolderName &&
            File.Exists(Path.Combine(KSPUtil.ApplicationRootPath, "saves", SaveFolderName, "stop.lab")))
        {
            Log("Stop sentinel detected; exiting.");
            Application.Quit();
        }
    }

    private void OnLogMessage(string condition, string stackTrace, LogType type)
    {
        if (!inTestPhase)
        {
            return;
        }

        string text = condition ?? String.Empty;
        if (text.IndexOf("Missing stock inertia", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            fallbackWarnings.Add(text);
        }

        if (text.IndexOf("Cannot create a PartJoint", StringComparison.OrdinalIgnoreCase) >= 0 ||
            text.IndexOf("Harmony", StringComparison.OrdinalIgnoreCase) >= 0 && type == LogType.Error ||
            (text.IndexOf("[RuntimeWeld]", StringComparison.OrdinalIgnoreCase) >= 0 &&
             (type == LogType.Error || type == LogType.Exception)))
        {
            logErrors.Add(type + ": " + text);
        }
        else if (type == LogType.Exception)
        {
            if (stackTrace != null &&
                (stackTrace.IndexOf("CrewHatchController", StringComparison.Ordinal) >= 0 ||
                 stackTrace.IndexOf("AudioMultiPooledFX", StringComparison.Ordinal) >= 0))
            {
                return;
            }

            logErrors.Add("Exception: " + text + " | " + (stackTrace ?? String.Empty).Split('\n')[0]);
        }
    }

    // --- Reflection helpers into TrueWeld ---

    private static Type GetModType(string fullName)
    {
        return ModAssembly.GetType(fullName);
    }

    private static void SetEnabledSetting(bool enabled)
    {
        Type t = GetModType("RuntimeWeldPrototype.RuntimeWeldSettings");
        if (t == null) return;
        PropertyInfo prop = t.GetProperty("Enabled", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (prop != null) prop.SetValue(null, enabled, null);
        MethodInfo save = t.GetMethod("Save", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (save != null) save.Invoke(null, null);
    }

    private static bool IsWelded(Vessel v)
    {
        Type t = GetModType("RuntimeWeldPrototype.WeldRegistry");
        if (t == null || v == null) return false;
        MethodInfo m = t.GetMethod("IsWelded", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return m != null && (bool)m.Invoke(null, new object[] { v });
    }

    private static bool ModCompatFlag(string propertyName)
    {
        Type t = GetModType("RuntimeWeldPrototype.ModCompat");
        if (t == null) return false;
        PropertyInfo prop = t.GetProperty(propertyName, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return prop != null && (bool)prop.GetValue(null, null);
    }

    private static string ModCompatSummary()
    {
        Type t = GetModType("RuntimeWeldPrototype.ModCompat");
        if (t == null) return "ModCompat type unavailable";
        MethodInfo init = t.GetMethod("Initialize", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (init != null) init.Invoke(null, null);
        MethodInfo summary = t.GetMethod("GetActiveSummary", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return summary != null ? (string)summary.Invoke(null, null) : "summary unavailable";
    }

    private static bool ModCompatHasDynamicModule(Part part)
    {
        Type t = GetModType("RuntimeWeldPrototype.ModCompat");
        if (t == null || part == null) return false;
        MethodInfo m = t.GetMethod("HasDynamicMassOrCoMModule", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return m != null && (bool)m.Invoke(null, new object[] { part });
    }

    private static bool ModCompatRequiresIslandBoundary(PartModule module)
    {
        Type t = GetModType("RuntimeWeldPrototype.ModCompat");
        if (t == null || module == null) return false;
        MethodInfo m = t.GetMethod("RequiresIslandBoundary", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return m != null && (bool)m.Invoke(null, new object[] { module });
    }

    private static bool ModCompatCheckDynamicMutation(Vessel v, out bool inertiaStale, out string detail)
    {
        inertiaStale = false;
        detail = null;
        Type t = GetModType("RuntimeWeldPrototype.ModCompat");
        if (t == null || v == null) return false;
        MethodInfo m = t.GetMethod("CheckDynamicMutation", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (m == null) return false;
        object[] args = new object[] { v, false, null };
        bool result = (bool)m.Invoke(null, args);
        inertiaStale = (bool)args[1];
        detail = args[2] as string;
        return result;
    }

    // --- Physics invariant helpers ---

    private static int CountBodies(Vessel v)
    {
        return v.parts.Sum(p => p.GetComponents<Rigidbody>().Length);
    }

    private static int CountUncachedBodies(Vessel v)
    {
        return v.parts.Count(p => p.GetComponent<Rigidbody>() != p.rb);
    }

    private static int CountUnityJoints(Vessel v)
    {
        HashSet<int> ids = new HashSet<int>();
        for (int i = 0; i < v.parts.Count; i++)
        {
            Joint[] joints = v.parts[i].GetComponentsInChildren<Joint>(true);
            for (int j = 0; j < joints.Length; j++)
            {
                if (joints[j] != null) ids.Add(joints[j].GetInstanceID());
            }
        }
        return ids.Count;
    }

    private static int CountWorldAnchoredJoints(Vessel v)
    {
        HashSet<int> ids = new HashSet<int>();
        int worldAnchored = 0;
        for (int i = 0; i < v.parts.Count; i++)
        {
            Joint[] joints = v.parts[i].GetComponentsInChildren<Joint>(true);
            for (int j = 0; j < joints.Length; j++)
            {
                Joint jt = joints[j];
                if (jt != null && ids.Add(jt.GetInstanceID()) && jt.connectedBody == null)
                {
                    worldAnchored++;
                }
            }
        }
        return worldAnchored;
    }

    private static int CountTransformMismatches(Vessel v)
    {
        return v.parts.Count(p => p != v.rootPart && (p.parent == null || p.partTransform.parent != p.parent.partTransform));
    }

    private static int CountColliderMismatches(Vessel v)
    {
        if (v.rootPart == null || v.rootPart.rb == null) return -1;
        Rigidbody root = v.rootPart.rb;
        HashSet<int> seen = new HashSet<int>();
        int bad = 0;
        for (int i = 0; i < v.parts.Count; i++)
        {
            Collider[] cols = v.parts[i].GetPartColliders();
            for (int j = 0; j < cols.Length; j++)
            {
                Collider c = cols[j];
                if (c != null && c.enabled && c.gameObject.activeInHierarchy &&
                    seen.Add(c.GetInstanceID()) && c.attachedRigidbody != root)
                {
                    bad++;
                }
            }
        }
        return bad;
    }

    private static double LogicalMass(Vessel v)
    {
        return v.parts.Sum(p => (double)(p.mass + p.resourceMass));
    }

    private static Vector3 WeightedLocalCoM(Vessel v)
    {
        Transform rt = v.rootPart.partTransform;
        double m = 0, x = 0, y = 0, z = 0;
        for (int i = 0; i < v.parts.Count; i++)
        {
            Part p = v.parts[i];
            double pm = Math.Max(p.mass + p.resourceMass, 0.0001);
            Vector3 lc = rt.InverseTransformPoint(p.partTransform.TransformPoint(p.CoMOffset));
            m += pm;
            x += lc.x * pm;
            y += lc.y * pm;
            z += lc.z * pm;
        }
        return m > 0 ? new Vector3((float)(x / m), (float)(y / m), (float)(z / m)) : Vector3.zero;
    }

    private static bool IsFiniteVector(Vector3 v)
    {
        return !float.IsNaN(v.x) && !float.IsNaN(v.y) && !float.IsNaN(v.z) &&
               !float.IsInfinity(v.x) && !float.IsInfinity(v.y) && !float.IsInfinity(v.z);
    }

    private bool AssertWeldedInvariant(Vessel v, string label)
    {
        if (v == null || v.rootPart == null || v.rootPart.rb == null)
        {
            Check(false, label + " vessel or rootPart.rb is null");
            return false;
        }

        int bodies = CountBodies(v);
        int uncached = CountUncachedBodies(v);
        int attachJ = v.parts.Count(p => p.attachJoint != null);
        int unityJ = CountUnityJoints(v);
        int worldJ = CountWorldAnchoredJoints(v);
        int tfBad = CountTransformMismatches(v);
        int colBad = CountColliderMismatches(v);
        double logMass = LogicalMass(v);
        double rbMass = v.rootPart.rb.mass;
        double massTol = Math.Max(0.002, 0.002 * logMass);
        bool massOk = Math.Abs(rbMass - logMass) <= massTol;
        float comErr = Vector3.Distance(v.rootPart.rb.centerOfMass, WeightedLocalCoM(v));
        bool comOk = comErr <= 0.01f;
        bool moiOk = IsFiniteVector(v.MOI) && v.MOI.x > 0f && v.MOI.y > 0f && v.MOI.z > 0f;
        bool welded = IsWelded(v);

        bool ok = welded && bodies == 1 && uncached == 0 && attachJ == 0 && unityJ == 0 &&
                  worldJ == 0 && tfBad == 0 && colBad == 0 && massOk && comOk && moiOk;

        Log("INVARIANT " + label +
            " ok=" + ok +
            " parts=" + v.parts.Count +
            " bodies=" + bodies +
            " uncached=" + uncached +
            " attachJ=" + attachJ +
            " unityJ=" + unityJ +
            " worldJ=" + worldJ +
            " tfBad=" + tfBad +
            " colBad=" + colBad +
            " mass=" + rbMass.ToString("F4", CultureInfo.InvariantCulture) + "/" + logMass.ToString("F4", CultureInfo.InvariantCulture) +
            " comErr=" + comErr.ToString("F5", CultureInfo.InvariantCulture) +
            " moi=" + v.MOI.ToString("F3") +
            " welded=" + welded);

        Check(ok, label + " invariant failed");
        return ok;
    }

    // --- Main suite coroutine ---

    private IEnumerator RunSuite()
    {
        try
        {
            IEnumerator inner = RunSuiteBody();
            while (true)
            {
                bool hasNext;
                object current = null;
                try
                {
                    hasNext = inner.MoveNext();
                    if (hasNext)
                    {
                        current = inner.Current;
                    }
                }
                catch (Exception ex)
                {
                    Check(false, "Unhandled exception in ModCompatLab: " + ex);
                    break;
                }

                if (!hasNext)
                {
                    break;
                }

                yield return current;
            }
        }
        finally
        {
            if (running)
            {
                FinishAndQuit();
            }
        }
    }

    private IEnumerator RunSuiteBody()
    {
        yield return new WaitForSecondsRealtime(2f);
        Log("Starting TrueWeld ModCompatLab...");

        string saveDir = Path.Combine(KSPUtil.ApplicationRootPath, "saves", SaveFolderName);
        if (!Directory.Exists(saveDir))
        {
            Directory.CreateDirectory(saveDir);
        }
        Directory.CreateDirectory(Path.Combine(saveDir, "Ships", "VAB"));
        Directory.CreateDirectory(Path.Combine(saveDir, "Ships", "SPH"));

        // Create a fresh sandbox game in high Kerbin orbit.
        Game game = new Game();
        game.Title = SaveFolderName;
        game.Mode = Game.Modes.SANDBOX;
        game.Parameters = GameParameters.GetDefaultParameters(Game.Modes.SANDBOX, GameParameters.Preset.Normal);
        game.Parameters.Flight.CanAutoSave = false;
        game.Parameters.Flight.CanQuickSave = false;
        game.flightState = new FlightState();
        game.startScene = GameScenes.FLIGHT;

        HighLogic.SaveFolder = SaveFolderName;
        HighLogic.CurrentGame = game;
        SetEnabledSetting(true);

        // Seed one initial baseline vessel so Flight scene loads cleanly into orbit.
        List<string> baseParts = BuildBaselinePartNames();
        ProtoVessel seed = CreateOrbitalProtoVessel("CompatBase", baseParts, 250000.0, 0.0, true, addToFlightState: false);
        if (seed == null)
        {
            Check(false, "Failed to create baseline ProtoVessel");
            FinishAndQuit();
            yield break;
        }

        game.flightState.protoVessels.Add(seed);
        game.flightState.activeVesselIdx = 0;

        GamePersistence.SaveGame(game, "persistent", SaveFolderName, SaveMode.OVERWRITE);
        game.Start();

        float deadline = Time.realtimeSinceStartup + 45f;
        while ((!FlightGlobals.ready || FlightGlobals.ActiveVessel == null || FlightGlobals.ActiveVessel.packed) &&
               Time.realtimeSinceStartup < deadline)
        {
            yield return null;
        }

        Check(FlightGlobals.ready && FlightGlobals.ActiveVessel != null, "Flight scene failed to become ready");
        if (!FlightGlobals.ready || FlightGlobals.ActiveVessel == null)
        {
            FinishAndQuit();
            yield break;
        }

        for (int i = 0; i < 20; i++) yield return Step;

        inTestPhase = true;
        Log("Detected mods via ModCompat: " + ModCompatSummary());

        // 1. Harmony co-resident audit
        RunHarmonyAudit();

        // 2. Baseline welded craft + warp + staging
        Vessel baseVessel = FlightGlobals.ActiveVessel;
        yield return WaitForAutoWeld(baseVessel, 200, "Baseline");
        AssertWeldedInvariant(baseVessel, "Baseline-Initial");

        // Ensure nested test coroutines cannot abort RunSuite without calling FinishAndQuit().
        yield return RunSafe(RunWarpCycle(baseVessel, "Baseline-Warp"), "Baseline-Warp");

        // 3. ModularFlightIntegrator check
        if (ModCompatFlag("HasModularFlightIntegrator"))
        {
            yield return RunSafe(RunMfiCheck(baseVessel), "ModularFlightIntegrator");
        }
        else
        {
            SkipMod("ModularFlightIntegrator");
        }

        // 4. KSPCommunityFixes check
        if (ModCompatFlag("HasKspCommunityFixes"))
        {
            yield return RunSafe(RunKspcfCheck(baseVessel), "KSPCommunityFixes");
        }
        else
        {
            SkipMod("KSPCommunityFixes");
        }

        // 5. FullAutoStrut check
        if (ModCompatFlag("HasFullAutoStrut"))
        {
            RunFullAutoStrutCheck(baseVessel);
        }
        else
        {
            SkipMod("FullAutoStrut");
        }

        // 6. ReStock check
        if (ModCompatFlag("HasReStock"))
        {
            yield return RunSafe(RunReStockCheck(baseVessel), "ReStock");
        }
        else
        {
            SkipMod("ReStock");
        }

        // 7. MechJeb2 Smart A.S.S. attitude hold check
        if (ModCompatFlag("HasMechJeb2"))
        {
            yield return RunSafe(RunMechJebCheck(baseVessel), "MechJeb2");
        }
        else
        {
            SkipMod("MechJeb2");
        }

        // 8. Staging check on baseline vessel
        yield return RunSafe(RunStagingCheck(baseVessel, "Baseline-Stage"), "Baseline-Stage");

        // 9. Making History EnginePlate2 + autostruts check
        if (ModCompatFlag("HasMakingHistory"))
        {
            yield return RunSafe(RunMakingHistoryCheck(), "MakingHistory");
        }
        else
        {
            SkipMod("MakingHistory");
        }

        // 10. B9PartSwitch check
        if (ModCompatFlag("HasB9PartSwitch"))
        {
            yield return RunSafe(RunB9PartSwitchCheck(), "B9PartSwitch");
        }
        else
        {
            SkipMod("B9PartSwitch");
        }

        // 11. TweakScale / SAF / SSPX checks
        RunOptionalDynamicModChecks();

        FinishAndQuit();
    }

    private IEnumerator RunSafe(IEnumerator routine, string label)
    {
        if (routine == null) yield break;
        Stack<IEnumerator> stack = new Stack<IEnumerator>();
        stack.Push(routine);

        while (stack.Count > 0)
        {
            IEnumerator top = stack.Peek();
            bool hasNext;
            object current = null;
            try
            {
                hasNext = top.MoveNext();
                if (hasNext)
                {
                    current = top.Current;
                }
            }
            catch (Exception ex)
            {
                Check(false, label + " threw: " + ex.GetType().Name + ": " + ex.Message);
                yield break;
            }

            if (!hasNext)
            {
                stack.Pop();
                continue;
            }

            IEnumerator nested = current as IEnumerator;
            if (nested != null)
            {
                stack.Push(nested);
                continue;
            }

            yield return current;
        }
    }

    private void SkipMod(string name)
    {
        skippedMods++;
        Log("SKIP " + name + " (not installed)");
    }

    private void FinishAndQuit()
    {
        inTestPhase = false;
        if (logErrors.Count > 0)
        {
            failures += logErrors.Count;
            for (int i = 0; i < logErrors.Count; i++)
            {
                Log("LOG_ERROR " + logErrors[i]);
            }
        }

        Log("LOG_ERRORS=" + logErrors.Count + " FALLBACK_WARNINGS=" + fallbackWarnings.Count);
        Log("DONE failures=" + failures + " checks=" + checksRun + " skipped=" + skippedMods);
        running = false;
        Application.Quit();
    }

    // --- Individual test modules ---

    private void RunHarmonyAudit()
    {
        Log("CASE HarmonyAudit");
        MethodBase[] targets = new MethodBase[]
        {
            AccessTools.Method(typeof(FlightIntegrator), "UpdateMassStats"),
            AccessTools.Method(typeof(Part), "ValidateInertiaTensor"),
            AccessTools.Method(typeof(VesselPrecalculate), "CalculatePhysicsStats"),
            AccessTools.Method(typeof(Part), "CycleAutoStrut"),
            AccessTools.Method(typeof(Part), "SecureAutoStruts"),
            AccessTools.Method(typeof(ModuleDockingNode), "UpdateAlignmentRotation"),
            AccessTools.Method(typeof(ModuleDockingNode), "DockToSameVessel", new Type[] { typeof(ModuleDockingNode) }),
            AccessTools.Method(typeof(ModuleGrappleNode), "updateGrappleTransform"),
            AccessTools.Method(typeof(ModuleGrappleNode), "Grapple", new Type[] { typeof(Part), typeof(Part) }),
            AccessTools.Method(typeof(ModuleGrappleNode), "GrappleSameVessel", new Type[] { typeof(Part) }),
            AccessTools.Method(typeof(ModuleProceduralFairing), "JettisonPanels")
        };

        int trueWeldPatched = 0;
        for (int i = 0; i < targets.Length; i++)
        {
            MethodBase target = targets[i];
            if (target == null) continue;
            Patches info = Harmony.GetPatchInfo(target);
            if (info == null) continue;

            if (info.Owners.Any(o => o.IndexOf("runtimeweld", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                trueWeldPatched++;
            }

            string label = target.DeclaringType.Name + "." + target.Name;
            foreach (Patch p in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers))
            {
                if (p.owner.IndexOf("runtimeweld", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    Log("HARMONY_CO_RESIDENT " + label + " owner=" + p.owner + " prio=" + p.priority + " method=" + p.PatchMethod.Name);
                }
            }
        }

        Check(trueWeldPatched >= 5, "Expected at least 5 core Harmony patches applied by TrueWeld, found " + trueWeldPatched);
    }

    private IEnumerator WaitForAutoWeld(Vessel v, int maxSteps, string label)
    {
        int steps = 0;
        while (steps < maxSteps)
        {
            if (v != null && IsWelded(v) && CountBodies(v) == 1 && CountUnityJoints(v) == 0)
            {
                break;
            }
            yield return Step;
            steps++;
        }
        Log("WAIT_WELD " + label + " steps=" + steps + " welded=" + (v != null && IsWelded(v)) +
            " bodies=" + (v != null ? CountBodies(v) : -1));
        Check(steps < maxSteps, label + " auto-weld timed out after " + maxSteps + " steps");
    }

    private IEnumerator RunWarpCycle(Vessel v, string label)
    {
        Log("CASE " + label);
        if (v == null || v.rootPart == null || v.state == Vessel.State.DEAD)
        {
            v = FlightGlobals.ActiveVessel;
        }
        if (v == null || v.rootPart == null || v.state == Vessel.State.DEAD)
        {
            Check(false, label + " vessel unavailable for warp cycle");
            yield break;
        }

        v.GoOnRails();
        for (int i = 0; i < 10; i++) yield return Step;
        if (v == null || v.rootPart == null || v.state == Vessel.State.DEAD)
        {
            v = FlightGlobals.ActiveVessel;
        }
        if (v == null || v.rootPart == null || v.state == Vessel.State.DEAD)
        {
            Check(false, label + " vessel became unavailable during warp");
            yield break;
        }
        v.GoOffRails();
        for (int i = 0; i < 20; i++) yield return Step;
        AssertWeldedInvariant(v, label);
    }

    private IEnumerator RunMfiCheck(Vessel v)
    {
        Log("CASE ModularFlightIntegrator");
        FlightIntegrator fi = v.GetComponent<FlightIntegrator>();
        string fiTypeName = fi != null ? fi.GetType().FullName : "null";
        Log("MFI vessel FlightIntegrator component: " + fiTypeName);
        Check(fi != null, "FlightIntegrator component missing on active vessel");

        double massBefore = v.rootPart.rb.mass;
        double drainTotal = 0.0;
        for (int i = 0; i < v.parts.Count; i++)
        {
            Part p = v.parts[i];
            PartResource lf = p.Resources.Get("LiquidFuel");
            if (lf != null && lf.amount > 10.0)
            {
                double drained = p.RequestResource("LiquidFuel", 10.0, ResourceFlowMode.NO_FLOW);
                drainTotal += drained;
            }
        }

        for (int i = 0; i < 30; i++) yield return Step;

        double massAfter = v.rootPart.rb.mass;
        Log("MFI massBefore=" + massBefore.ToString("F4", CultureInfo.InvariantCulture) +
            " massAfter=" + massAfter.ToString("F4", CultureInfo.InvariantCulture) +
            " drainedLF=" + drainTotal.ToString("F2", CultureInfo.InvariantCulture));
        if (drainTotal > 0.1)
        {
            Check(massAfter < massBefore - 0.01, "MFI mass did not decrease after fuel drain");
        }
        AssertWeldedInvariant(v, "MFI-PostDrain");
    }

    private IEnumerator RunKspcfCheck(Vessel v)
    {
        Log("CASE KSPCommunityFixes");
        for (int i = 0; i < 20; i++) yield return Step;

        double logMass = LogicalMass(v);
        double totalMassErr = Math.Abs(v.totalMass - logMass);
        Vector3 rbVesselCoM = v.vesselTransform.InverseTransformPoint(v.rootPart.rb.worldCenterOfMass);
        float comErr = Vector3.Distance(rbVesselCoM, v.localCoM);
        Log("KSPCF totalMass=" + v.totalMass.ToString("F4", CultureInfo.InvariantCulture) +
            " logMass=" + logMass.ToString("F4", CultureInfo.InvariantCulture) +
            " vesselComErr=" + comErr.ToString("F5", CultureInfo.InvariantCulture) +
            " moi=" + v.MOI.ToString("F3"));

        Check(totalMassErr <= Math.Max(0.002, 0.002 * logMass), "KSPCF vessel.totalMass mismatch");
        Check(comErr <= 0.01f, "KSPCF vessel.localCoM diverged from root rb worldCenterOfMass");
        AssertWeldedInvariant(v, "KSPCF-Steady");
    }

    private void RunFullAutoStrutCheck(Vessel v)
    {
        Log("CASE FullAutoStrut");
        int worldJ = CountWorldAnchoredJoints(v);
        int unityJ = CountUnityJoints(v);
        Check(worldJ == 0 && unityJ == 0, "FullAutoStrut leaked joints on welded vessel: unity=" + unityJ + " world=" + worldJ);
    }

    private IEnumerator RunReStockCheck(Vessel v)
    {
        Log("CASE ReStock");
        int colBad = CountColliderMismatches(v);
        Check(colBad == 0, "ReStock collider ownership mismatch: " + colBad);
        Check(fallbackWarnings.Count == 0, "ReStock triggered inertia fallback warning(s): " + fallbackWarnings.Count);

        // If a procedural fairing exists on the vessel, test jettison on welded body.
        ModuleProceduralFairing fairing = v.FindPartModuleImplementing<ModuleProceduralFairing>();
        if (fairing != null)
        {
            MethodInfo jettison = typeof(ModuleProceduralFairing).GetMethod("JettisonPanels", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (jettison != null)
            {
                try
                {
                    fairing.DeployFairing();
                }
                catch (Exception ex)
                {
                    Check(false, "ReStock fairing deploy threw: " + ex.Message);
                }
                for (int i = 0; i < 20; i++) yield return Step;
                AssertWeldedInvariant(v, "ReStock-PostFairing");
            }
        }
        else
        {
            yield return null;
        }
    }

    private IEnumerator RunMechJebCheck(Vessel v)
    {
        Log("CASE MechJeb2 SmartASS");
        PartModule mjCore = null;
        for (int i = 0; i < v.parts.Count; i++)
        {
            for (int j = 0; j < v.parts[i].Modules.Count; j++)
            {
                PartModule pm = v.parts[i].Modules[j];
                if (pm != null && pm.GetType().FullName == "MuMech.MechJebCore")
                {
                    mjCore = pm;
                    break;
                }
            }
            if (mjCore != null) break;
        }

        if (mjCore == null)
        {
            string mjPart = FindPartWithModule("MechJebCore");
            if (mjPart == null)
            {
                Log("SKIP MechJeb2 SmartASS (no part with MechJebCore found)");
                skippedMods++;
                yield break;
            }

            List<string> mjParts = new List<string>();
            mjParts.Add(FirstExistingPart(new string[] { "probeCoreOcto2.v2", "probeCoreOcto.v2", "probeCoreSphere.v2", "mk1pod.v2" }));
            mjParts.Add(FirstExistingPart(new string[] { "sasModule", "advSasModule" }));
            mjParts.Add(mjPart);
            ProtoVessel mjPv = CreateOrbitalProtoVessel("CompatMJ", mjParts.Where(p => p != null).ToList(), 255000.0, 1.0, false, addToFlightState: true);
            if (mjPv == null)
            {
                Check(false, "Failed to build MechJeb2 test ProtoVessel");
                yield break;
            }

            Vessel mjVessel = SpawnVessel(mjPv);
            yield return SwitchAndSettle(mjVessel, "MechJeb2");
            mjVessel = FlightGlobals.ActiveVessel;
            yield return WaitForAutoWeld(mjVessel, 200, "MechJeb2");
            AssertWeldedInvariant(mjVessel, "MechJeb2-Initial");
            v = mjVessel;

            for (int i = 0; i < v.parts.Count; i++)
            {
                for (int j = 0; j < v.parts[i].Modules.Count; j++)
                {
                    PartModule pm = v.parts[i].Modules[j];
                    if (pm != null && pm.GetType().FullName == "MuMech.MechJebCore")
                    {
                        mjCore = pm;
                        break;
                    }
                }
                if (mjCore != null) break;
            }

            if (mjCore == null)
            {
                Check(false, "Spawned MechJeb2 craft still lacked MechJebCore module");
                yield break;
            }
        }

        // Locate MechJebModuleSmartASS via MechJebCore.GetComputerModule(string).
        Type smartAssType = AccessTools.TypeByName("MuMech.MechJebModuleSmartASS");
        MethodInfo getCompByName = mjCore.GetType().GetMethod("GetComputerModule", new Type[] { typeof(string) });
        if (smartAssType == null || getCompByName == null)
        {
            Check(false, "Could not resolve MechJeb2 SmartASS reflection API");
            yield break;
        }

        object smartAss = getCompByName.Invoke(mjCore, new object[] { "MechJebModuleSmartASS" });
        if (smartAss == null)
        {
            smartAss = getCompByName.Invoke(mjCore, new object[] { "MuMech.MechJebModuleSmartASS" });
        }
        if (smartAss == null)
        {
            Check(false, "MechJebModuleSmartASS instance was null on MechJebCore");
            yield break;
        }

        // Enable ORBITAL / KILLROT mode and engage.
        FieldInfo modeField = smartAssType.GetField("mode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (modeField != null)
        {
            object orbitalMode = Enum.Parse(modeField.FieldType, "ORBITAL");
            modeField.SetValue(smartAss, orbitalMode);
        }
        FieldInfo targetField = smartAssType.GetField("target", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo engage = smartAssType.GetMethod("Engage", new Type[] { typeof(bool) });
        if (targetField != null)
        {
            object killRot = Enum.Parse(targetField.FieldType, "KILLROT");
            targetField.SetValue(smartAss, killRot);
        }
        if (engage != null)
        {
            engage.Invoke(smartAss, new object[] { false });
        }

        // Kick the vessel and let Smart A.S.S. damp rotation.
        v.rootPart.rb.angularVelocity = new Vector3(0.25f, -0.20f, 0.10f);
        float peakRate = v.rootPart.rb.angularVelocity.magnitude;
        for (int i = 0; i < 180; i++)
        {
            yield return Step;
            float rate = v.rootPart.rb.angularVelocity.magnitude;
            if (rate > peakRate) peakRate = rate;
        }

        float finalRate = v.rootPart.rb.angularVelocity.magnitude;
        Log("MECHJEB SmartASS peakRate=" + peakRate.ToString("F4", CultureInfo.InvariantCulture) +
            " finalRate=" + finalRate.ToString("F4", CultureInfo.InvariantCulture));
        Check(!float.IsNaN(finalRate) && peakRate < 1.0f, "MechJeb2 SmartASS rate unstable: peak=" + peakRate);
        Check(finalRate < 0.15f, "MechJeb2 SmartASS failed to damp angular rate: final=" + finalRate);
    }

    private IEnumerator RunStagingCheck(Vessel v, string label)
    {
        Log("CASE " + label);
        ModuleDecouple decoupler = v.FindPartModuleImplementing<ModuleDecouple>();
        if (decoupler == null)
        {
            Log("SKIP " + label + " (no decoupler on craft)");
            yield break;
        }

        int partsBefore = v.parts.Count;
        decoupler.Decouple();
        for (int i = 0; i < 45; i++) yield return Step;

        Vessel active = FlightGlobals.ActiveVessel;
        Check(active != null && active.parts.Count < partsBefore, label + " decouple did not reduce part count");
        if (active != null && active.parts.Count >= 2)
        {
            yield return WaitForAutoWeld(active, 150, label);
            AssertWeldedInvariant(active, label);
        }
    }

    private IEnumerator RunMakingHistoryCheck()
    {
        Log("CASE MakingHistory EnginePlate2");
        string plateName = FindPartName(new string[] { "EnginePlate2", "EnginePlate1p5", "EnginePlate3", "EnginePlate1" });
        if (plateName == null)
        {
            Check(false, "MakingHistory installed but no EnginePlate part found in PartLoader");
            yield break;
        }

        List<string> parts = new List<string>();
        parts.Add(FirstExistingPart(new string[] { "probeCoreOcto2.v2", "probeCoreOcto.v2", "probeCoreSphere.v2", "mk1pod.v2" }));
        parts.Add(FirstExistingPart(new string[] { "fuelTankSmall", "fuelTank", "tankSmall" }));
        parts.Add(plateName);
        parts.Add(FirstExistingPart(new string[] { "liquidEngine3.v2", "liquidEngine3", "liquidEngine2" }));
        if (parts.Any(p => p == null))
        {
            Check(false, "Missing stock parts required for MakingHistory test craft");
            yield break;
        }

        ProtoVessel pv = CreateOrbitalProtoVessel("CompatMH", parts, 260000.0, 2.0, true, addToFlightState: true);
        if (pv == null)
        {
            Check(false, "Failed to build MakingHistory ProtoVessel");
            yield break;
        }

        Vessel mhVessel = SpawnVessel(pv);
        yield return SwitchAndSettle(mhVessel, "MakingHistory");
        mhVessel = FlightGlobals.ActiveVessel;
        Check(mhVessel != null && mhVessel.parts.Count == parts.Count,
            "MakingHistory part count mismatch after spawn: got=" + (mhVessel != null ? mhVessel.parts.Count : -1) + " expected=" + parts.Count);
        yield return WaitForAutoWeld(mhVessel, 200, "MakingHistory");
        AssertWeldedInvariant(mhVessel, "MakingHistory-Initial");
        yield return RunWarpCycle(mhVessel, "MakingHistory-Warp");
        mhVessel = FlightGlobals.ActiveVessel;
        yield return RunStagingCheck(mhVessel, "MakingHistory-Stage");
    }

    private IEnumerator RunB9PartSwitchCheck()
    {
        Log("CASE B9PartSwitch");
        string b9PartName = FindPartWithModule("ModuleB9PartSwitch");
        if (b9PartName == null)
        {
            Log("SKIP B9PartSwitch runtime spawn (no loaded part contains ModuleB9PartSwitch)");
            skippedMods++;
            yield break;
        }

        List<string> parts = new List<string>();
        parts.Add(FirstExistingPart(new string[] { "probeCoreOcto2.v2", "probeCoreOcto.v2", "probeCoreSphere.v2", "mk1pod.v2" }));
        parts.Add(b9PartName);
        ProtoVessel pv = CreateOrbitalProtoVessel("CompatB9", parts, 270000.0, 4.0, false, addToFlightState: true);
        if (pv == null)
        {
            Check(false, "Failed to create B9PartSwitch ProtoVessel");
            yield break;
        }

        Vessel v = SpawnVessel(pv);
        yield return SwitchAndSettle(v, "B9PartSwitch");
        v = FlightGlobals.ActiveVessel;
        Check(v != null && v.parts.Count == parts.Count,
            "B9PartSwitch part count mismatch after spawn: got=" + (v != null ? v.parts.Count : -1) + " expected=" + parts.Count);
        yield return WaitForAutoWeld(v, 200, "B9PartSwitch");
        AssertWeldedInvariant(v, "B9PartSwitch-Initial");

        Part b9Part = v.parts.FirstOrDefault(p => p.Modules.Cast<PartModule>().Any(m => m != null && m.moduleName == "ModuleB9PartSwitch"));
        Check(b9Part != null && ModCompatHasDynamicModule(b9Part), "ModCompat.HasDynamicMassOrCoMModule failed to recognize ModuleB9PartSwitch");

        // Snapshot mutation baseline and attempt a subtype switch via reflection.
        bool stale;
        string detail;
        ModCompatCheckDynamicMutation(v, out stale, out detail);
        bool switched = TrySwitchB9Subtype(b9Part);
        if (switched)
        {
            for (int i = 0; i < 15; i++) yield return Step;
            bool mutatedAfter = ModCompatCheckDynamicMutation(v, out stale, out detail);
            Log("B9PartSwitch switched=true mutated=" + mutatedAfter + " stale=" + stale + " detail=" + (detail ?? "none"));
            AssertWeldedInvariant(v, "B9PartSwitch-PostSwitch");
        }
        else
        {
            Log("B9PartSwitch part=" + b9PartName + " dynamicRecognized=" + ModCompatHasDynamicModule(b9Part) + " (single subtype or switch skipped)");
        }
    }

    private static bool TrySwitchB9Subtype(Part part)
    {
        if (part == null) return false;
        PartModule b9 = part.Modules.Cast<PartModule>()
            .FirstOrDefault(m => m != null && m.moduleName == "ModuleB9PartSwitch");
        if (b9 == null) return false;

        try
        {
            Type t = b9.GetType();
            PropertyInfo subtypesProp = t.GetProperty("Subtypes", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            FieldInfo subtypesField = t.GetField("subtypes", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            System.Collections.IList subtypes = subtypesProp != null
                ? subtypesProp.GetValue(b9, null) as System.Collections.IList
                : (subtypesField != null ? subtypesField.GetValue(b9) as System.Collections.IList : null);
            if (subtypes == null || subtypes.Count < 2) return false;

            MethodInfo switchMethod = t.GetMethod("SwitchSubtype", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new Type[] { typeof(string) }, null);
            if (switchMethod == null) return false;

            PropertyInfo currentNameProp = t.GetProperty("CurrentSubtypeName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            string currentName = currentNameProp != null ? currentNameProp.GetValue(b9, null) as string : null;

            for (int i = 0; i < subtypes.Count; i++)
            {
                object st = subtypes[i];
                if (st == null) continue;
                FieldInfo nameField = st.GetType().GetField("name", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                PropertyInfo nameProp = st.GetType().GetProperty("Name", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                string candidate = nameField != null ? nameField.GetValue(st) as string : (nameProp != null ? nameProp.GetValue(st, null) as string : null);
                if (!String.IsNullOrEmpty(candidate) && candidate != currentName)
                {
                    switchMethod.Invoke(b9, new object[] { candidate });
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            Log("B9PartSwitch reflection switch warning: " + ex.Message);
        }

        return false;
    }

    private void RunOptionalDynamicModChecks()
    {
        string[] modChecks = new string[]
        {
            "HasTweakScale:TweakScale",
            "HasSimpleAdjustableFairings:ModuleSimpleAdjustableFairing",
            "HasStationPartsRedux:ModuleDeployableCentrifuge"
        };

        for (int i = 0; i < modChecks.Length; i++)
        {
            string[] pair = modChecks[i].Split(':');
            string flag = pair[0];
            string moduleName = pair[1];
            if (!ModCompatFlag(flag))
            {
                SkipMod(moduleName);
                continue;
            }

            string partName = FindPartWithModule(moduleName);
            Log("CASE " + moduleName + " (part=" + (partName ?? "none") + ")");
            if (partName == null)
            {
                continue;
            }

            AvailablePart ap = PartLoader.getPartInfoByName(partName);
            if (ap != null && ap.partPrefab != null)
            {
                bool recognized = ModCompatHasDynamicModule(ap.partPrefab);
                Check(recognized, "ModCompat failed to recognize " + moduleName + " on " + partName);

                if (moduleName == "ModuleDeployableCentrifuge")
                {
                    PartModule cent = ap.partPrefab.Modules.Cast<PartModule>()
                        .FirstOrDefault(m => m != null && m.moduleName == moduleName);
                    Check(cent != null && !ModCompatRequiresIslandBoundary(cent),
                        "SSPX ModuleDeployableCentrifuge should not require an island boundary");
                }
            }
        }
    }

    // --- Vessel construction helpers ---

    private List<string> BuildBaselinePartNames()
    {
        List<string> list = new List<string>();
        list.Add(FirstExistingPart(new string[] { "probeCoreOcto2.v2", "probeCoreOcto.v2", "probeCoreSphere.v2", "mk1pod.v2" }));
        list.Add(FirstExistingPart(new string[] { "sasModule", "advSasModule" }));
        list.Add(FirstExistingPart(new string[] { "fuelTankSmall", "fuelTank", "liquidFuelTank" }));
        list.Add(FirstExistingPart(new string[] { "fairingSize1", "Decoupler.1" }));
        list.Add(FirstExistingPart(new string[] { "Decoupler.1", "stackDecoupler" }));
        list.Add(FirstExistingPart(new string[] { "fuelTankSmall", "fuelTank" }));
        list.Add(FirstExistingPart(new string[] { "liquidEngine3.v2", "liquidEngine3", "liquidEngine2" }));
        return list.Where(p => p != null).ToList();
    }

    private static string FirstExistingPart(string[] candidates)
    {
        for (int i = 0; i < candidates.Length; i++)
        {
            if (PartLoader.getPartInfoByName(candidates[i]) != null)
            {
                return candidates[i];
            }
        }
        return null;
    }

    private static string FindPartName(string[] candidates)
    {
        return FirstExistingPart(candidates);
    }

    private static string FindPartWithModule(string moduleName)
    {
        if (PartLoader.LoadedPartsList == null) return null;
        for (int i = 0; i < PartLoader.LoadedPartsList.Count; i++)
        {
            AvailablePart ap = PartLoader.LoadedPartsList[i];
            if (ap == null || ap.partPrefab == null || ap.partPrefab.Modules == null) continue;
            for (int j = 0; j < ap.partPrefab.Modules.Count; j++)
            {
                PartModule m = ap.partPrefab.Modules[j];
                if (m != null && String.Equals(m.moduleName, moduleName, StringComparison.Ordinal))
                {
                    return ap.name;
                }
            }
        }
        return null;
    }

    private ProtoVessel CreateOrbitalProtoVessel(
        string name,
        List<string> partNames,
        double altitude,
        double meanAnomalyDeg,
        bool setAutostruts,
        bool addToFlightState)
    {
        if (partNames == null || partNames.Count == 0)
        {
            return null;
        }

        CelestialBody kerbin = FlightGlobals.GetHomeBody();
        if (kerbin == null)
        {
            kerbin = PSystemManager.Instance != null
                ? PSystemManager.Instance.localBodies.FirstOrDefault(b => b.isHomeWorld)
                : null;
        }
        double bodyRadius = kerbin != null ? kerbin.Radius : 600000.0;
        Orbit orbit = new Orbit(
            0.0,
            0.0,
            bodyRadius + altitude,
            0.0,
            0.0,
            meanAnomalyDeg * Math.PI / 180.0,
            0.0,
            kerbin);

        ConfigNode vNode = ProtoVessel.CreateVesselNode(name, VesselType.Ship, orbit, 0, new ConfigNode[0]);
        vNode.SetValue("sit", "ORBITING", true);
        vNode.SetValue("landed", "False", true);
        vNode.SetValue("splashed", "False", true);
        float yCursor = 0f;
        float prevBottomOffset = 0f;
        uint[] uids = new uint[partNames.Count];
        for (int i = 0; i < partNames.Count; i++)
        {
            uids[i] = nextFlightId++;
        }

        for (int i = 0; i < partNames.Count; i++)
        {
            AvailablePart ap = PartLoader.getPartInfoByName(partNames[i]);
            if (ap == null) continue;

            AttachNode topNode = ap.partPrefab != null ? ap.partPrefab.FindAttachNode("top") : null;
            AttachNode bottomNode = ap.partPrefab != null ? ap.partPrefab.FindAttachNode("bottom") : null;
            bool radialPart = i > 0 && topNode == null;
            float partX = radialPart ? 0.55f : 0f;
            float partY = radialPart ? yCursor : yCursor;
            if (!radialPart)
            {
                float topOffset = topNode != null ? topNode.position.y : 0.6f;
                float bottomOffset = bottomNode != null ? bottomNode.position.y : -0.6f;
                if (i > 0)
                {
                    yCursor += prevBottomOffset - topOffset;
                }
                partY = yCursor;
                prevBottomOffset = bottomOffset;
            }

            ConfigNode pNode = vNode.AddNode("PART");
            pNode.AddValue("name", ap.name);
            pNode.AddValue("cid", unchecked((uint)ap.name.GetHashCode()).ToString(CultureInfo.InvariantCulture));
            pNode.AddValue("uid", uids[i]);
            pNode.AddValue("mid", uids[0]);
            pNode.AddValue("persistentId", nextFlightId++);
            pNode.AddValue("parent", radialPart ? 0 : (i == 0 ? 0 : i - 1));
            pNode.AddValue("position", partX.ToString("0.000", CultureInfo.InvariantCulture) + "," + partY.ToString("0.000", CultureInfo.InvariantCulture) + ",0");
            pNode.AddValue("rotation", "0,0,0,1");
            pNode.AddValue("mirror", "1,1,1");
            pNode.AddValue("symMethod", "Radial");
            pNode.AddValue("istg", i == partNames.Count - 1 ? 0 : 1);
            pNode.AddValue("resPri", 0);
            pNode.AddValue("dstg", 0);
            pNode.AddValue("sqor", -1);
            pNode.AddValue("sepI", -1);
            pNode.AddValue("sidx", -1);
            pNode.AddValue("attm", radialPart ? 1 : 0);
            pNode.AddValue("srfN", radialPart ? "srfAttach, 0" : "None, -1");
            if (!radialPart && i > 0 && topNode != null)
            {
                pNode.AddValue("attN", "top, " + (i - 1));
            }
            if (!radialPart && i < partNames.Count - 1 && bottomNode != null)
            {
                bool nextIsRadial = false;
                AvailablePart nextAp = PartLoader.getPartInfoByName(partNames[i + 1]);
                if (nextAp != null && nextAp.partPrefab != null && nextAp.partPrefab.FindAttachNode("top") == null)
                {
                    nextIsRadial = true;
                }
                if (!nextIsRadial)
                {
                    pNode.AddValue("attN", "bottom, " + (i + 1));
                }
            }
            pNode.AddValue("mass", ap.partPrefab.mass.ToString("G", CultureInfo.InvariantCulture));
            pNode.AddValue("temp", 290);
            pNode.AddValue("tempExt", 290);
            pNode.AddValue("expt", 0.5);
            pNode.AddValue("state", 0);
            pNode.AddValue("attached", true);
            pNode.AddValue("autostrutMode", setAutostruts && i > 0 ? "Grandparent" : "Off");
            pNode.AddValue("rigidAttachment", false);
            pNode.AddValue("flag", "");
            pNode.AddValue("rTrf", ap.name);
            pNode.AddValue("modCost", 0);

            if (ap.partPrefab.Resources != null)
            {
                for (int r = 0; r < ap.partPrefab.Resources.Count; r++)
                {
                    PartResource res = ap.partPrefab.Resources[r];
                    ConfigNode rNode = pNode.AddNode("RESOURCE");
                    rNode.AddValue("name", res.resourceName);
                    rNode.AddValue("amount", res.maxAmount.ToString("G", CultureInfo.InvariantCulture));
                    rNode.AddValue("maxAmount", res.maxAmount.ToString("G", CultureInfo.InvariantCulture));
                    rNode.AddValue("flowState", true);
                }
            }
        }

        if (addToFlightState)
        {
            return HighLogic.CurrentGame.AddVessel(vNode);
        }

        return new ProtoVessel(vNode, HighLogic.CurrentGame);
    }

    private Vessel SpawnVessel(ProtoVessel pv)
    {
        if (pv == null)
        {
            return null;
        }

        // HighLogic.CurrentGame.AddVessel(vNode) may already have loaded the
        // vessel into pv.vesselRef when within physics range; calling pv.Load()
        // again duplicates every part with identical flightIDs.
        if (pv.vesselRef == null)
        {
            pv.Load(HighLogic.CurrentGame.flightState);
        }

        return pv.vesselRef;
    }

    private IEnumerator SwitchAndSettle(Vessel v, string label)
    {
        Check(v != null, label + " vessel failed to spawn");
        if (v == null) yield break;

        FlightGlobals.ForceSetActiveVessel(v);
        int wait = 0;
        while ((v.packed || !v.loaded) && wait < 120)
        {
            yield return Step;
            wait++;
        }
        for (int i = 0; i < 15; i++) yield return Step;
    }
}
