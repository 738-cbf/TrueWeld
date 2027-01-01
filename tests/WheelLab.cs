using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using ModuleWheels;
using UnityEngine;

// Opt-in KSP 1.12.5 integration test for multi-island wheel & landing gear welding.
// Exclude from distribution builds. Launch with: KSP_x64.exe -trueweld-wheel-lab
[KSPAddon(KSPAddon.Startup.MainMenu, true)]
public class WheelLab : MonoBehaviour
{
    private const string Folder = "TrueWeldWheelLab";
    private const double RunwayLat = -0.0485981;
    private const double RunwayLon = -74.7244729;
    private const double RunwayAlt = 71.0;

    private static readonly WaitForFixedUpdate Step = new WaitForFixedUpdate();

    private int failures;
    private int executedScenarios;
    private bool inTestPhase;
    private bool running;
    private float cmdThrottle;
    private float cmdSteer;
    private readonly List<string> logErrors = new List<string>();
    private readonly List<string> fallbackWarnings = new List<string>();

    private static Assembly ModAssembly
    {
        get { return typeof(RuntimeWeldPrototype.RuntimeWeldController).Assembly; }
    }

    private static void Log(string msg)
    {
        Debug.Log("[WheelLab] " + msg);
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

    private static int CountAttachJoints(Vessel v)
    {
        return v.parts.Count(p => p.attachJoint != null);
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
        int attachMode, string srfN, string attN, float mass)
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
        if (!String.IsNullOrEmpty(attN))
        {
            p.AddValue("attN", attN);
            int comma = attN.IndexOf(',');
            if (comma > 0) usedAttNodes.Add(attN.Substring(0, comma).Trim());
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

    private static ConfigNode CreateVesselNode(string name, string type, double lat, double lon, double alt, Quaternion rot, List<ConfigNode> parts)
    {
        ConfigNode v = new ConfigNode("VESSEL");
        v.AddValue("pid", Guid.NewGuid().ToString("N"));
        v.AddValue("persistentId", (uint)UnityEngine.Random.Range(100000, 99999999));
        v.AddValue("name", name);
        v.AddValue("type", type);
        v.AddValue("sit", "LANDED");
        v.AddValue("landed", "True");
        v.AddValue("skipGroundPositioning", "False");
        v.AddValue("vesselSpawning", "True");
        v.AddValue("launchedFrom", "Runway");
        v.AddValue("landedAt", "Runway");
        v.AddValue("displaylandedAt", "Runway");
        v.AddValue("splashed", "False");
        v.AddValue("met", 0);
        v.AddValue("lct", 0);
        v.AddValue("lastUT", 0);
        v.AddValue("distanceTraveled", 0);
        v.AddValue("root", 0);
        v.AddValue("lat", lat.ToString("R", CultureInfo.InvariantCulture));
        v.AddValue("lon", lon.ToString("R", CultureInfo.InvariantCulture));
        v.AddValue("alt", alt.ToString("R", CultureInfo.InvariantCulture));
        v.AddValue("hgt", 0.5);
        v.AddValue("nrm", "0,1,0");
        v.AddValue("rot", rot.x.ToString("R", CultureInfo.InvariantCulture) + "," +
                          rot.y.ToString("R", CultureInfo.InvariantCulture) + "," +
                          rot.z.ToString("R", CultureInfo.InvariantCulture) + "," +
                          rot.w.ToString("R", CultureInfo.InvariantCulture));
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
        orbit.AddValue("SMA", 0);
        orbit.AddValue("ECC", 1);
        orbit.AddValue("INC", 0);
        orbit.AddValue("LPE", 0);
        orbit.AddValue("LAN", 0);
        orbit.AddValue("MNA", 0);
        orbit.AddValue("EPH", 0);
        orbit.AddValue("REF", 1);
        for (int i = 0; i < parts.Count; i++) v.AddNode(parts[i]);
        v.AddNode("ACTIONGROUPS");
        v.AddNode("DISCOVERY").AddValue("state", -1);
        v.AddNode("FLIGHTPLAN");
        v.AddNode("CTRLSTATE");
        v.AddNode("VESSELMODULES");
        return v;
    }

    private static List<ConfigNode> BuildRoverParts(uint idBase)
    {
        // 12 parts: 8 chassis parts welded to 1 island + 4 roverWheel1 leaf islands = 5 bodies / 4 attach joints
        List<ConfigNode> list = new List<ConfigNode>();
        ConfigNode root = CreatePartNode("probeCoreOcto2.v2", idBase + 0, 0, Vector3.zero, Quaternion.identity, 0, null, "bottom," + 1, 0.04f);
        AddElectricCharge(root, 100, 100);
        list.Add(root);

        // Panel spine attached below probe core
        ConfigNode panel = CreatePartNode("structuralPanel1", idBase + 1, 0, new Vector3(0f, -0.09f, 0f), Quaternion.identity, 0, null, "top,0", 0.075f);
        list.Add(panel);

        // Two radial panels extending forward/back for stable 2m wheelbase (vessel-root space!)
        ConfigNode fwdPanel = CreatePartNode("structuralPanel1", idBase + 2, 1, new Vector3(0f, -0.09f, 1.0f), Quaternion.identity, 1, "srfAttach,1", null, 0.075f);
        ConfigNode aftPanel = CreatePartNode("structuralPanel1", idBase + 3, 1, new Vector3(0f, -0.09f, -1.0f), Quaternion.identity, 1, "srfAttach,1", null, 0.075f);
        list.Add(fwdPanel);
        list.Add(aftPanel);

        // Batteries (massive EC reserve so motor drive never drains out)
        ConfigNode bat1 = CreatePartNode("batteryPack", idBase + 4, 2, new Vector3(0f, 0.01f, 1.0f), Quaternion.identity, 1, "srfAttach,2", null, 0.005f);
        AddElectricCharge(bat1, 2000, 2000);
        ConfigNode bat2 = CreatePartNode("batteryPack", idBase + 5, 3, new Vector3(0f, 0.01f, -1.0f), Quaternion.identity, 1, "srfAttach,3", null, 0.005f);
        AddElectricCharge(bat2, 2000, 2000);
        list.Add(bat1);
        list.Add(bat2);

        // Two non-wheel chassis structural parts
        ConfigNode nose = CreatePartNode("batteryPack", idBase + 6, 2, new Vector3(0f, -0.09f, 1.45f), Quaternion.identity, 1, "srfAttach,2", null, 0.005f);
        AddElectricCharge(nose, 500, 500);
        ConfigNode tail = CreatePartNode("batteryPack", idBase + 7, 3, new Vector3(0f, -0.09f, -1.45f), Quaternion.identity, 1, "srfAttach,3", null, 0.005f);
        AddElectricCharge(tail, 500, 500);
        list.Add(nose);
        list.Add(tail);

        // 4 roverWheel1 attached symmetrically to fwdPanel (2, z=+1) and aftPanel (3, z=-1)
        // Left wheels use identity (+X faces inward), right wheels rotate 180 deg around Y (-X faces inward).
        // Positions are in vessel-root space so front/rear axles are 2.0m apart!
        Quaternion leftRot = Quaternion.identity;
        Quaternion rightRot = Quaternion.Euler(0f, 180f, 0f);
        list.Add(CreatePartNode("roverWheel1", idBase + 8, 2, new Vector3(-0.81f, -0.41f, 1.0f), leftRot, 1, "srfAttach,2", null, 0.075f));
        list.Add(CreatePartNode("roverWheel1", idBase + 9, 2, new Vector3(0.81f, -0.41f, 1.0f), rightRot, 1, "srfAttach,2", null, 0.075f));
        list.Add(CreatePartNode("roverWheel1", idBase + 10, 3, new Vector3(-0.81f, -0.41f, -1.0f), leftRot, 1, "srfAttach,3", null, 0.075f));
        list.Add(CreatePartNode("roverWheel1", idBase + 11, 3, new Vector3(0.81f, -0.41f, -1.0f), rightRot, 1, "srfAttach,3", null, 0.075f));

        return list;
    }

    private static List<ConfigNode> BuildGearLanderParts(uint idBase)
    {
        // 10 parts: 6 body parts welded to 1 island + 4 GearSmall leaf islands = 5 bodies / 4 attach joints
        List<ConfigNode> list = new List<ConfigNode>();
        ConfigNode pod = CreatePartNode("mk1pod.v2", idBase + 0, 0, Vector3.zero, Quaternion.identity, 0, null, "bottom,1", 0.8f);
        AddElectricCharge(pod, 200, 200);
        list.Add(pod);

        ConfigNode panel = CreatePartNode("structuralPanel1", idBase + 1, 0, new Vector3(0f, -0.43f, 0f), Quaternion.identity, 0, null, "top,0", 0.075f);
        list.Add(panel);

        ConfigNode bat1 = CreatePartNode("batteryPack", idBase + 2, 0, new Vector3(0.45f, 0f, 0f), Quaternion.identity, 1, "srfAttach,0", null, 0.005f);
        AddElectricCharge(bat1, 500, 500);
        ConfigNode bat2 = CreatePartNode("batteryPack", idBase + 3, 0, new Vector3(-0.45f, 0f, 0f), Quaternion.identity, 1, "srfAttach,0", null, 0.005f);
        AddElectricCharge(bat2, 500, 500);
        ConfigNode p2 = CreatePartNode("structuralPanel1", idBase + 4, 1, new Vector3(0.6f, -0.43f, 0f), Quaternion.identity, 1, "srfAttach,1", null, 0.075f);
        ConfigNode p3 = CreatePartNode("structuralPanel1", idBase + 5, 1, new Vector3(-0.6f, -0.43f, 0f), Quaternion.identity, 1, "srfAttach,1", null, 0.075f);
        list.Add(bat1);
        list.Add(bat2);
        list.Add(p2);
        list.Add(p3);

        // 4 retractable landing gear (GearSmall) facing downward under the panels (vessel-root space!)
        list.Add(CreatePartNode("GearSmall", idBase + 6, 4, new Vector3(0.9f, -0.47f, 0.35f), Quaternion.identity, 1, "srfAttach,4", null, 0.04f));
        list.Add(CreatePartNode("GearSmall", idBase + 7, 4, new Vector3(0.9f, -0.47f, -0.35f), Quaternion.identity, 1, "srfAttach,4", null, 0.04f));
        list.Add(CreatePartNode("GearSmall", idBase + 8, 5, new Vector3(-0.9f, -0.47f, 0.35f), Quaternion.identity, 1, "srfAttach,5", null, 0.04f));
        list.Add(CreatePartNode("GearSmall", idBase + 9, 5, new Vector3(-0.9f, -0.47f, -0.35f), Quaternion.identity, 1, "srfAttach,5", null, 0.04f));

        return list;
    }

    private void DriveFBW(FlightCtrlState state)
    {
        state.wheelThrottle = cmdThrottle;
        state.wheelSteer = cmdSteer;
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
        game.AddValue("Title", "TrueWeldWheelLab");
        game.AddValue("Description", "Disposable automated wheel test save");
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
        flightParams.AddValue("CanLeaveToSpaceCenter", "True");
        flightParams.AddValue("CanLeaveToTrackingStation", "True");

        ConfigNode flightState = game.AddNode("FLIGHTSTATE");
        flightState.AddValue("version", ver);
        flightState.AddValue("UT", 100);
        flightState.AddValue("activeVessel", 0);

        // Place rover at Runway center, lander 25m offset east along Runway
        flightState.AddNode(CreateVesselNode("WheelLab Rover", "Rover", RunwayLat, RunwayLon, RunwayAlt, Quaternion.Euler(0f, 90f, 0f), BuildRoverParts(50000100u)));
        flightState.AddNode(CreateVesselNode("WheelLab GearLander", "Lander", RunwayLat, RunwayLon + 0.00045, RunwayAlt, Quaternion.identity, BuildGearLanderParts(50000200u)));

        game.AddNode("ROSTER");
        game.AddNode("MESSAGESYSTEM");

        string savePath = Path.Combine(saveDir, "persistent.sfs");
        ConfigNode fileRoot = new ConfigNode();
        fileRoot.AddNode(game);
        fileRoot.Save(savePath);

        HighLogic.SaveFolder = Folder;
        Game loaded = GamePersistence.LoadGame("persistent", Folder, true, false);
        if (loaded == null) throw new Exception("Failed to load generated WheelLab save");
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
                throw new TimeoutException("Timed out waiting for WheelLab FlightGlobals.ready / unpacked vessel.");
            }
            yield return null;
        }
        for (int i = 0; i < 30; i++) yield return Step;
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
            " attachJ=" + (v != null ? CountAttachJoints(v) : -1));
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
        if (!Environment.GetCommandLineArgs().Contains("-trueweld-wheel-lab"))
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
            Check(executedScenarios == 2, "executedScenarios=" + executedScenarios);
            Log("DONE failures=" + failures + " executedScenarios=" + executedScenarios);
            if (running) Application.Quit();
        }
    }

    private IEnumerator RunBody()
    {
        SetEnabledSetting(true);
        yield return LoadGeneratedSave();

        // === SCENARIO 1: Stock Rover (4x roverWheel1) ===
        executedScenarios++;
        Log("=== SCENARIO 1: stock_rover ===");
        Vessel rover = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "WheelLab Rover");
        FlightGlobals.SetActiveVessel(rover);
        for (int i = 0; i < 40; i++) yield return Step;

        yield return WaitForAutoWeld(rover, 180, 5, "rover");
        int rParts = rover.parts.Count;
        int rBodies = CountBodies(rover);
        int rAttach = CountAttachJoints(rover);
        int rUncached = CountUncachedBodies(rover);
        int rTfBad = CountTransformMismatches(rover);
        int rColBad = CountColliderMismatches(rover);
        Log("ROVER_STATE parts=" + rParts + " bodies=" + rBodies + " attachJ=" + rAttach +
            " uncached=" + rUncached + " tfBad=" + rTfBad + " colBad=" + rColBad +
            " localCoM=" + rover.localCoM + " moi=" + rover.MOI);
        Check(IsWelded(rover), "rover is welded");
        Check(rBodies == 5, "rover bodies=5 got " + rBodies);
        Check(rBodies < rParts, "rover reduced body count");
        Check(rAttach == 4, "rover attachJoints=4 got " + rAttach);
        Check(rUncached == 0, "rover uncachedBodies=0 got " + rUncached);
        Check(rTfBad == 0, "rover tfBad=0 got " + rTfBad);
        Check(rColBad == 0, "rover colBad=0 got " + rColBad);
        Check(IsFinite(rover.localCoM) && IsFinite(rover.MOI), "rover finite CoM/MOI");

        // Wait for settlement, then orient rover strictly upright to Kerbin's
        // local Runway surface normal (CreateVesselNode rot is planetarium space,
        // so Euler(0,90,0) at Kerbin's equator is sideways!).
        Vector3 surfUp = (rover.GetWorldPos3D() - rover.mainBody.position).normalized;
        Vector3 east = Vector3.Cross(rover.mainBody.transform.up, surfUp).normalized;
        if (east.sqrMagnitude < 0.01f) east = Vector3.ProjectOnPlane(Vector3.right, surfUp).normalized;
        if (Vector3.Dot(rover.ReferenceTransform.up, surfUp) < 0.98f)
        {
            rover.SetRotation(Quaternion.LookRotation(east, surfUp));
            rover.Translate(surfUp * 1.0f);
            Physics.SyncTransforms();
            for (int i = 0; i < 90; i++) yield return Step;
        }

        // Release brakes and drive forward
        rover.ActionGroups.SetGroup(KSPActionGroup.Brakes, false);
        List<ModuleWheelBase> wheelBases = rover.FindPartModulesImplementing<ModuleWheelBase>();
        List<ModuleWheelMotor> wheelMotors = rover.FindPartModulesImplementing<ModuleWheelMotor>();
        int groundedAtStart = wheelBases.Count(w => w.isGrounded);
        int motorsEnabled = wheelMotors.Count(m => m.motorEnabled);
        Vector3 startPos = rover.GetWorldPos3D();
        Vector3 upVec = (rover.GetWorldPos3D() - rover.mainBody.position).normalized;
        Vector3 startFwd = Vector3.ProjectOnPlane(rover.ReferenceTransform.forward, upVec).normalized;
        if (startFwd.sqrMagnitude < 0.01f)
            startFwd = Vector3.ProjectOnPlane(rover.transform.forward, upVec).normalized;
        Log("ROVER_WHEELS count=" + wheelBases.Count + " grounded=" + groundedAtStart +
            " motorsEnabled=" + motorsEnabled +
            " upDot=" + Vector3.Dot(rover.ReferenceTransform.up, upVec).ToString("F3"));
        float maxFwdSpeed = 0f;
        float maxReverseSpeed = 0f;
        float maxSteerAngle = 0f;

        rover.OnFlyByWire += DriveFBW;
        try
        {
            // Forward drive
            cmdThrottle = 0.8f;
            cmdSteer = 0f;
            float maxDriveOut = 0f;
            for (int i = 0; i < 160; i++)
            {
                yield return Step;
                upVec = (rover.GetWorldPos3D() - rover.mainBody.position).normalized;
                Vector3 fwd = Vector3.ProjectOnPlane(rover.ReferenceTransform.forward, upVec).normalized;
                if (fwd.sqrMagnitude < 0.01f) fwd = startFwd;
                float spd = Vector3.Dot(rover.srf_velocity, fwd);
                if (spd > maxFwdSpeed) maxFwdSpeed = spd;
                for (int m = 0; m < wheelMotors.Count; m++)
                    if (Math.Abs(wheelMotors[m].driveOutput) > maxDriveOut) maxDriveOut = Math.Abs(wheelMotors[m].driveOutput);
            }
            float fwdDisp = Vector3.Distance(startPos, rover.GetWorldPos3D());
            int groundedAfterFwd = wheelBases.Count(w => w.isGrounded);
            Log("ROVER_FWD maxFwdSpeed=" + maxFwdSpeed.ToString("F3") + " disp=" + fwdDisp.ToString("F3") +
                " grounded=" + groundedAfterFwd + " maxDriveOut=" + maxDriveOut.ToString("F3") +
                " srfSpeed=" + rover.srfSpeed.ToString("F3"));
            Check((maxFwdSpeed > 0.3f || rover.srfSpeed > 0.3) && fwdDisp > 0.5f, "rover forward drive moved");

            // Steering check while moving
            Vector3 preSteerFwd = Vector3.ProjectOnPlane(rover.ReferenceTransform.forward, upVec).normalized;
            cmdThrottle = 0.5f;
            cmdSteer = 0.9f;
            for (int i = 0; i < 120; i++)
            {
                yield return Step;
                upVec = (rover.GetWorldPos3D() - rover.mainBody.position).normalized;
                Vector3 curFwd = Vector3.ProjectOnPlane(rover.ReferenceTransform.forward, upVec).normalized;
                float ang = Vector3.Angle(preSteerFwd, curFwd);
                if (ang > maxSteerAngle) maxSteerAngle = ang;
            }
            Log("ROVER_STEER maxAngle=" + maxSteerAngle.ToString("F2"));
            Check(maxSteerAngle > 2.0f, "rover steering turned vessel");

            // Brakes check
            double preBrakeSpeed = rover.srfSpeed;
            cmdThrottle = 0f;
            cmdSteer = 0f;
            rover.ActionGroups.SetGroup(KSPActionGroup.Brakes, true);
            for (int i = 0; i < 180; i++) yield return Step;
            double postBrakeSpeed = rover.srfSpeed;
            Log("ROVER_BRAKE pre=" + preBrakeSpeed.ToString("F3") + " post=" + postBrakeSpeed.ToString("F3"));
            Check(postBrakeSpeed < preBrakeSpeed || postBrakeSpeed < 0.5, "rover brakes decelerated");

            // Reverse drive check
            rover.ActionGroups.SetGroup(KSPActionGroup.Brakes, false);
            cmdThrottle = -0.8f;
            cmdSteer = 0f;
            for (int i = 0; i < 180; i++)
            {
                yield return Step;
                upVec = (rover.GetWorldPos3D() - rover.mainBody.position).normalized;
                Vector3 fwd = Vector3.ProjectOnPlane(rover.ReferenceTransform.forward, upVec).normalized;
                if (fwd.sqrMagnitude < 0.01f) fwd = startFwd;
                float revSpd = -Vector3.Dot(rover.srf_velocity, fwd);
                if (revSpd > maxReverseSpeed) maxReverseSpeed = revSpd;
            }
            Log("ROVER_REV maxReverseSpeed=" + maxReverseSpeed.ToString("F3"));
            Check(maxReverseSpeed > 0.1f, "rover reverse drive moved");
        }
        finally
        {
            cmdThrottle = 0f;
            cmdSteer = 0f;
            rover.OnFlyByWire -= DriveFBW;
            rover.ActionGroups.SetGroup(KSPActionGroup.Brakes, true);
        }

        Check(IsFinite(rover.GetWorldPos3D()) && IsFinite(rover.rootPart.rb.velocity), "rover post-drive finite");
        Check(rover.parts.Count == rParts, "rover survived intact without losing parts");

        // === SCENARIO 2: Retractable Landing Gear Lander (4x GearSmall) ===
        executedScenarios++;
        Log("=== SCENARIO 2: retractable_gear ===");
        Vessel lander = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "WheelLab GearLander");
        FlightGlobals.SetActiveVessel(lander);
        for (int i = 0; i < 40; i++) yield return Step;

        yield return WaitForAutoWeld(lander, 180, 5, "lander");
        int lParts = lander.parts.Count;
        int lBodies = CountBodies(lander);
        int lAttach = CountAttachJoints(lander);
        int lColBad = CountColliderMismatches(lander);
        Log("LANDER_STATE parts=" + lParts + " bodies=" + lBodies + " attachJ=" + lAttach +
            " colBad=" + lColBad + " localCoM=" + lander.localCoM + " moi=" + lander.MOI);
        Check(IsWelded(lander), "lander is welded");
        Check(lBodies == 5 && lBodies < lParts, "lander bodies=5 got " + lBodies);
        Check(lAttach == 4, "lander attachJoints=4 got " + lAttach);
        Check(lColBad == 0, "lander colBad=0 got " + lColBad);
        Check(IsFinite(lander.localCoM) && IsFinite(lander.MOI), "lander finite CoM/MOI");

        // Settle lander strictly upright on its 4 GearSmall legs before cycling gear
        Vector3 lUp = (lander.GetWorldPos3D() - lander.mainBody.position).normalized;
        Vector3 lEast = Vector3.Cross(lander.mainBody.transform.up, lUp).normalized;
        if (lEast.sqrMagnitude < 0.01f) lEast = Vector3.ProjectOnPlane(Vector3.right, lUp).normalized;
        if (Vector3.Dot(lander.ReferenceTransform.up, lUp) < 0.98f)
        {
            lander.SetRotation(Quaternion.LookRotation(lEast, lUp));
            lander.Translate(lUp * 1.0f);
            Physics.SyncTransforms();
            for (int i = 0; i < 60; i++) yield return Step;
        }

        // Retract & deploy landing gear directly via ActionToggle so
        // initial Gear action group state cannot swallow the first toggle.
        List<ModuleWheelDeployment> gears = lander.FindPartModulesImplementing<ModuleWheelDeployment>();
        Check(gears.Count == 4, "lander found 4 ModuleWheelDeployment got " + gears.Count);
        float initialPos = gears.Count > 0 ? gears[0].position : -1f;
        for (int g = 0; g < gears.Count; g++) gears[g].ActionToggle(new KSPActionParam(KSPActionGroup.Gear, KSPActionType.Deactivate));
        for (int i = 0; i < 120; i++) yield return Step;
        float midPos = gears.Count > 0 ? gears[0].position : -1f;
        for (int g = 0; g < gears.Count; g++) gears[g].ActionToggle(new KSPActionParam(KSPActionGroup.Gear, KSPActionType.Activate));
        for (int i = 0; i < 120; i++) yield return Step;
        float finalPos = gears.Count > 0 ? gears[0].position : -1f;
        Log("GEAR_CYCLE initial=" + initialPos.ToString("F3") + " mid=" + midPos.ToString("F3") + " final=" + finalPos.ToString("F3"));
        Check(Math.Abs(midPos - initialPos) > 0.05f, "gear retracted/moved on toggle");
        Check(lander.parts.Count == lParts && IsFinite(lander.GetWorldPos3D()), "lander survived gear cycle");
        Check(CountColliderMismatches(lander) == 0, "lander colBad=0 after gear cycle");
    }
}
