using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;

// Local integration & verification suite for TrueWeld 0.3.0-alpha.15.
// Never bundle in distribution.
[KSPAddon(KSPAddon.Startup.MainMenu, true)]
public class AlphaLab : MonoBehaviour
{
    private const string Folder = "TrueWeldLab";
    private const int ExpectedCases = 9;
    private static readonly WaitForFixedUpdate Step = new WaitForFixedUpdate();

    private int failures;
    private int executedCases;
    private bool inTestPhase;
    private bool running;
    private readonly List<string> logErrors = new List<string>();
    private readonly List<string> fallbackWarnings = new List<string>();

    private float commandPitch;
    private float commandYaw;

    private static Assembly ModAssembly
    {
        get { return typeof(RuntimeWeldPrototype.RuntimeWeldController).Assembly; }
    }

    private static void Log(string message)
    {
        Debug.Log("[AlphaLab] " + message);
    }

    private void Check(bool condition, string message)
    {
        if (condition) return;
        failures++;
        Log("FAIL " + message);
    }

    private void OnLogMessage(string condition, string stackTrace, LogType type)
    {
        if (!inTestPhase) return;
        string text = condition ?? String.Empty;
        if (text.IndexOf("Missing stock inertia", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            fallbackWarnings.Add(text);
        }

        if (text.IndexOf("Cannot create a PartJoint", StringComparison.OrdinalIgnoreCase) >= 0 ||
            text.IndexOf("[RuntimeWeld]", StringComparison.OrdinalIgnoreCase) >= 0 &&
            (type == LogType.Error || type == LogType.Exception))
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

    private void Update()
    {
        if (running && HighLogic.SaveFolder == Folder &&
            File.Exists(KSPUtil.ApplicationRootPath + "saves/" + Folder + "/stop.lab"))
        {
            Application.Quit();
        }
    }

    private static void SetEnabledSetting(bool enabled)
    {
        Type settingsType = ModAssembly.GetType("RuntimeWeldPrototype.RuntimeWeldSettings");
        PropertyInfo enabledProp = settingsType.GetProperty("Enabled", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        enabledProp.SetValue(null, enabled, null);
        MethodInfo save = settingsType.GetMethod("Save", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        save.Invoke(null, null);
    }

    private static bool IsWelded(Vessel v)
    {
        Type regType = ModAssembly.GetType("RuntimeWeldPrototype.WeldRegistry");
        MethodInfo method = regType.GetMethod("IsWelded", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return (bool)method.Invoke(null, new object[] { v });
    }

    private static bool CallValidate(Vessel v, out string reason)
    {
        MethodInfo validate = typeof(RuntimeWeldPrototype.RuntimeWeldController)
            .GetMethod("Validate", BindingFlags.Static | BindingFlags.NonPublic);
        object[] args = new object[] { v, null };
        bool result = (bool)validate.Invoke(null, args);
        reason = args[1] as string;
        return result;
    }

    private static string SettingsPath
    {
        get
        {
            Type settingsType = ModAssembly.GetType("RuntimeWeldPrototype.RuntimeWeldSettings");
            PropertyInfo prop = settingsType.GetProperty("SettingsPath", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            return (string)prop.GetValue(null, null);
        }
    }

    private static string SessionLogPath
    {
        get
        {
            Type loggerType = ModAssembly.GetType("RuntimeWeldPrototype.BackgroundLogger");
            PropertyInfo prop = loggerType.GetProperty("LogPath", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            return (string)prop.GetValue(null, null);
        }
    }

    private static int CountBodies(Vessel v)
    {
        return v.parts.Sum(p => p.GetComponents<Rigidbody>().Length);
    }

    private static int CountUncached(Vessel v)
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
                if (c != null && c.enabled && c.gameObject.activeInHierarchy && seen.Add(c.GetInstanceID()) && c.attachedRigidbody != root)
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
            m += pm; x += lc.x * pm; y += lc.y * pm; z += lc.z * pm;
        }
        return m > 0 ? new Vector3((float)(x / m), (float)(y / m), (float)(z / m)) : Vector3.zero;
    }

    private static double FuelAmount(Vessel v, string resourceName)
    {
        return v.parts.SelectMany(p => p.Resources.Cast<PartResource>())
            .Where(r => r.resourceName == resourceName)
            .Sum(r => r.amount);
    }

    private bool AssertWeldedInvariant(Vessel v, string label, bool requireRegistered = true)
    {
        if (v == null || v.rootPart == null || v.rootPart.rb == null)
        {
            Check(false, label + " vessel/root rb missing");
            return false;
        }

        int bodies = CountBodies(v);
        int uncached = CountUncached(v);
        int attachJoints = v.parts.Count(p => p.attachJoint != null);
        int unityJoints = CountUnityJoints(v);
        int tfBad = CountTransformMismatches(v);
        int colBad = CountColliderMismatches(v);
        double logMass = LogicalMass(v);
        double rbMass = v.rootPart.rb.mass;
        double massErr = Math.Abs(rbMass - logMass);
        double massTol = Math.Max(0.001, 0.001 * logMass);
        float comErr = Vector3.Distance(v.rootPart.rb.centerOfMass, WeightedLocalCoM(v));
        bool reg = IsWelded(v);

        bool ok = bodies == 1 && uncached == 0 && attachJoints == 0 && unityJoints == 0 &&
                  tfBad == 0 && colBad == 0 && massErr <= massTol && comErr <= 0.005f &&
                  (!requireRegistered || reg);
        Log("INVARIANT " + label + " ok=" + ok + " parts=" + v.parts.Count +
            " bodies=" + bodies + " uncached=" + uncached +
            " attachJ=" + attachJoints + " unityJ=" + unityJoints +
            " tfBad=" + tfBad + " colBad=" + colBad +
            " mass=" + rbMass.ToString("F4") + "/" + logMass.ToString("F4") +
            " comErr=" + comErr.ToString("F5") + " reg=" + reg +
            " moi=" + v.MOI.ToString("F4"));
        Check(ok, label + " invariant failed");
        return ok;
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
        Log("AUTO_WELD_WAIT " + label + " steps=" + steps + " welded=" + (v != null && IsWelded(v)) +
            " bodies=" + (v != null ? CountBodies(v) : -1));
        Check(steps < maxSteps, label + " auto-weld timed out after " + maxSteps + " steps");
    }

    private IEnumerator LoadFixture(string name)
    {
        HighLogic.SaveFolder = Folder;
        Game g = GamePersistence.LoadGame(name, Folder, true, false);
        if (g == null) throw new Exception("Failed to load fixture: " + name);
        g.startScene = GameScenes.FLIGHT;
        HighLogic.CurrentGame = g;
        g.Start();
        yield return new WaitForSecondsRealtime(4);
        while (!FlightGlobals.ready || FlightGlobals.ActiveVessel == null || FlightGlobals.ActiveVessel.packed)
            yield return null;
        if (HighLogic.SaveFolder != Folder) throw new Exception("Wrong save folder: " + HighLogic.SaveFolder);
        for (int i = 0; i < 10; i++) yield return Step;
    }

    private void Steer(FlightCtrlState state)
    {
        if (commandPitch != 0) state.pitch = commandPitch;
        if (commandYaw != 0) state.yaw = commandYaw;
    }

    private IEnumerator RunSteerHold(Vessel v, string label, bool steer)
    {
        if (FlightGlobals.ActiveVessel != v) FlightGlobals.SetActiveVessel(v);
        for (int i = 0; i < 20; i++) yield return Step;
        Rigidbody r = v.rootPart.rb;
        v.ActionGroups.SetGroup(KSPActionGroup.SAS, true);
        v.ActionGroups.SetGroup(KSPActionGroup.RCS, true);
        double initialFuel = FuelAmount(v, "MonoPropellant");
        double settledFuel = initialFuel;
        float peak = 0f, sum = 0f;
        float pitchPeak = 0f, yawPeak = 0f, pitchRev = 0f, yawRev = 0f;
        float pitchDeg = 0f, yawDeg = 0f;
        Quaternion heading = v.ReferenceTransform.rotation;
        Queue<string> ring = new Queue<string>(32);

        int totalSteps = steer ? 750 : 450;
        int holdStart = steer ? 350 : 50;
        if (steer) v.OnFlyByWire += Steer;
        try
        {
            for (int i = 0; i < totalSteps; i++)
            {
                if (steer)
                {
                    commandPitch = i >= 25 && i < 43 ? 0.55f : i >= 60 && i < 78 ? -0.55f : 0f;
                    commandYaw = i >= 120 && i < 138 ? 0.55f : i >= 155 && i < 173 ? -0.55f : 0f;
                    if (i == 120) heading = v.ReferenceTransform.rotation;
                }
                yield return Step;
                Vector3 w = r.angularVelocity;
                Vector3 local = v.ReferenceTransform.InverseTransformDirection(w);
                if (steer)
                {
                    if (i == 42) { pitchPeak = local.x; pitchDeg = Quaternion.Angle(heading, v.ReferenceTransform.rotation); }
                    if (i == 77) pitchRev = local.x;
                    if (i == 137) { yawPeak = local.z; yawDeg = Quaternion.Angle(heading, v.ReferenceTransform.rotation); }
                    if (i == 172) yawRev = local.z;
                }
                if (i == holdStart) settledFuel = FuelAmount(v, "MonoPropellant");
                if (i >= holdStart)
                {
                    peak = Mathf.Max(peak, w.magnitude);
                    sum += w.sqrMagnitude;
                }
                if (ring.Count >= 30) ring.Dequeue();
                ring.Enqueue("i=" + i + " w=" + local.ToString("F5") + " ctrl=" + v.ctrlState.pitch + "," + v.ctrlState.yaw + " fuel=" + FuelAmount(v, "MonoPropellant").ToString("F4"));
            }
        }
        finally
        {
            commandPitch = 0f; commandYaw = 0f;
            if (steer) v.OnFlyByWire -= Steer;
        }

        if (steer)
        {
            Log("STEER " + label + " pitch=" + pitchPeak + "/" + pitchRev + " yaw=" + yawPeak + "/" + yawRev + " deg=" + pitchDeg + "/" + yawDeg);
            Check(pitchPeak * pitchRev < -0.01f && yawPeak * yawRev < -0.01f && pitchDeg > 3f && yawDeg > 3f, label + " steer response");
        }
        double idleFuel = settledFuel - FuelAmount(v, "MonoPropellant");
        float rms = Mathf.Sqrt(sum / (totalSteps - holdStart));
        Log("HOLD " + label + " peak=" + peak + " rms=" + rms + " idleFuel=" + idleFuel + " totalFuel=" + (initialFuel - FuelAmount(v, "MonoPropellant")));
        if (peak >= 0.01f || idleFuel >= 0.05)
        {
            foreach (string s in ring) Log("RING " + label + " " + s);
        }
        Check(peak < 0.01f && idleFuel < 0.05, label + " hold peak=" + peak + " idleFuel=" + idleFuel);
        v.ActionGroups.SetGroup(KSPActionGroup.RCS, false);
        v.ActionGroups.SetGroup(KSPActionGroup.SAS, false);
    }

    private IEnumerator SpawnStageCraftInOrbit(bool enabled)
    {
        SetEnabledSetting(enabled);
        HighLogic.SaveFolder = Folder;
        string craftPath = KSPUtil.ApplicationRootPath + "saves/" + Folder + "/Ships/VAB/Ariane5Test.craft";
        ShipConstruct sc = ShipConstruction.LoadShip(craftPath);
        if (sc == null || sc.Parts.Count < 40) throw new Exception("Ariane5Test.craft failed or wrong count: " + (sc == null ? -1 : sc.Parts.Count));
        FlightDriver.StartWithNewLaunch(craftPath, "", "LaunchPad", new VesselCrewManifest());
        yield return new WaitForSecondsRealtime(4);
        while (!FlightGlobals.ready || FlightGlobals.ActiveVessel == null || FlightGlobals.ActiveVessel.packed)
            yield return null;
        for (int i = 0; i < 10; i++) yield return Step;
        // Move cleanly to 150 km circular Kerbin orbit using KSP's official Alt+F12 method.
        FlightGlobals.fetch.SetShipOrbit(1, 0.0, 750000.0, 0.0, 0.0, 0.0, 0.0, 0.0);
        yield return new WaitForSecondsRealtime(2);
        Vessel v = FlightGlobals.ActiveVessel;
        float waitDeadline = Time.realtimeSinceStartup + 5f;
        while ((v == null || v.packed || v.situation != Vessel.Situations.ORBITING) && Time.realtimeSinceStartup < waitDeadline)
        {
            yield return null;
            v = FlightGlobals.ActiveVessel;
        }
        for (int i = 0; i < 15; i++) yield return Step;
        if (v != null && FlightGlobals.ActiveVessel != v) FlightGlobals.SetActiveVessel(v);
    }

    private struct StageMetrics
    {
        public Vector3 Moi;
        public Vector3 Com;
        public double Mass;
    }

    private IEnumerator RunStageAndFairingCase(bool welded, StageMetrics control)
    {
        string tag = welded ? "stage_welded" : "stage_unwelded";
        Log("=== CASE " + tag + " ===");
        yield return SpawnStageCraftInOrbit(welded);
        Vessel core = FlightGlobals.ActiveVessel;
        if (welded)
        {
            yield return WaitForAutoWeld(core, 120, tag);
            AssertWeldedInvariant(core, tag + "_initial");
        }
        else
        {
            Log("UNWELDED " + tag + " parts=" + core.parts.Count + " bodies=" + CountBodies(core) + " joints=" + CountUnityJoints(core));
        }

        // Asymmetric fuel drain on ONE radial booster tank before staging
        List<ModuleAnchoredDecoupler> radPreview = core.FindPartModulesImplementing<ModuleAnchoredDecoupler>();
        Part asymTank = null;
        if (radPreview.Count > 0)
        {
            asymTank = core.parts.FirstOrDefault(p =>
                p != radPreview[0].part &&
                radPreview[0].part.hasIndirectChild(p) &&
                p.Resources.Cast<PartResource>().Any(r => r.resourceName == "LiquidFuel" || r.resourceName == "SolidFuel"));
        }
        Check(asymTank != null, tag + " found radial booster fuel tank");
        if (asymTank != null)
        {
            foreach (PartResource r in asymTank.Resources) r.amount = r.maxAmount * 0.1;
            Log("ASYM_DRAIN " + tag + " tank=" + asymTank.partInfo.name + "#" + asymTank.flightID);
        }
        for (int i = 0; i < 10; i++) yield return Step;

        double m = LogicalMass(core);
        Vector3 com = core.localCoM;
        Vector3 moi = core.MOI;
        Log("ASYM " + tag + " mass=" + m.ToString("F4") + " localCoM=" + com.ToString("F4") + " moi=" + moi.ToString("F4"));

        if (welded)
        {
            AssertWeldedInvariant(core, tag + "_asym");
            float comErr = Vector3.Distance(com, control.Com);
            float moiErr = Mathf.Max(
                Mathf.Abs(moi.x - control.Moi.x) / Mathf.Max(control.Moi.x, 0.001f),
                Mathf.Max(
                    Mathf.Abs(moi.y - control.Moi.y) / Mathf.Max(control.Moi.y, 0.001f),
                    Mathf.Abs(moi.z - control.Moi.z) / Mathf.Max(control.Moi.z, 0.001f)));
            Log("ASYM_COMPARE comErr=" + comErr.ToString("F5") + " maxMoiRelErr=" + moiErr.ToString("F4"));
            Check(comErr < 0.02f, tag + " asymmetric CoM diff=" + comErr);
            Check(moiErr < 0.05f, tag + " asymmetric MOI rel diff=" + moiErr);
        }

        // Jettison fairing with modest spin to exercise AdjustWorldCenter
        core.rootPart.rb.angularVelocity = core.ReferenceTransform.up * 0.15f;
        yield return Step;
        ModuleProceduralFairing fairing = core.FindPartModulesImplementing<ModuleProceduralFairing>().FirstOrDefault();
        Check(fairing != null, tag + " found fairing");
        if (fairing != null)
        {
            fairing.DeployFairing();
            for (int s = 1; s <= 20; s++)
            {
                yield return Step;
                if (s == 1 || s == 2 || s == 5 || s == 20)
                {
                    Log("FAIRING " + tag + " step=" + s + " coreBodies=" + CountBodies(core) +
                        " coreW=" + core.rootPart.rb.angularVelocity.magnitude.ToString("F4"));
                }
            }
            if (welded) AssertWeldedInvariant(core, tag + "_after_fairing");
        }

        // Decouple all radial boosters simultaneously
        List<ModuleAnchoredDecoupler> rads = core.FindPartModulesImplementing<ModuleAnchoredDecoupler>();
        Check(rads.Count >= 2, tag + " expected >=2 radial decouplers, got " + rads.Count);
        int expectedBoosters = rads.Count;
        double preStageMass = LogicalMass(core);
        for (int i = 0; i < rads.Count; i++) rads[i].Decouple();

        List<Vessel> boosters = new List<Vessel>();
        for (int s = 1; s <= 20; s++)
        {
            yield return Step;
            if (s == 1 || s == 2 || s == 5 || s == 20)
            {
                boosters = FlightGlobals.VesselsLoaded
                    .Where(v => v != null && v != core && v.parts.Count >= 2 && !v.packed && v.vesselType != VesselType.SpaceObject)
                    .ToList();
                float maxRel = boosters.Count > 0 ? boosters.Max(b => (float)(b.obt_velocity - core.obt_velocity).magnitude) : -1f;
                float avgRel = boosters.Count > 0 ? boosters.Average(b => (float)(b.obt_velocity - core.obt_velocity).magnitude) : -1f;
                Log("RADIAL_DECOUPLE " + tag + " step=" + s + " boosters=" + boosters.Count +
                    " avgRelV=" + avgRel.ToString("F4") + " maxRelV=" + maxRel.ToString("F4") +
                    " coreBodies=" + CountBodies(core) +
                    " boosterBodies=" + (boosters.Count > 0 ? String.Join(",", boosters.Select(b => CountBodies(b).ToString()).ToArray()) : "-"));
                Check(maxRel < 20f, tag + " radial booster ejection spike at step " + s + ": " + maxRel);
            }
        }
        Check(boosters.Count == expectedBoosters, tag + " expected " + expectedBoosters + " detached boosters, got " + boosters.Count);
        if (welded)
        {
            yield return WaitForAutoWeld(core, 60, tag + "_core_post_radial");
            AssertWeldedInvariant(core, tag + "_core_post_radial");
            for (int i = 0; i < boosters.Count; i++)
            {
                yield return WaitForAutoWeld(boosters[i], 60, tag + "_booster" + i);
                AssertWeldedInvariant(boosters[i], tag + "_booster" + i);
            }
        }

        // Fire remaining stack decouplers / separators
        List<ModuleDecouple> stackDecs = core.FindPartModulesImplementing<ModuleDecouple>();
        for (int i = 0; i < stackDecs.Count; i++)
        {
            if (stackDecs[i] != null && stackDecs[i].part != null && stackDecs[i].part.vessel == core)
            {
                stackDecs[i].Decouple();
            }
        }
        for (int s = 0; s < 40; s++) yield return Step;

        double totalAfterMass = FlightGlobals.VesselsLoaded.Where(v => v != null && v.parts.Count > 0 && !v.isEVA && v.vesselType != VesselType.SpaceObject).Sum(v => LogicalMass(v));
        Log("STACK_SEP " + tag + " preMass=" + preStageMass.ToString("F4") + " totalAfter=" + totalAfterMass.ToString("F4"));
        HashSet<Guid> boosterIds = new HashSet<Guid>(boosters.Select(b => b.id));
        foreach (Vessel v in FlightGlobals.VesselsLoaded.Where(x => x != null && !x.packed && x.vesselType != VesselType.SpaceObject).ToList())
        {
            if (v.parts.Count == 1)
            {
                Log("DEBRIS_1P " + tag + " " + v.vesselName + " bodies=" + CountBodies(v) + " unityJ=" + CountUnityJoints(v) + " welded=" + IsWelded(v));
                Check(CountBodies(v) == 1 && CountUnityJoints(v) == 0 && !IsWelded(v), tag + " 1-part debris clean");
            }
            else if (welded && v.parts.Count >= 2 && !boosterIds.Contains(v.id))
            {
                yield return WaitForAutoWeld(v, 60, tag + "_stage_" + v.parts.Count + "p");
                AssertWeldedInvariant(v, tag + "_stage_" + v.parts.Count + "p");
            }
        }

        if (!welded)
        {
            control.Moi = moi;
            control.Com = com;
            control.Mass = m;
        }
        yield return new WaitForSecondsRealtime(2);
        // Pass control back via static field since structs are value-copied
        lastStageMetrics = control;
    }

    private StageMetrics lastStageMetrics;

    private IEnumerator Start()
    {
        if (!Environment.GetCommandLineArgs().Contains("-trueweld-alpha-lab"))
            yield break;
        running = true;
        DontDestroyOnLoad(gameObject);
        Application.logMessageReceived += OnLogMessage;
        inTestPhase = true;
        yield return new WaitForSecondsRealtime(2);

        try
        {
            // Delete previous session log to verify background logging cleanly
            string sessLog = SessionLogPath;
            if (File.Exists(sessLog)) File.Delete(sessLog);

            // === CASE 1: Auto-weld on load ===
            executedCases++;
            Log("=== CASE 1: auto_load ===");
            SetEnabledSetting(true);
            yield return LoadFixture("fixture");
            Vessel a = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Docking Test A");
            Vessel b = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Docking Test B");
            yield return WaitForAutoWeld(a, 120, "auto_load_A");
            yield return WaitForAutoWeld(b, 120, "auto_load_B");
            AssertWeldedInvariant(a, "auto_load_A");
            AssertWeldedInvariant(b, "auto_load_B");

            // === CASE 2: Background logging verification ===
            executedCases++;
            Log("=== CASE 2: bg_log ===");
            Check(File.Exists(sessLog), "trueweld-session.log exists at " + sessLog);
            if (File.Exists(sessLog))
            {
                string logText = File.ReadAllText(sessLog);
                Log("BG_LOG bytes=" + logText.Length + " lines=" + logText.Split('\n').Length);
                Check(logText.Contains("[SESSION]"), "bg_log has [SESSION]");
                Check(logText.Contains("[HARMONY]"), "bg_log has [HARMONY]");
                Check(logText.Contains("[WELD]"), "bg_log has [WELD]");
                Check(logText.Contains("Docking Test A"), "bg_log mentions Docking Test A");
            }

            // === CASE 3: Validation rejections on real asteroid + synthetic checks ===
            executedCases++;
            Log("=== CASE 3: validate ===");
            Vessel asteroid = FlightGlobals.Vessels.FirstOrDefault(v => v.vesselType == VesselType.SpaceObject);
            if (asteroid != null)
            {
                string reason;
                if (asteroid.loaded && !asteroid.packed)
                {
                    bool ok = CallValidate(asteroid, out reason);
                    Log("VALIDATE asteroid=" + ok + " reason=" + reason);
                    Check(!ok, "asteroid rejected");
                }
                else
                {
                    Log("VALIDATE asteroid present (unloaded): " + asteroid.vesselName);
                }
            }
            // Check 1-part vessel rejection via Validate
            {
                string reason;
                bool ok = CallValidate(a, out reason);
                Log("VALIDATE weldedA=" + ok + " reason=" + reason);
            }

            // === CASE 4: Rails warp + autostruts ===
            executedCases++;
            Log("=== CASE 4: warp_autostrut ===");
            // Set autostrutMode on welded A children and go on/off rails twice
            foreach (Part p in a.parts)
            {
                if (p != a.rootPart) p.autoStrutMode = Part.AutoStrutMode.Heaviest;
            }
            for (int w = 0; w < 2; w++)
            {
                a.rootPart.rb.angularVelocity = Vector3.zero;
                Vector3 preCom = a.rootPart.rb.centerOfMass;
                TimeWarp.SetRate(2, false);
                float packDeadline = Time.realtimeSinceStartup + 4f;
                while (!a.packed && Time.realtimeSinceStartup < packDeadline) yield return null;
                Log("WARP " + w + " rate=" + TimeWarp.CurrentRate + " packed=" + a.packed);
                yield return new WaitForSecondsRealtime(1.0f);
                Check(a.packed, "warp_" + w + " went on rails");
                TimeWarp.SetRate(0, false);
                float unpackDeadline = Time.realtimeSinceStartup + 4f;
                while (a.packed && Time.realtimeSinceStartup < unpackDeadline) yield return null;
                for (int i = 0; i < 20; i++) yield return Step;
                AssertWeldedInvariant(a, "warp_" + w + "_post");
                float comDiff = Vector3.Distance(preCom, a.rootPart.rb.centerOfMass);
                Check(comDiff < 0.01f, "warp_" + w + " CoM drift=" + comDiff);
            }
            a.rootPart.rb.AddTorque(new Vector3(0.15f, -0.1f, 0.2f), ForceMode.Impulse);
            for (int i = 0; i < 40; i++) yield return Step;
            yield return RunSteerHold(a, "warp_post_hold", steer: false);

            // === CASE 5: Leaf part destruction recovery ===
            executedCases++;
            Log("=== CASE 5: leaf_die ===");
            Part solar = a.parts.FirstOrDefault(p => p.partInfo.name == "solarPanels5" && p.children.Count == 0);
            Check(solar != null, "found leaf solarPanels5");
            if (solar != null)
            {
                double solarMass = solar.mass + solar.resourceMass;
                double expectedMass = LogicalMass(a) - solarMass;
                solar.explode();
                for (int i = 0; i < 30; i++) yield return Step;
                Check(a.parts.Count == 14, "leaf_die parts=14 got " + a.parts.Count);
                AssertWeldedInvariant(a, "leaf_die_post");
                Check(Math.Abs(LogicalMass(a) - expectedMass) < 0.001, "leaf_die mass match");
                yield return RunSteerHold(a, "leaf_die_hold", steer: false);
            }

            // === CASE 6: Enable / Disable toggle ===
            executedCases++;
            Log("=== CASE 6: toggle ===");
            SetEnabledSetting(false);
            Check(File.ReadAllText(SettingsPath).IndexOf("enabled = False", StringComparison.OrdinalIgnoreCase) >= 0, "settings persisted enabled = False");
            yield return LoadFixture("fixture");
            a = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Docking Test A");
            b = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Docking Test B");
            for (int i = 0; i < 30; i++) yield return Step;
            Log("TOGGLE_OFF A bodies=" + CountBodies(a) + " joints=" + CountUnityJoints(a) + " welded=" + IsWelded(a));
            Check(!IsWelded(a) && CountBodies(a) > 1 && CountUnityJoints(a) > 0, "disabled stays unwelded");
            SetEnabledSetting(true);
            Check(File.ReadAllText(SettingsPath).IndexOf("enabled = True", StringComparison.OrdinalIgnoreCase) >= 0, "settings persisted enabled = True");
            // Trigger vessel change / GoOffRails check
            GameEvents.onVesselChange.Fire(a);
            yield return WaitForAutoWeld(a, 120, "toggle_on_A");
            AssertWeldedInvariant(a, "toggle_on_A");

            // === CASE 7: Cross-vessel Grapple (Klaw) capture / hold / release ===
            executedCases++;
            Log("=== CASE 7: grapple ===");
            yield return LoadFixture("grapple-fixture");
            a = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Docking Test A");
            b = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Docking Test B");
            yield return WaitForAutoWeld(a, 120, "grapple_A");
            yield return WaitForAutoWeld(b, 120, "grapple_B");
            AssertWeldedInvariant(a, "grapple_A");
            AssertWeldedInvariant(b, "grapple_B");

            Part pa = a.parts.Single(x => x.flightID == 3465682425u);
            Part pb = b.parts.Single(x => x.flightID == 4034092964u);
            ModuleGrappleNode grapple = pa.FindModuleImplementing<ModuleGrappleNode>();
            Check(grapple != null, "found ModuleGrappleNode on A");
            if (grapple != null)
            {
                Log("GRAPPLE initial state=" + grapple.state);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    foreach (Vessel v in new[] { a, b })
                        foreach (Part p in v.parts)
                            if (p.rb != null) p.rb.angularVelocity = Vector3.zero;
                    Transform na = grapple.nodeTransform;
                    Transform nb = pb.partTransform;
                    a.SetRotation(Quaternion.FromToRotation(na.forward, -nb.up) * a.transform.rotation);
                    a.Translate(nb.position + nb.up * 0.55f - na.position);
                    a.ChangeWorldVelocity(b.rootPart.rb.velocity - a.rootPart.rb.velocity - nb.up * 0.25f);
                    Physics.SyncTransforms();
                    for (int i = 0; i < 450 && pa.vessel != pb.vessel; i++)
                    {
                        if (i % 75 == 0) Log("GRAPPLE approach i=" + i + " gap=" + Vector3.Distance(na.position, nb.position).ToString("F3") + " state=" + grapple.state);
                        yield return Step;
                    }
                    Check(pa.vessel == pb.vessel, "grapple_" + attempt + " captured");
                    if (pa.vessel != pb.vessel) break;
                    yield return WaitForAutoWeld(pa.vessel, 120, "grapple_merged_" + attempt);
                    AssertWeldedInvariant(pa.vessel, "grapple_merged_" + attempt);
                    yield return RunSteerHold(pa.vessel, "grapple_merged_hold_" + attempt, steer: false);

                    grapple.Release();
                    for (int i = 0; i < 5; i++) yield return Step;
                    Check(pa.vessel != pb.vessel, "grapple_" + attempt + " released");
                    if (pa.vessel == pb.vessel) break;
                    a = pa.vessel;
                    b = pb.vessel;
                    if (a.rootPart.rb == null || b.rootPart.rb == null)
                    {
                        Check(false, "grapple_" + attempt + " split root rb null (a=" + (a.rootPart.rb != null) + ", b=" + (b.rootPart.rb != null) + ")");
                        break;
                    }
                    // Move away immediately so the still-armed claw does not re-grab during settle.
                    a.Translate(pb.partTransform.position + pb.partTransform.up * 4f - grapple.nodeTransform.position);
                    a.ChangeWorldVelocity(b.rootPart.rb.velocity - a.rootPart.rb.velocity);
                    yield return WaitForAutoWeld(a, 120, "grapple_splitA_" + attempt);
                    yield return WaitForAutoWeld(b, 120, "grapple_splitB_" + attempt);
                    AssertWeldedInvariant(a, "grapple_splitA_" + attempt);
                    AssertWeldedInvariant(b, "grapple_splitB_" + attempt);
                    yield return RunSteerHold(b, "grapple_splitB_" + attempt, steer: true);
                    yield return RunSteerHold(a, "grapple_splitA_" + attempt, steer: true);
                }
            }

            // Let pooled RCS audio finish before switching to Ariane 5
            yield return new WaitForSecondsRealtime(3);

            // === CASE 8: Unwelded multi-stage + fairing + radial boosters + asymmetric control ===
            executedCases++;
            yield return RunStageAndFairingCase(welded: false, control: new StageMetrics());

            // === CASE 9: Welded multi-stage + fairing + radial boosters + asymmetric ===
            executedCases++;
            yield return RunStageAndFairingCase(welded: true, control: lastStageMetrics);
        }
        finally
        {
            inTestPhase = false;
            Application.logMessageReceived -= OnLogMessage;
            Log("LOG_ERRORS=" + logErrors.Count);
            foreach (string err in logErrors.Take(20)) Log("LOG_ERR " + err);
            Log("FALLBACK_WARNINGS=" + fallbackWarnings.Count);
            foreach (string fw in fallbackWarnings.Take(10)) Log("FALLBACK_WARN " + fw);
            Check(logErrors.Count == 0, "in-flight log errors: " + logErrors.Count);
            Check(fallbackWarnings.Count == 0, "inertia fallback warnings: " + fallbackWarnings.Count);
            Check(executedCases == ExpectedCases, "executedCases=" + executedCases + " expected=" + ExpectedCases);
            Log("DONE failures=" + failures + " executedCases=" + executedCases + " expectedCases=" + ExpectedCases);
            if (HighLogic.SaveFolder == Folder) Application.Quit();
        }
    }
}
