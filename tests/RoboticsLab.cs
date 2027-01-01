using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Expansions;
using Expansions.Serenity;
using UnityEngine;

// Opt-in KSP 1.12.5 + Breaking Ground (Serenity) integration test for multi-island
// robotics welding, docking onto robotic stations, and servo actuation/lock cycles.
// Exclude from distribution builds. Launch with: KSP_x64.exe -trueweld-robotics-lab
[KSPAddon(KSPAddon.Startup.MainMenu, true)]
public class RoboticsLab : MonoBehaviour
{
    private const string Folder = "TrueWeldRoboticsLab";
    private const double OrbitSma = 850000.0; // 250 km Kerbin circular orbit
    private static readonly WaitForFixedUpdate Step = new WaitForFixedUpdate();

    private int failures;
    private int executedScenarios;
    private bool inTestPhase;
    private bool running;
    private readonly List<string> logErrors = new List<string>();
    private readonly List<string> fallbackWarnings = new List<string>();

    private static Assembly ModAssembly
    {
        get { return typeof(RuntimeWeldPrototype.RuntimeWeldController).Assembly; }
    }

    private static void Log(string msg)
    {
        Debug.Log("[RoboticsLab] " + msg);
    }

    private void Check(bool ok, string msg)
    {
        if (ok) return;
        failures++;
        Log("FAIL " + msg);
    }

    private void OnLogMessage(string condition, string stackTrace, LogType type)
    {
        if (!inTestPhase) return;
        string text = condition ?? String.Empty;
        if (text.IndexOf("Missing stock inertia", StringComparison.OrdinalIgnoreCase) >= 0)
            fallbackWarnings.Add(text);
        if (text.IndexOf("Cannot create a PartJoint", StringComparison.OrdinalIgnoreCase) >= 0 ||
            (text.IndexOf("[RuntimeWeld]", StringComparison.OrdinalIgnoreCase) >= 0 &&
             (type == LogType.Error || type == LogType.Exception)))
        {
            logErrors.Add(type + ": " + text);
        }
        else if (type == LogType.Exception)
        {
            if (stackTrace != null &&
                (stackTrace.IndexOf("CrewHatchController", StringComparison.Ordinal) >= 0 ||
                 stackTrace.IndexOf("AudioMultiPooledFX", StringComparison.Ordinal) >= 0 ||
                 stackTrace.IndexOf("AlarmClockUIAddPane", StringComparison.Ordinal) >= 0))
                return;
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
        Type t = ModAssembly.GetType("RuntimeWeldPrototype.RuntimeWeldSettings");
        t.GetProperty("Enabled", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).SetValue(null, enabled, null);
        t.GetMethod("Save", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).Invoke(null, null);
    }

    private static bool IsWelded(Vessel v)
    {
        Type t = ModAssembly.GetType("RuntimeWeldPrototype.WeldRegistry");
        return (bool)t.GetMethod("IsWelded", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).Invoke(null, new object[] { v });
    }

    private static int CountBodies(Vessel v)
    {
        return v.parts.Sum(p => p.GetComponents<Rigidbody>().Length);
    }

    private static int CountUncachedBodies(Vessel v)
    {
        return v.parts.Count(p => p.GetComponent<Rigidbody>() != p.rb);
    }

    private static int CountServoRbs(Vessel v)
    {
        return v.parts.Count(p => p.servoRb != null);
    }

    private static int CountColliderMismatches(Vessel v)
    {
        Type ctrl = typeof(RuntimeWeldPrototype.RuntimeWeldController);
        MethodInfo m = ctrl.GetMethod("CountColliderBodyMismatches", BindingFlags.Static | BindingFlags.NonPublic, null, new[] { typeof(Vessel) }, null);
        return m != null ? (int)m.Invoke(null, new object[] { v }) : -1;
    }

    private static int CountTransformMismatches(Vessel v)
    {
        Type ctrl = typeof(RuntimeWeldPrototype.RuntimeWeldController);
        MethodInfo m = ctrl.GetMethod("CountTransformParentMismatches", BindingFlags.Static | BindingFlags.NonPublic, null, new[] { typeof(Vessel) }, null);
        return m != null ? (int)m.Invoke(null, new object[] { v }) : -1;
    }

    private static bool IsFinite(Vector3 v)
    {
        return !float.IsNaN(v.x) && !float.IsNaN(v.y) && !float.IsNaN(v.z) &&
               !float.IsInfinity(v.x) && !float.IsInfinity(v.y) && !float.IsInfinity(v.z);
    }

    private static ConfigNode CreatePartNode(
        string name, uint uid, int parentIdx, Vector3 pos, Quaternion rot,
        int attachMode, string srfN, string[] attNs, float mass)
    {
        ConfigNode p = ProtoVessel.CreatePartNode(name, uid, null);
        p.SetValue("name", name, true);
        p.SetValue("uid", uid.ToString(CultureInfo.InvariantCulture), true);
        p.SetValue("mid", uid.ToString(CultureInfo.InvariantCulture), true);
        p.SetValue("persistentId", uid.ToString(CultureInfo.InvariantCulture), true);
        p.SetValue("cid", unchecked((uint)name.GetHashCode()).ToString(CultureInfo.InvariantCulture), true);
        p.SetValue("parent", parentIdx.ToString(CultureInfo.InvariantCulture), true);
        p.SetValue("position", pos.x.ToString("R", CultureInfo.InvariantCulture) + "," +
                               pos.y.ToString("R", CultureInfo.InvariantCulture) + "," +
                               pos.z.ToString("R", CultureInfo.InvariantCulture), true);
        p.SetValue("rotation", rot.x.ToString("R", CultureInfo.InvariantCulture) + "," +
                               rot.y.ToString("R", CultureInfo.InvariantCulture) + "," +
                               rot.z.ToString("R", CultureInfo.InvariantCulture) + "," +
                               rot.w.ToString("R", CultureInfo.InvariantCulture), true);
        p.SetValue("attm", attachMode.ToString(CultureInfo.InvariantCulture), true);
        p.SetValue("sameVesselCollision", "False", true);
        p.SetValue("attached", "True", true);
        p.SetValue("autostrutMode", "Off", true);
        p.SetValue("rigidAttachment", "False", true);
        p.SetValue("mass", mass.ToString("R", CultureInfo.InvariantCulture), true);
        p.SetValue("rTrf", name, true);

        p.RemoveValues("srfN");
        p.RemoveValues("attN");
        AvailablePart ap = PartLoader.getPartInfoByName(name);
        if (!String.IsNullOrEmpty(srfN))
        {
            p.AddValue("srfN", srfN);
        }
        else if (ap != null && ap.partPrefab != null && ap.partPrefab.srfAttachNode != null &&
                 !String.IsNullOrEmpty(ap.partPrefab.srfAttachNode.id))
        {
            p.AddValue("srfN", ap.partPrefab.srfAttachNode.id + ", -1");
        }
        else
        {
            p.AddValue("srfN", "None, -1");
        }

        HashSet<string> usedAttNodes = new HashSet<string>(StringComparer.Ordinal);
        if (attNs != null)
        {
            for (int i = 0; i < attNs.Length; i++)
            {
                p.AddValue("attN", attNs[i]);
                int comma = attNs[i].IndexOf(',');
                if (comma > 0) usedAttNodes.Add(attNs[i].Substring(0, comma).Trim());
            }
        }
        if (ap != null && ap.partPrefab != null && ap.partPrefab.attachNodes != null)
        {
            for (int i = 0; i < ap.partPrefab.attachNodes.Count; i++)
            {
                AttachNode node = ap.partPrefab.attachNodes[i];
                if (node != null && !String.IsNullOrEmpty(node.id) && usedAttNodes.Add(node.id))
                {
                    p.AddValue("attN", node.id + ", -1");
                }
            }
        }
        return p;
    }

    private static void AddElectricCharge(ConfigNode partNode, double amount, double maxAmount)
    {
        ConfigNode[] existing = partNode.GetNodes("RESOURCE");
        for (int i = 0; i < existing.Length; i++)
        {
            if (existing[i].GetValue("name") == "ElectricCharge")
            {
                existing[i].SetValue("amount", amount.ToString("R", CultureInfo.InvariantCulture), true);
                existing[i].SetValue("maxAmount", maxAmount.ToString("R", CultureInfo.InvariantCulture), true);
                return;
            }
        }

        ConfigNode res = partNode.AddNode("RESOURCE");
        res.AddValue("name", "ElectricCharge");
        res.AddValue("amount", amount.ToString("R", CultureInfo.InvariantCulture));
        res.AddValue("maxAmount", maxAmount.ToString("R", CultureInfo.InvariantCulture));
        res.AddValue("flowState", "True");
        res.AddValue("isTweakable", "True");
        res.AddValue("hideFlow", "False");
        res.AddValue("isVisible", "True");
        res.AddValue("flowMode", "Both");
    }

    private static ConfigNode CreateOrbitalVessel(string name, string type, double mna, List<ConfigNode> parts)
    {
        ConfigNode v = new ConfigNode("VESSEL");
        v.AddValue("pid", Guid.NewGuid().ToString("N"));
        v.AddValue("persistentId", (uint)UnityEngine.Random.Range(100000, 99999999));
        v.AddValue("name", name);
        v.AddValue("type", type);
        v.AddValue("sit", "ORBITING");
        v.AddValue("landed", "False");
        v.AddValue("splashed", "False");
        v.AddValue("met", 0);
        v.AddValue("lct", 0);
        v.AddValue("lastUT", 0);
        v.AddValue("distanceTraveled", 0);
        v.AddValue("root", 0);
        v.AddValue("lat", 0);
        v.AddValue("lon", 0);
        v.AddValue("alt", OrbitSma - 600000.0);
        v.AddValue("hgt", -1);
        v.AddValue("nrm", "0,1,0");
        v.AddValue("rot", "0,0,0,1");
        v.AddValue("CoM", "0,0,0");
        v.AddValue("stg", 0);
        v.AddValue("prst", "False");
        v.AddValue("ref", parts[0].GetValue("uid"));
        v.AddValue("ctrl", "True");
        v.AddValue("PQSMin", 2);
        v.AddValue("PQSMax", 9);
        v.AddValue("GroupOverride", 0);
        v.AddValue("OverrideDefault", "False,False,False,False");
        v.AddValue("OverrideActionControl", "0,0,0,0");
        v.AddValue("OverrideAxisControl", "0,0,0,0");
        v.AddValue("OverrideGroupNames", ",,,");
        ConfigNode orbit = v.AddNode("ORBIT");
        orbit.AddValue("SMA", OrbitSma.ToString("R", CultureInfo.InvariantCulture));
        orbit.AddValue("ECC", 0);
        orbit.AddValue("INC", 0);
        orbit.AddValue("LPE", 0);
        orbit.AddValue("LAN", 0);
        orbit.AddValue("MNA", mna.ToString("R", CultureInfo.InvariantCulture));
        orbit.AddValue("EPH", 100);
        orbit.AddValue("REF", 1);
        for (int i = 0; i < parts.Count; i++) v.AddNode(parts[i]);
        v.AddNode("ACTIONGROUPS");
        v.AddNode("DISCOVERY").AddValue("state", -1);
        v.AddNode("FLIGHTPLAN");
        v.AddNode("CTRLSTATE");
        v.AddNode("VESSELMODULES");
        return v;
    }

    private static List<ConfigNode> BuildRoboticStationParts(uint idBase)
    {
        // Hull island (5 parts, including KAL-1000 controller1000 which MUST weld into hull!):
        //   0: mk1pod_v2 (root)
        //   1: dockingPort2 (top of pod)
        //   2: batteryPack (radial on pod)
        //   3: controller1000 (KAL-1000, radial on pod)
        //   4: structuralPanel1 (bottom of pod)
        // Robotic arm (8 parts across 6 articulation islands):
        //   5: hinge_01 (island 1: servo) attached to 4
        //   6: structuralIBeam2 (island 2: arm beam root) attached to 5 top (moving side)
        //   7: batteryPack (welds into island 2!) radial on 6
        //   8: piston_01 (island 3: servo) attached to 6 top
        //   9: rotoServo_02 (island 4: servo) attached to 8 top (moving side)
        //  10: structuralPanel1 (island 5: end effector root) attached to 9 top (moving side)
        //  11: batteryPack (welds into island 5!) radial on 10
        // Total: 12 parts -> 6 islands (hull + hinge + beam + piston + rotoServo + endEffector)!
        List<ConfigNode> list = new List<ConfigNode>();

        ConfigNode pod = CreatePartNode("mk1pod.v2", idBase + 0, 0, Vector3.zero, Quaternion.identity, 0, null,
            new[] { "top,1", "bottom,4" }, 0.8f);
        AddElectricCharge(pod, 500, 500);
        list.Add(pod);

        list.Add(CreatePartNode("dockingPort2", idBase + 1, 0, new Vector3(0f, 0.6423756f, 0f), Quaternion.identity, 0, null,
            new[] { "bottom,0" }, 0.05f));

        ConfigNode hullBat = CreatePartNode("batteryPack", idBase + 2, 0, new Vector3(0.45f, 0f, 0f), Quaternion.identity, 1, "srfAttach,0", null, 0.005f);
        AddElectricCharge(hullBat, 2000, 2000);
        list.Add(hullBat);

        ConfigNode kal = CreatePartNode("controller1000", idBase + 3, 0, new Vector3(-0.45f, 0f, 0f), Quaternion.identity, 1, "srfAttach,0", null, 0.01f);
        list.Add(kal);

        list.Add(CreatePartNode("structuralPanel1", idBase + 4, 0, new Vector3(0f, -0.4325379f, 0f), Quaternion.identity, 0, null,
            new[] { "top,0", "bottom,5" }, 0.075f));

        // Attach hinge upside-down? Keep upright by placing below panel at bottom-to-bottom offset using 180° X flip!
        float hingeY = -0.4325379f - 0.0275f - 0.3125f;
        Quaternion flip = Quaternion.Euler(180f, 0f, 0f);
        list.Add(CreatePartNode("hinge.01", idBase + 5, 4, new Vector3(0f, hingeY, 0f), flip, 0, null,
            new[] { "bottom,4", "top,6" }, 0.08f));

        float beamY = hingeY - 0.3125f - 1.598274f;
        list.Add(CreatePartNode("structuralIBeam2", idBase + 6, 5, new Vector3(0f, beamY, 0f), flip, 0, null,
            new[] { "bottom,5", "top,8" }, 0.1f));

        ConfigNode armBat = CreatePartNode("batteryPack", idBase + 7, 6, new Vector3(0.2f, beamY, 0f), Quaternion.identity, 1, "srfAttach,6", null, 0.005f);
        AddElectricCharge(armBat, 500, 500);
        list.Add(armBat);

        float pistonY = beamY - 1.598274f - 0.85214f;
        list.Add(CreatePartNode("piston.01", idBase + 8, 6, new Vector3(0f, pistonY, 0f), flip, 0, null,
            new[] { "bottom,6", "top,9" }, 0.06f));

        float servoY = pistonY - 1.30408f;
        list.Add(CreatePartNode("rotoServo.02", idBase + 9, 8, new Vector3(0f, servoY, 0f), flip, 0, null,
            new[] { "bottom,8", "top,10" }, 0.05f));

        float effY = servoY - 0.21796f - 0.0275f;
        list.Add(CreatePartNode("structuralPanel1", idBase + 10, 9, new Vector3(0f, effY, 0f), flip, 0, null,
            new[] { "bottom,9" }, 0.075f));

        ConfigNode effBat = CreatePartNode("batteryPack", idBase + 11, 10, new Vector3(0.25f, effY, 0f), Quaternion.identity, 1, "srfAttach,10", null, 0.005f);
        AddElectricCharge(effBat, 500, 500);
        list.Add(effBat);

        return list;
    }

    private static List<ConfigNode> BuildProbeParts(uint idBase)
    {
        // Pure rigid 4-part probe -> welds to 1 body!
        List<ConfigNode> list = new List<ConfigNode>();
        ConfigNode core = CreatePartNode("probeCoreOcto2.v2", idBase + 0, 0, Vector3.zero, Quaternion.identity, 0, null,
            new[] { "top,1" }, 0.04f);
        AddElectricCharge(core, 200, 200);
        list.Add(core);

        list.Add(CreatePartNode("dockingPort2", idBase + 1, 0, new Vector3(0f, 0.0610621f, 0f), Quaternion.identity, 0, null,
            new[] { "bottom,0" }, 0.05f));

        ConfigNode b1 = CreatePartNode("batteryPack", idBase + 2, 0, new Vector3(0.25f, 0f, 0f), Quaternion.identity, 1, "srfAttach,0", null, 0.005f);
        AddElectricCharge(b1, 200, 200);
        ConfigNode b2 = CreatePartNode("batteryPack", idBase + 3, 0, new Vector3(-0.25f, 0f, 0f), Quaternion.identity, 1, "srfAttach,0", null, 0.005f);
        AddElectricCharge(b2, 200, 200);
        list.Add(b1);
        list.Add(b2);

        return list;
    }

    private IEnumerator LoadGeneratedSave()
    {
        string saveDir = Path.Combine(KSPUtil.ApplicationRootPath, "saves/" + Folder);
        Directory.CreateDirectory(Path.Combine(saveDir, "Ships/VAB"));
        Directory.CreateDirectory(Path.Combine(saveDir, "Ships/SPH"));

        ConfigNode game = new ConfigNode("GAME");
        string ver = Versioning.version_major + "." + Versioning.version_minor + "." + Versioning.Revision;
        game.AddValue("version", ver);
        game.AddValue("versionCreated", ver);
        game.AddValue("Title", "TrueWeldRoboticsLab");
        game.AddValue("Description", "Disposable automated robotics test save");
        game.AddValue("Mode", "SANDBOX");
        game.AddValue("Status", 1);
        game.AddValue("Seed", 12345);
        game.AddValue("ROCSeed", 12345);
        game.AddValue("scene", (int)GameScenes.FLIGHT);
        game.AddValue("editor", "None");
        game.AddValue("flag", "Squad/Flags/default");
        game.AddValue("defaultVABLaunchSite", "LaunchPad");
        game.AddValue("defaultSPHLaunchSite", "Runway");
        game.AddValue("launchID", 2);

        ConfigNode paramsNode = game.AddNode("PARAMETERS");
        ConfigNode flightParams = paramsNode.AddNode("FLIGHT");
        flightParams.AddValue("CanQuickSave", "True");
        flightParams.AddValue("CanQuickLoad", "True");
        flightParams.AddValue("CanAutoSave", "False");
        flightParams.AddValue("CanRestart", "True");

        ConfigNode flightState = game.AddNode("FLIGHTSTATE");
        flightState.AddValue("version", ver);
        flightState.AddValue("UT", 100);
        flightState.AddValue("activeVessel", 0);

        // Station and probe separated by ~25m along orbit
        double probeMna = 25.0 / OrbitSma;
        flightState.AddNode(CreateVesselNode("RoboticsLab Station", "Station", 0.0, BuildRoboticStationParts(60000100u)));
        flightState.AddNode(CreateVesselNode("RoboticsLab Probe", "Probe", probeMna, BuildProbeParts(60000200u)));

        game.AddNode("ROSTER");
        game.AddNode("MESSAGESYSTEM");

        string savePath = Path.Combine(saveDir, "persistent.sfs");
        ConfigNode fileRoot = new ConfigNode();
        fileRoot.AddNode(game);
        fileRoot.Save(savePath);

        HighLogic.SaveFolder = Folder;
        Game loaded = GamePersistence.LoadGame("persistent", Folder, true, false);
        if (loaded == null) throw new Exception("Failed to load generated RoboticsLab save");
        if (loaded.Parameters == null)
            loaded.Parameters = GameParameters.GetDefaultParameters(Game.Modes.SANDBOX, GameParameters.Preset.Normal);
        if (loaded.CrewRoster == null)
            loaded.CrewRoster = new KerbalRoster(Game.Modes.SANDBOX);
        loaded.startScene = GameScenes.FLIGHT;
        HighLogic.CurrentGame = loaded;
        loaded.Start();
        yield return new WaitForSecondsRealtime(4);
        float waitDeadline = Time.realtimeSinceStartup + 45f;
        while (!FlightGlobals.ready || FlightGlobals.ActiveVessel == null || FlightGlobals.ActiveVessel.packed)
        {
            if (Time.realtimeSinceStartup >= waitDeadline)
            {
                throw new TimeoutException("Timed out waiting for RoboticsLab FlightGlobals.ready / unpacked vessel.");
            }
            yield return null;
        }
        for (int i = 0; i < 30; i++) yield return Step;
    }

    private static ConfigNode CreateVesselNode(string name, string type, double mna, List<ConfigNode> parts)
    {
        return CreateOrbitalVessel(name, type, mna, parts);
    }

    private IEnumerator WaitForAutoWeld(Vessel v, int maxSteps, int expectedBodies, string label)
    {
        int steps = 0;
        while (steps < maxSteps)
        {
            if (v != null && IsWelded(v) && CountBodies(v) == expectedBodies) break;
            yield return Step;
            steps++;
        }
        Log("WAIT_WELD " + label + " steps=" + steps + " welded=" + (v != null && IsWelded(v)) +
            " bodies=" + (v != null ? CountBodies(v) : -1) + "/" + expectedBodies +
            " servoRbs=" + (v != null ? CountServoRbs(v) : -1));
        Check(steps < maxSteps, label + " auto-weld timed out (expected " + expectedBodies + " bodies)");
    }

    private IEnumerator RunSafe(IEnumerator routine, string label)
    {
        Stack<IEnumerator> stack = new Stack<IEnumerator>();
        stack.Push(routine);
        while (stack.Count > 0)
        {
            IEnumerator top = stack.Peek();
            object current;
            bool moved;
            try
            {
                moved = top.MoveNext();
                current = moved ? top.Current : null;
            }
            catch (Exception ex)
            {
                Check(false, label + " threw " + ex.GetType().Name + ": " + ex.Message);
                Log("EXCEPTION in " + label + ": " + ex);
                yield break;
            }

            if (!moved)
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

    private IEnumerator Start()
    {
        if (!Environment.GetCommandLineArgs().Contains("-trueweld-robotics-lab"))
            yield break;
        running = true;
        DontDestroyOnLoad(gameObject);
        Application.logMessageReceived += OnLogMessage;
        inTestPhase = true;
        yield return new WaitForSecondsRealtime(2);

        try
        {
            yield return RunSafe(RunBody(), "RunBody");
        }
        finally
        {
            inTestPhase = false;
            Application.logMessageReceived -= OnLogMessage;
            Log("LOG_ERRORS=" + logErrors.Count);
            foreach (string err in logErrors.Take(20)) Log("LOG_ERR " + err);
            Log("FALLBACK_WARNINGS=" + fallbackWarnings.Count);
            Check(logErrors.Count == 0, "in-flight log errors: " + logErrors.Count);
            Check(fallbackWarnings.Count == 0, "inertia fallback warnings: " + fallbackWarnings.Count);
            Check(executedScenarios == 3, "executedScenarios=" + executedScenarios);
            Log("DONE failures=" + failures + " executedScenarios=" + executedScenarios);
            if (running) Application.Quit();
        }
    }

    private IEnumerator RunBody()
    {
        if (!ExpansionsLoader.IsExpansionInstalled("Serenity"))
        {
            Check(false, "Breaking Ground (Serenity) DLC is not installed!");
            yield break;
        }

        SetEnabledSetting(true);
        yield return LoadGeneratedSave();

        Vessel station = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "RoboticsLab Station");
        Vessel probe = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "RoboticsLab Probe");

        // === SCENARIO A: Robotic station multi-island weld + KAL-1000 ===
        executedScenarios++;
        Log("=== SCENARIO A: robotic_station_weld ===");
        yield return WaitForAutoWeld(station, 180, 6, "station");
        yield return WaitForAutoWeld(probe, 180, 1, "probe");

        int sBodies = CountBodies(station);
        int sServoRbs = CountServoRbs(station);
        int sColBad = CountColliderMismatches(station);
        int sTfBad = CountTransformMismatches(station);
        Part kalPart = station.parts.FirstOrDefault(p => p.partInfo != null && p.partInfo.name == "controller1000");
        Log("STATION_STATE parts=" + station.parts.Count + " bodies=" + sBodies + " servoRbs=" + sServoRbs +
            " colBad=" + sColBad + " tfBad=" + sTfBad + " kalRb=" + (kalPart != null ? (kalPart.rb != null).ToString() : "missing") +
            " localCoM=" + station.localCoM + " moi=" + station.MOI);
        Check(IsWelded(station), "station welded");
        Check(sBodies == 6 && sBodies < station.parts.Count, "station bodies=6 got " + sBodies);
        Check(sServoRbs == 3, "station servoRbs=3 got " + sServoRbs);
        Check(kalPart != null && kalPart.rb == null, "KAL-1000 welded into hull island");
        Check(sColBad == 0, "station colBad=0 got " + sColBad);
        Check(sTfBad == 0, "station tfBad=0 got " + sTfBad);
        Check(CountUncachedBodies(station) == 0, "station uncachedBodies=0");
        Check(IsFinite(station.localCoM) && IsFinite(station.MOI), "station finite CoM/MOI");

        // Verify mass (base bodies + servoRbs ~= logical mass + servo masses)
        double logicalMass = station.parts.Sum(p => (double)(p.mass + p.resourceMass));
        Check(Math.Abs(station.totalMass - logicalMass) < logicalMass * 0.15 + 0.05, "station totalMass reasonable: " + station.totalMass + " vs " + logicalMass);

        // === SCENARIO B: Dock welded probe onto robotic station (Issue #1 upgraded!) ===
        executedScenarios++;
        Log("=== SCENARIO B: dock_probe_to_robotic_station ===");
        Part stationPort = station.parts.Single(p => p.flightID == 60000101u);
        Part probePort = probe.parts.Single(p => p.flightID == 60000201u);
        ModuleDockingNode ds = stationPort.FindModuleImplementing<ModuleDockingNode>();
        ModuleDockingNode dp = probePort.FindModuleImplementing<ModuleDockingNode>();
        if (station.rootPart.rb != null) station.rootPart.rb.angularVelocity = Vector3.zero;
        if (probe.rootPart.rb != null) probe.rootPart.rb.angularVelocity = Vector3.zero;
        probe.SetRotation(Quaternion.FromToRotation(dp.nodeTransform.forward, -ds.nodeTransform.forward) * probe.transform.rotation);
        probe.Translate(ds.nodeTransform.position + ds.nodeTransform.forward * 0.55f - dp.nodeTransform.position);
        probe.ChangeWorldVelocity(station.rootPart.rb.velocity - probe.rootPart.rb.velocity - ds.nodeTransform.forward * 0.15f);
        Physics.SyncTransforms();
        FieldInfo physLessField = typeof(ModuleDockingNode).GetField("physicsLessMode", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo fsmField = typeof(ModuleDockingNode).GetField("fsm", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo checkContactMethod = typeof(ModuleDockingNode).GetMethod("CheckDockContact", BindingFlags.Instance | BindingFlags.NonPublic);
        for (int i = 0; i < 450 && probePort.vessel != stationPort.vessel; i++)
        {
            if (i == 0 || i % 75 == 0)
            {
                float gap = Vector3.Distance(ds.nodeTransform.position, dp.nodeTransform.position);
                float dot = Vector3.Dot(ds.nodeTransform.forward, -dp.nodeTransform.forward);
                bool sPhysLess = physLessField != null && (bool)physLessField.GetValue(ds);
                bool pPhysLess = physLessField != null && (bool)physLessField.GetValue(dp);
                KerbalFSM sFsm = fsmField != null ? fsmField.GetValue(ds) as KerbalFSM : null;
                KerbalFSM pFsm = fsmField != null ? fsmField.GetValue(dp) as KerbalFSM : null;
                string sTypes = ds.nodeTypes != null ? String.Join(",", ds.nodeTypes.ToArray()) : "null";
                string pTypes = dp.nodeTypes != null ? String.Join(",", dp.nodeTypes.ToArray()) : "null";
                object contactOk = checkContactMethod != null
                    ? checkContactMethod.Invoke(ds, new object[] { dp, ds.acquireRange, ds.acquireMinFwdDot, ds.acquireMinRollDot })
                    : "n/a";
                Log("DOCK_APPROACH i=" + i + " gap=" + gap.ToString("F3") + " dot=" + dot.ToString("F3") +
                    " ds=" + ds.state + "(pl=" + sPhysLess + ",fsm=" + (sFsm != null ? sFsm.currentStateName : "null") + ",t=[" + sTypes + "],ar=" + ds.acquireRange.ToString("F2") + ")" +
                    " dp=" + dp.state + "(pl=" + pPhysLess + ",fsm=" + (pFsm != null ? pFsm.currentStateName : "null") + ",t=[" + pTypes + "])" +
                    " contact=" + contactOk + " other=" + (ds.otherNode != null) + "/" + (dp.otherNode != null));
            }
            yield return Step;
        }
        Check(probePort.vessel == stationPort.vessel, "probe docked to robotic station");

        if (probePort.vessel == stationPort.vessel)
        {
            Vessel merged = stationPort.vessel;
            yield return WaitForAutoWeld(merged, 180, 6, "merged_robotic_station");
            Log("MERGED_STATE parts=" + merged.parts.Count + " welded=" + IsWelded(merged) +
                " bodies=" + CountBodies(merged) + " servoRbs=" + CountServoRbs(merged) +
                " colBad=" + CountColliderMismatches(merged));
            Check(IsWelded(merged), "merged robotic station stayed welded (no stock fallback!)");
            Check(CountBodies(merged) == 6, "merged bodies=6 (probe welded into hull island!) got " + CountBodies(merged));
            Check(CountColliderMismatches(merged) == 0, "merged colBad=0");

            // Undock and verify both halves re-weld cleanly
            ds.Undock();
            for (int i = 0; i < 15; i++) yield return Step;
            Check(probePort.vessel != stationPort.vessel, "probe undocked from robotic station");
            if (probePort.vessel != stationPort.vessel)
            {
                station = stationPort.vessel;
                probe = probePort.vessel;
                probe.Translate(ds.nodeTransform.position + ds.nodeTransform.forward * 5f - dp.nodeTransform.position);
                probe.ChangeWorldVelocity(station.rootPart.rb.velocity - probe.rootPart.rb.velocity);
                yield return WaitForAutoWeld(station, 180, 6, "post_undock_station");
                yield return WaitForAutoWeld(probe, 180, 1, "post_undock_probe");
                Check(IsWelded(station) && CountBodies(station) == 6, "post-undock station 6 bodies");
                Check(IsWelded(probe) && CountBodies(probe) == 1, "post-undock probe 1 body");
            }
        }

        // === SCENARIO C: Actuate hinge / piston / servo + lock/unlock cycles ===
        executedScenarios++;
        Log("=== SCENARIO C: servo_actuation_and_lock ===");
        ModuleRoboticServoHinge hinge = station.FindPartModulesImplementing<ModuleRoboticServoHinge>().FirstOrDefault();
        ModuleRoboticServoPiston piston = station.FindPartModulesImplementing<ModuleRoboticServoPiston>().FirstOrDefault();
        ModuleRoboticRotationServo roto = station.FindPartModulesImplementing<ModuleRoboticRotationServo>().FirstOrDefault();
        Part endEffector = station.parts.SingleOrDefault(p => p.flightID == 60000110u);
        Check(hinge != null && piston != null && roto != null && endEffector != null, "found all 3 servos + end effector");

        if (hinge != null && piston != null && roto != null && endEffector != null)
        {
            Transform rootT = station.rootPart.partTransform;
            Part armBeam = station.parts.SingleOrDefault(p => p.flightID == 60000106u);
            Vector3 effStartLocal = rootT.InverseTransformPoint(endEffector.partTransform.position);
            Quaternion hingeStartRelRot = armBeam != null
                ? Quaternion.Inverse(hinge.part.partTransform.rotation) * armBeam.partTransform.rotation
                : Quaternion.identity;
            float pistonStartDist = Vector3.Distance(piston.part.partTransform.position, roto.part.partTransform.position);
            Quaternion rotoStartRelRot = Quaternion.Inverse(roto.part.partTransform.rotation) * endEffector.partTransform.rotation;
            float hingeStart = hinge.currentAngle;
            float pistonStart = piston.currentExtension;
            float rotoStart = roto.currentAngle;

            hinge.DisengageServoLock();
            piston.DisengageServoLock();
            roto.DisengageServoLock();
            hinge.servoMotorIsEngaged = true;
            piston.servoMotorIsEngaged = true;
            roto.servoMotorIsEngaged = true;

            hinge.targetAngle = 45f;
            piston.targetExtension = 0.8f;
            MethodInfo updateTargetPos = typeof(ModuleRoboticServoPiston).GetMethod("UpdateTargetPosition", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(object) }, null);
            if (updateTargetPos != null) updateTargetPos.Invoke(piston, new object[] { null });
            roto.targetAngle = 60f;
            for (int i = 0; i < 200; i++) yield return Step;

            Vector3 effAfterLocal = rootT.InverseTransformPoint(endEffector.partTransform.position);
            float disp = Vector3.Distance(effStartLocal, effAfterLocal);
            float hingeGeomDeg = armBeam != null
                ? Quaternion.Angle(hingeStartRelRot, Quaternion.Inverse(hinge.part.partTransform.rotation) * armBeam.partTransform.rotation)
                : 0f;
            float pistonGeomDist = Math.Abs(Vector3.Distance(piston.part.partTransform.position, roto.part.partTransform.position) - pistonStartDist);
            float rotoGeomDeg = Quaternion.Angle(rotoStartRelRot, Quaternion.Inverse(roto.part.partTransform.rotation) * endEffector.partTransform.rotation);
            float hingeDelta = Math.Abs(hinge.currentAngle - hingeStart);
            float pistonDelta = Math.Abs(piston.currentExtension - pistonStart);
            float rotoDelta = Math.Abs(roto.currentAngle - rotoStart);
            Log("ACTUATE disp=" + disp.ToString("F3") + "m" +
                " geomHinge=" + hingeGeomDeg.ToString("F2") + "deg geomPiston=" + pistonGeomDist.ToString("F3") + "m geomRoto=" + rotoGeomDeg.ToString("F2") + "deg" +
                " uiHinge=" + hingeDelta.ToString("F2") + " uiPiston=" + pistonDelta.ToString("F3") + " uiRoto=" + rotoDelta.ToString("F2") +
                " localCoM=" + station.localCoM + " moi=" + station.MOI);
            Check(disp > 0.1f, "end effector displaced > 0.1m (" + disp + ")");
            Check(hingeGeomDeg > 5f || pistonGeomDist > 0.05f || rotoGeomDeg > 5f ||
                  hingeDelta > 5f || pistonDelta > 0.05f || rotoDelta > 5f, "servos actuated");
            Check(IsFinite(station.localCoM) && IsFinite(station.MOI), "post-actuate finite CoM/MOI");

            // Lock/unlock cycle
            hinge.EngageServoLock();
            piston.EngageServoLock();
            roto.EngageServoLock();
            for (int i = 0; i < 40; i++) yield return Step;
            hinge.DisengageServoLock();
            piston.DisengageServoLock();
            roto.DisengageServoLock();
            for (int i = 0; i < 40; i++) yield return Step;

            Check(IsWelded(station) && CountBodies(station) == 6 && CountServoRbs(station) == 3, "post-lock-cycle invariant");
            Check(CountColliderMismatches(station) == 0, "post-lock-cycle colBad=0");
            Check(IsFinite(station.localCoM) && IsFinite(station.MOI), "post-lock-cycle finite CoM/MOI");
        }
    }
}
