using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using UnityEngine;

// Opt-in automated LunaMultiplayer (0.29.x) + TrueWeld integration test harness.
// NEVER include in the release distribution DLL.
//
// Launch arguments:
//   -trueweld-mp-lab                 Enable this harness.
//   -trueweld-lmp-host <host>        LMP server host/IP (default: 127.0.0.1).
//   -trueweld-lmp-port <port>        LMP server UDP port (default: 8800).
//   -trueweld-lmp-user <name>        Username, max 15 chars (default: TWLab<xxxx>).
//   -trueweld-lmp-password <pw>      Optional server password (default: empty).
//   -trueweld-mp-role <role>         primary (default) or secondary.
//   -trueweld-mp-dock                In secondary mode, also attempt docking with primary vessel.
[KSPAddon(KSPAddon.Startup.MainMenu, true)]
public class MultiplayerLab : MonoBehaviour
{
    private static readonly WaitForFixedUpdate Step = new WaitForFixedUpdate();

    private string lmpHost = "127.0.0.1";
    private int lmpPort = 8800;
    private string lmpUser;
    private string lmpPassword = String.Empty;
    private string mpRole = "primary";
    private bool attemptDock;

    private int failures;
    private int executedChecks;
    private bool inTestPhase;
    private readonly List<string> logErrors = new List<string>();
    private readonly List<string> fallbackWarnings = new List<string>();

    // Reflected TrueWeld handles
    private static Assembly ModAssembly
    {
        get { return typeof(RuntimeWeldPrototype.RuntimeWeldController).Assembly; }
    }

    // Reflected LMP handles (pure reflection, no hard LmpClient.dll ref required)
    private Assembly lmpAsm;
    private Type mainSystemType;
    private Type settingsSystemType;
    private Type networkConnectionType;
    private Type vesselProtoSystemType;
    private Type ownVesselReloaderType;
    private Type warpSystemType;
    private Type safetyBubbleSystemType;
    private Type lockSystemType;

    private static void Log(string msg)
    {
        Debug.Log("[MultiplayerLab] " + msg);
    }

    private void Check(bool ok, string msg)
    {
        executedChecks++;
        if (ok)
        {
            Log("PASS " + msg);
            return;
        }

        failures++;
        Log("FAIL " + msg);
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

    private void ParseArgs()
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (String.Equals(a, "-trueweld-lmp-host", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                lmpHost = args[++i];
            }
            else if (String.Equals(a, "-trueweld-lmp-port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                int p;
                if (int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out p) && p > 0 && p <= 65535)
                {
                    lmpPort = p;
                }
            }
            else if (String.Equals(a, "-trueweld-lmp-user", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                lmpUser = args[++i];
            }
            else if (String.Equals(a, "-trueweld-lmp-password", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                lmpPassword = args[++i];
            }
            else if (String.Equals(a, "-trueweld-mp-role", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                mpRole = args[++i].ToLowerInvariant();
            }
            else if (String.Equals(a, "-trueweld-mp-dock", StringComparison.OrdinalIgnoreCase))
            {
                attemptDock = true;
            }
        }

        if (String.IsNullOrEmpty(lmpUser))
        {
            string suffix = Guid.NewGuid().ToString("N").Substring(0, 4);
            lmpUser = "TWLab" + suffix;
        }

        if (lmpUser.Length > 15)
        {
            lmpUser = lmpUser.Substring(0, 15);
        }
    }

    private bool ResolveLmpTypes()
    {
        lmpAsm = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => String.Equals(a.GetName().Name, "LmpClient", StringComparison.OrdinalIgnoreCase));
        if (lmpAsm == null)
        {
            return false;
        }

        mainSystemType = lmpAsm.GetType("LmpClient.MainSystem", false);
        settingsSystemType = lmpAsm.GetType("LmpClient.Systems.SettingsSys.SettingsSystem", false);
        networkConnectionType = lmpAsm.GetType("LmpClient.Network.NetworkConnection", false);
        vesselProtoSystemType = lmpAsm.GetType("LmpClient.Systems.VesselProtoSys.VesselProtoSystem", false);
        ownVesselReloaderType = lmpAsm.GetType("LmpClient.VesselUtilities.OwnVesselReloader", false);
        warpSystemType = lmpAsm.GetType("LmpClient.Systems.Warp.WarpSystem", false);
        safetyBubbleSystemType = lmpAsm.GetType("LmpClient.Systems.SafetyBubble.SafetyBubbleSystem", false);
        lockSystemType = lmpAsm.GetType("LmpClient.Systems.Lock.LockSystem", false);

        return mainSystemType != null && settingsSystemType != null && networkConnectionType != null;
    }

    private static object GetSingleton(Type systemType)
    {
        Type cursor = systemType;
        while (cursor != null)
        {
            PropertyInfo p = cursor.GetProperty("Singleton", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
            if (p != null)
            {
                return p.GetValue(null, null);
            }

            cursor = cursor.BaseType;
        }

        return null;
    }

    private int GetNetworkState()
    {
        PropertyInfo prop = mainSystemType.GetProperty("NetworkState", BindingFlags.Public | BindingFlags.Static);
        object val = prop != null ? prop.GetValue(null, null) : null;
        return val != null ? Convert.ToInt32(val) : -1;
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

    private static bool CompatIsLoaded()
    {
        Type t = ModAssembly.GetType("RuntimeWeldPrototype.MultiplayerCompat");
        return (bool)t.GetProperty("IsLoaded", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).GetValue(null, null);
    }

    private static bool CompatIsConnected()
    {
        Type t = ModAssembly.GetType("RuntimeWeldPrototype.MultiplayerCompat");
        return (bool)t.GetProperty("IsConnected", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).GetValue(null, null);
    }

    private static bool CompatIsVesselRemote(Vessel v)
    {
        Type t = ModAssembly.GetType("RuntimeWeldPrototype.MultiplayerCompat");
        MethodInfo m = t.GetMethod("IsVesselRemote", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(Vessel) }, null);
        return (bool)m.Invoke(null, new object[] { v });
    }

    private static bool CompatIsInSafetyBubble(Vessel v)
    {
        Type t = ModAssembly.GetType("RuntimeWeldPrototype.MultiplayerCompat");
        MethodInfo m = t.GetMethod("IsInSafetyBubble", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(Vessel) }, null);
        return (bool)m.Invoke(null, new object[] { v });
    }

    private static bool CompatShouldSkipWeld(Vessel v, out string reason)
    {
        Type t = ModAssembly.GetType("RuntimeWeldPrototype.MultiplayerCompat");
        MethodInfo m = t.GetMethod("ShouldSkipWeld", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        object[] args = { v, null };
        bool skip = (bool)m.Invoke(null, args);
        reason = args[1] as string;
        return skip;
    }

    private static string CompatGetLockSummary(Guid id)
    {
        Type t = ModAssembly.GetType("RuntimeWeldPrototype.MultiplayerCompat");
        MethodInfo m = t.GetMethod("GetLockSummary", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return (string)m.Invoke(null, new object[] { id });
    }

    private static int CountBodies(Vessel v)
    {
        return v.parts.Sum(p => p.GetComponents<Rigidbody>().Length);
    }

    private static int CountAttachJoints(Vessel v)
    {
        return v.parts.Count(p => p.attachJoint != null);
    }

    private static int CountUnityJoints(Vessel v)
    {
        HashSet<int> ids = new HashSet<int>();
        for (int i = 0; i < v.parts.Count; i++)
        {
            Joint[] joints = v.parts[i].GetComponentsInChildren<Joint>(true);
            for (int j = 0; j < joints.Length; j++)
            {
                if (joints[j] != null)
                {
                    ids.Add(joints[j].GetInstanceID());
                }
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
        if (v.rootPart == null || v.rootPart.rb == null)
        {
            return -1;
        }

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
            m += pm;
            x += lc.x * pm;
            y += lc.y * pm;
            z += lc.z * pm;
        }

        return m > 0 ? new Vector3((float)(x / m), (float)(y / m), (float)(z / m)) : Vector3.zero;
    }

    private static bool IsFinite(Vector3 v)
    {
        return !float.IsNaN(v.x) && !float.IsInfinity(v.x) &&
               !float.IsNaN(v.y) && !float.IsInfinity(v.y) &&
               !float.IsNaN(v.z) && !float.IsInfinity(v.z);
    }

    private static bool IsFinite(Vector3d v)
    {
        return !double.IsNaN(v.x) && !double.IsInfinity(v.x) &&
               !double.IsNaN(v.y) && !double.IsInfinity(v.y) &&
               !double.IsNaN(v.z) && !double.IsInfinity(v.z);
    }

    private void AssertWeldedInvariant(Vessel v, string label)
    {
        int bodies = CountBodies(v);
        int attachJ = CountAttachJoints(v);
        int unityJ = CountUnityJoints(v);
        int tfBad = CountTransformMismatches(v);
        int colBad = CountColliderMismatches(v);
        double logMass = LogicalMass(v);
        double rbMass = v.rootPart != null && v.rootPart.rb != null ? v.rootPart.rb.mass : 0.0;
        float comErr = v.rootPart != null && v.rootPart.rb != null
            ? Vector3.Distance(v.rootPart.rb.centerOfMass, WeightedLocalCoM(v))
            : 999f;
        bool finite = v.rootPart != null && v.rootPart.rb != null &&
                      IsFinite(v.GetWorldPos3D()) &&
                      IsFinite(v.rootPart.rb.velocity) &&
                      IsFinite(v.rootPart.rb.angularVelocity) &&
                      IsFinite(v.MOI);

        bool ok = IsWelded(v) && bodies == 1 && attachJ == 0 && unityJ == 0 &&
                  tfBad == 0 && colBad == 0 && finite &&
                  Math.Abs(rbMass - logMass) <= Math.Max(0.001, 0.001 * logMass) &&
                  comErr <= 0.005f;
        Log("WELDED_CHECK " + label + " ok=" + ok + " parts=" + v.parts.Count +
            " bodies=" + bodies + " attachJ=" + attachJ + " unityJ=" + unityJ +
            " tfBad=" + tfBad + " colBad=" + colBad + " finite=" + finite +
            " mass=" + rbMass.ToString("F4", CultureInfo.InvariantCulture) + "/" +
            logMass.ToString("F4", CultureInfo.InvariantCulture) +
            " comErr=" + comErr.ToString("F5", CultureInfo.InvariantCulture));
        Check(ok, label + " welded invariant");
    }

    private IEnumerator WaitForAutoWeld(Vessel v, int maxSteps, string label)
    {
        int steps = 0;
        while (steps < maxSteps)
        {
            if (v != null && !v.packed && IsWelded(v) && CountBodies(v) == 1 && CountUnityJoints(v) == 0)
            {
                break;
            }

            yield return Step;
            steps++;
        }

        Log("WAIT_WELD " + label + " steps=" + steps + " welded=" + (v != null && IsWelded(v)) +
            " bodies=" + (v != null ? CountBodies(v) : -1));
        Check(steps < maxSteps, label + " auto-weld completed within " + maxSteps + " fixed steps");
    }

    private IEnumerator ConnectAndEnterSpaceCenter()
    {
        float deadline = Time.realtimeSinceStartup + 30f;
        while (GetSingleton(mainSystemType) == null && Time.realtimeSinceStartup < deadline)
        {
            yield return null;
        }

        object mainSingleton = GetSingleton(mainSystemType);
        Check(mainSingleton != null, "LMP MainSystem.Singleton ready");
        if (mainSingleton == null)
        {
            yield break;
        }

        PropertyInfo curSettingsProp = settingsSystemType.GetProperty("CurrentSettings", BindingFlags.Public | BindingFlags.Static);
        object settings = curSettingsProp.GetValue(null, null);
        Type settingsType = settings.GetType();
        settingsType.GetProperty("DisclaimerAccepted").SetValue(settings, true, null);
        settingsType.GetProperty("PlayerName").SetValue(settings, lmpUser, null);
        settingsType.GetProperty("RevertEnabled").SetValue(settings, true, null);
        MethodInfo saveSettings = settingsSystemType.GetMethod("SaveSettings", BindingFlags.Public | BindingFlags.Static);
        if (saveSettings != null)
        {
            saveSettings.Invoke(null, null);
        }

        Log("CONNECTING host=" + lmpHost + " port=" + lmpPort + " user=" + lmpUser + " role=" + mpRole);
        MethodInfo connectMethod = networkConnectionType.GetMethod(
            "ConnectToServer",
            BindingFlags.Public | BindingFlags.Static,
            null,
            new[] { typeof(string), typeof(int), typeof(string) },
            null);
        connectMethod.Invoke(null, new object[] { lmpHost, lmpPort, lmpPassword });

        deadline = Time.realtimeSinceStartup + 45f;
        bool startTriggered = false;
        while (Time.realtimeSinceStartup < deadline)
        {
            int state = GetNetworkState();
            if (state >= 25 && !startTriggered) // LocksSynced (25) or higher
            {
                PropertyInfo startGameProp = mainSystemType.GetProperty("StartGame", BindingFlags.Public | BindingFlags.Static);
                if (startGameProp != null)
                {
                    startGameProp.SetValue(null, true, null);
                    startTriggered = true;
                    Log("Triggered MainSystem.StartGame at ClientState=" + state);
                }
            }

            if (state >= 36 && HighLogic.LoadedScene == GameScenes.SPACECENTER) // Running (36)
            {
                break;
            }

            yield return new WaitForSecondsRealtime(0.5f);
        }

        Log("CONNECTED state=" + GetNetworkState() + " scene=" + HighLogic.LoadedScene);
        Check(GetNetworkState() >= 36, "LMP ClientState reached Running (36)");
        Check(HighLogic.LoadedScene == GameScenes.SPACECENTER, "Entered multiplayer SpaceCenter");
    }

    private static AvailablePart FindPartInfo(string name)
    {
        AvailablePart info = PartLoader.getPartInfoByName(name);
        if (info == null && name.IndexOf('_') >= 0)
        {
            info = PartLoader.getPartInfoByName(name.Replace('_', '.'));
        }

        return info;
    }

    private ConfigNode BuildStackVesselNode(string vesselName, string[] partNames, Orbit orbit, Vessel.Situations situation, string landedAt)
    {
        ConfigNode[] partNodes = new ConfigNode[partNames.Length];
        float currentY = 0f;
        float prevBottomY = 0f;

        for (int i = 0; i < partNames.Length; i++)
        {
            AvailablePart info = FindPartInfo(partNames[i]);
            if (info == null || info.partPrefab == null)
            {
                throw new Exception("Stock part not found: " + partNames[i]);
            }

            Part prefab = info.partPrefab;
            AttachNode top = prefab.FindAttachNode("top");
            AttachNode bottom = prefab.FindAttachNode("bottom");
            float topY = top != null ? top.position.y : 0.25f;
            float bottomY = bottom != null ? bottom.position.y : -0.25f;

            if (i > 0)
            {
                currentY = currentY + prevBottomY - topY;
            }

            prevBottomY = bottomY;

            uint fid = (uint)(Math.Abs(Guid.NewGuid().GetHashCode()) % 1000000000 + 100000);
            ConfigNode pn = ProtoVessel.CreatePartNode(partNames[i], fid);
            pn.SetValue("parent", i == 0 ? 0 : i - 1, true);
            pn.SetValue("position", "0," + currentY.ToString("F4", CultureInfo.InvariantCulture) + ",0", true);
            pn.SetValue("rotation", "0,0,0,1", true);
            pn.SetValue("srfN", "srfAttach, -1", true);
            if (i > 0)
            {
                pn.SetValue("attN", "top, " + (i - 1), true);
            }

            if (i < partNames.Length - 1)
            {
                pn.AddValue("attN", "bottom, " + (i + 1));
            }

            partNodes[i] = pn;
        }

        ConfigNode vn = ProtoVessel.CreateVesselNode(vesselName, VesselType.Ship, orbit, 0, partNodes, new ConfigNode[0]);
        vn.SetValue("sit", situation.ToString(), true);
        vn.SetValue("landed", situation == Vessel.Situations.LANDED || situation == Vessel.Situations.PRELAUNCH, true);
        vn.SetValue("landedAt", landedAt ?? String.Empty, true);
        vn.SetValue("splashed", false, true);
        if (orbit != null && situation == Vessel.Situations.ORBITING)
        {
            vn.SetValue("alt", orbit.altitude, true);
        }

        return vn;
    }

    private bool SpawnNodeReady(string vesselName, string[] partNames, double altitudeMeters, out int vesselIdx)
    {
        vesselIdx = -1;
        try
        {
            CelestialBody kerbin = FlightGlobals.Bodies[1];
            double ut = Planetarium.GetUniversalTime();
            Orbit orbit = new Orbit(0.0, 0.0, kerbin.Radius + altitudeMeters, 0.0, 0.0, 0.0, ut, kerbin);
            orbit.UpdateFromUT(ut);

            ConfigNode vesselNode = BuildStackVesselNode(vesselName, partNames, orbit, Vessel.Situations.ORBITING, String.Empty);
            ProtoVessel pv = new ProtoVessel(vesselNode, HighLogic.CurrentGame);
            HighLogic.CurrentGame.flightState.protoVessels.Add(pv);
            vesselIdx = HighLogic.CurrentGame.flightState.protoVessels.Count - 1;
            Log("SPAWNING vessel=" + vesselName + " parts=" + partNames.Length + " alt=" + altitudeMeters + " idx=" + vesselIdx);
            return true;
        }
        catch (Exception ex)
        {
            Log("SPAWN_ERROR " + ex);
            Check(false, "SpawnNodeReady exception: " + ex.Message);
            return false;
        }
    }

    private static double ComputeStackHeightBelowRoot(string[] partNames)
    {
        double belowRoot = 0.0;
        for (int i = 0; i < partNames.Length; i++)
        {
            AvailablePart info = FindPartInfo(partNames[i]);
            if (info == null || info.partPrefab == null)
            {
                continue;
            }

            Part prefab = info.partPrefab;
            AttachNode top = prefab.FindAttachNode("top");
            AttachNode bottom = prefab.FindAttachNode("bottom");
            float topY = top != null ? top.position.y : 0.25f;
            float bottomY = bottom != null ? bottom.position.y : -0.25f;
            belowRoot += i == 0 ? -bottomY : (topY - bottomY);
        }

        return Math.Max(0.5, belowRoot);
    }

    private bool SpawnPadNodeReady(string vesselName, string[] partNames, out int vesselIdx)
    {
        vesselIdx = -1;
        try
        {
            CelestialBody kerbin = FlightGlobals.Bodies[1];
            double padLat = -0.0972077;
            double padLon = -74.5576726;
            double groundAlt = Math.Max(73.0, kerbin.TerrainAltitude(padLat, padLon, false));
            double belowRoot = ComputeStackHeightBelowRoot(partNames);
            double padAlt = groundAlt + belowRoot + 0.5;
            double ut = Planetarium.GetUniversalTime();
            Orbit padOrbit = new Orbit(0.0, 0.0, kerbin.Radius + padAlt, 0.0, 0.0, 0.0, ut, kerbin);
            padOrbit.UpdateFromUT(ut);

            ConfigNode vesselNode = BuildStackVesselNode(vesselName, partNames, padOrbit, Vessel.Situations.PRELAUNCH, "LaunchPad");
            Vector3d worldPos = kerbin.GetWorldSurfacePosition(padLat, padLon, padAlt);
            Vector3 worldUp = (Vector3)(worldPos - kerbin.position).normalized;
            Quaternion worldRot = Quaternion.FromToRotation(Vector3.up, worldUp);
            vesselNode.SetValue("lat", padLat, true);
            vesselNode.SetValue("lon", padLon, true);
            vesselNode.SetValue("alt", padAlt, true);
            vesselNode.SetValue("rot", KSPUtil.WriteQuaternion(worldRot), true);
            vesselNode.SetValue("nrm", "0,1,0", true);
            vesselNode.SetValue("hgt", belowRoot + 0.5, true);

            ProtoVessel pv = new ProtoVessel(vesselNode, HighLogic.CurrentGame);
            HighLogic.CurrentGame.flightState.protoVessels.Add(pv);
            vesselIdx = HighLogic.CurrentGame.flightState.protoVessels.Count - 1;
            Log("SPAWNING_PAD vessel=" + vesselName + " parts=" + partNames.Length + " alt=" + padAlt.ToString("F2", CultureInfo.InvariantCulture) + " idx=" + vesselIdx);
            return true;
        }
        catch (Exception ex)
        {
            Log("SPAWN_PAD_ERROR " + ex);
            Check(false, "SpawnPadNodeReady exception: " + ex.Message);
            return false;
        }
    }

    private IEnumerator SpawnAndFocusPadVessel(string vesselName, string[] partNames)
    {
        int idx;
        if (!SpawnPadNodeReady(vesselName, partNames, out idx))
        {
            yield break;
        }

        FlightDriver.StartAndFocusVessel(HighLogic.CurrentGame, idx);

        float deadline = Time.realtimeSinceStartup + 30f;
        while ((!FlightGlobals.ready || FlightGlobals.ActiveVessel == null || FlightGlobals.ActiveVessel.packed) &&
               Time.realtimeSinceStartup < deadline)
        {
            yield return null;
        }

        for (int i = 0; i < 20; i++)
        {
            yield return Step;
        }
    }

    private IEnumerator SpawnAndFocusVessel(string vesselName, string[] partNames, double altitudeMeters, Vector3d relOffset)
    {
        int idx;
        if (!SpawnNodeReady(vesselName, partNames, altitudeMeters, out idx))
        {
            yield break;
        }

        FlightDriver.StartAndFocusVessel(HighLogic.CurrentGame, idx);

        float deadline = Time.realtimeSinceStartup + 30f;
        while ((!FlightGlobals.ready || FlightGlobals.ActiveVessel == null || FlightGlobals.ActiveVessel.packed) &&
               Time.realtimeSinceStartup < deadline)
        {
            yield return null;
        }

        for (int i = 0; i < 20; i++)
        {
            yield return Step;
        }

        if (relOffset != Vector3d.zero && FlightGlobals.ActiveVessel != null)
        {
            FlightGlobals.ActiveVessel.Translate(relOffset);
            Physics.SyncTransforms();
        }
    }

    private void SendVesselProto(Vessel v, string reason)
    {
        if (vesselProtoSystemType == null || v == null)
        {
            return;
        }

        object singleton = GetSingleton(vesselProtoSystemType);
        if (singleton == null)
        {
            return;
        }

        PropertyInfo senderProp = vesselProtoSystemType.GetProperty("MessageSender", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy);
        if (senderProp != null)
        {
            object sender = senderProp.GetValue(singleton, null);
            if (sender != null)
            {
                MethodInfo sendMethod = sender.GetType().GetMethod("SendVesselMessage", new[] { typeof(Vessel), typeof(bool), typeof(string) });
                if (sendMethod != null)
                {
                    sendMethod.Invoke(sender, new object[] { v, false, reason });
                    Log("PROTO_SENT vesselId=" + v.id + " name=" + v.vesselName + " parts=" + v.parts.Count + " reason=" + reason);
                    return;
                }
            }
        }

        MethodInfo delayed = vesselProtoSystemType.GetMethod("DelayedSendVesselMessage", new[] { typeof(Guid), typeof(float), typeof(bool), typeof(string) });
        if (delayed != null)
        {
            delayed.Invoke(singleton, new object[] { v.id, 0f, false, reason });
            Log("PROTO_QUEUED vesselId=" + v.id + " name=" + v.vesselName + " parts=" + v.parts.Count + " reason=" + reason);
        }
    }

    private bool VerifyProtoSnapshot(ProtoVessel proto, int expectedParts, string label)
    {
        if (proto == null || proto.protoPartSnapshots == null)
        {
            Check(false, label + " ProtoVessel non-null");
            return false;
        }

        int count = proto.protoPartSnapshots.Count;
        bool allValid = count == expectedParts;
        for (int i = 0; i < proto.protoPartSnapshots.Count; i++)
        {
            ProtoPartSnapshot pps = proto.protoPartSnapshots[i];
            if (pps == null || String.IsNullOrEmpty(pps.partName) || pps.flightID == 0)
            {
                allValid = false;
            }
        }

        ConfigNode serialized = new ConfigNode("VESSEL");
        proto.Save(serialized);
        bool hasTrueWeldLeak = serialized.ToString().IndexOf("TrueWeld", StringComparison.OrdinalIgnoreCase) >= 0;

        Log("PROTO_CHECK " + label + " parts=" + count + "/" + expectedParts +
            " valid=" + allValid + " trueWeldLeak=" + hasTrueWeldLeak);
        Check(allValid && !hasTrueWeldLeak, label + " stock-compatible ProtoVessel");
        return allValid && !hasTrueWeldLeak;
    }

    private IEnumerator CheckSafetyBubbleAtPad()
    {
        if (safetyBubbleSystemType == null || FlightGlobals.Bodies == null || FlightGlobals.Bodies.Count < 2)
        {
            yield break;
        }

        object singleton = GetSingleton(safetyBubbleSystemType);
        if (singleton == null)
        {
            yield break;
        }

        try
        {
            // Build a LaunchPad ProtoVessel at KSC and verify SafetyBubbleSystem flags it.
            CelestialBody kerbin = FlightGlobals.Bodies[1];
            double padLat = -0.0972077;
            double padLon = -74.5576726;
            double padAlt = 72.0;
            Orbit padOrbit = new Orbit(0.0, 0.0, kerbin.Radius + padAlt, 0.0, 0.0, 0.0, Planetarium.GetUniversalTime(), kerbin);
            ConfigNode vn = BuildStackVesselNode("TW_PadCheck", new[] { "mk1pod.v2", "fuelTankSmallFlat" }, padOrbit, Vessel.Situations.PRELAUNCH, "LaunchPad");
            vn.SetValue("lat", padLat, true);
            vn.SetValue("lon", padLon, true);
            vn.SetValue("alt", padAlt, true);
            ProtoVessel padPv = new ProtoVessel(vn, HighLogic.CurrentGame);
            MethodInfo m = safetyBubbleSystemType.GetMethod("IsInSafetyBubble", new[] { typeof(ProtoVessel) });
            bool inBubble = m != null && (bool)m.Invoke(singleton, new object[] { padPv });
            Log("SAFETY_BUBBLE_PAD_CHECK inBubble=" + inBubble);
            Check(inBubble, "SafetyBubbleSystem detects LaunchPad craft inside safety bubble");
        }
        catch (Exception ex)
        {
            Log("SAFETY_BUBBLE_PAD_ERROR " + ex);
            Check(false, "CheckSafetyBubbleAtPad exception: " + ex.Message);
        }

        yield return null;
    }

    private IEnumerator RunPrimarySuite()
    {
        string[] stackParts =
        {
            "dockingPort2",
            "probeCoreOcto.v2",
            "sasModule",
            "rcsTankMini",
            "fuelTankSmallFlat",
            "fuelTankSmall",
            "liquidEngine2.v2"
        };

        string vesselName = "TW_MP_" + lmpUser;
        yield return CheckSafetyBubbleAtPad();

        // 0. Live LaunchPad flight verification inside the LMP safety bubble:
        //    the local player's own active vessel must NOT be deferred inside the bubble.
        yield return SpawnAndFocusPadVessel(vesselName, stackParts);

        Vessel v = FlightGlobals.ActiveVessel;
        Check(v != null, "Primary pad vessel spawned and focused");
        if (v == null)
        {
            yield break;
        }

        Check(CompatIsLoaded(), "MultiplayerCompat.IsLoaded == true");
        Check(CompatIsConnected(), "MultiplayerCompat.IsConnected == true");
        bool padInBubble = CompatIsInSafetyBubble(v);
        Log("PAD_LIVE_CHECK vessel=" + v.vesselName + " inBubble=" + padInBubble +
            " situation=" + v.situation + " landedAt=" + v.landedAt + " parts=" + v.parts.Count);
        Check(padInBubble, "Live LaunchPad vessel is inside LMP safety bubble");

        string padSkipReason;
        bool padShouldSkip = CompatShouldSkipWeld(v, out padSkipReason);
        Log("PAD_GUARD shouldSkip=" + padShouldSkip + " reason=" + (padSkipReason ?? "none"));
        Check(!padShouldSkip, "Active LaunchPad vessel is NOT skipped inside safety bubble");

        yield return WaitForAutoWeld(v, 180, "primary_pad");
        AssertWeldedInvariant(v, "primary_pad");

        // Transition the same vessel cleanly from LaunchPad into 150 km circular Kerbin orbit
        // so no extra test vessel is left on the server or in the flight state.
        FlightGlobals.fetch.SetShipOrbit(1, 0.0, 750000.0, 0.0, 0.0, 0.0, 0.0, 0.0);
        yield return new WaitForSecondsRealtime(2f);
        float orbitDeadline = Time.realtimeSinceStartup + 10f;
        while ((FlightGlobals.ActiveVessel == null ||
                FlightGlobals.ActiveVessel.packed ||
                FlightGlobals.ActiveVessel.situation != Vessel.Situations.ORBITING) &&
               Time.realtimeSinceStartup < orbitDeadline)
        {
            yield return null;
        }

        for (int i = 0; i < 20; i++)
        {
            yield return Step;
        }

        v = FlightGlobals.ActiveVessel;
        Check(v != null && v.situation == Vessel.Situations.ORBITING, "Primary vessel moved to 150 km orbit");
        if (v == null)
        {
            yield break;
        }

        Check(!CompatIsInSafetyBubble(v), "Orbital vessel is outside LMP safety bubble");

        // 1. Auto-weld invariant in orbit
        yield return WaitForAutoWeld(v, 180, "primary_initial");
        AssertWeldedInvariant(v, "primary_initial");
        Check(!CompatIsVesselRemote(v), "Own orbital vessel is NOT classified remote");
        Log("LOCK_SUMMARY own=" + CompatGetLockSummary(v.id));

        // 2. ProtoVessel serialization & server upload
        ProtoVessel snapshot = v.BackupVessel();
        VerifyProtoSnapshot(snapshot, stackParts.Length, "primary_backup");
        SendVesselProto(v, "MultiplayerLab_initial");
        yield return new WaitForSecondsRealtime(3f);

        // 3. Subspace warp pack/unpack check
        int subspaceBefore = -1;
        object warpSingleton = warpSystemType != null ? GetSingleton(warpSystemType) : null;
        if (warpSingleton != null)
        {
            PropertyInfo sp = warpSystemType.GetProperty("CurrentSubspace", BindingFlags.Public | BindingFlags.Instance);
            subspaceBefore = sp != null ? (int)sp.GetValue(warpSingleton, null) : -1;
        }

        Log("WARP_PACK_BEGIN subspaceBefore=" + subspaceBefore);
        TimeWarp.SetRate(3, true);
        float deadline = Time.realtimeSinceStartup + 10f;
        while (!v.packed && Time.realtimeSinceStartup < deadline)
        {
            yield return null;
        }

        Check(v.packed, "Vessel packed during time warp");
        yield return new WaitForSecondsRealtime(2f);
        TimeWarp.SetRate(0, true);
        deadline = Time.realtimeSinceStartup + 10f;
        while (v.packed && Time.realtimeSinceStartup < deadline)
        {
            yield return null;
        }

        for (int i = 0; i < 30; i++)
        {
            yield return Step;
        }

        Check(!v.packed, "Vessel unpacked after time warp");
        AssertWeldedInvariant(v, "primary_post_warp");

        // 4. Reload vessel from stock-serialized ProtoVessel via LMP OwnVesselReloader
        ProtoVessel reloadProto = v.BackupVessel();
        VerifyProtoSnapshot(reloadProto, stackParts.Length, "primary_pre_reload");
        MethodInfo reloadMethod = ownVesselReloaderType != null
            ? ownVesselReloaderType.GetMethod("ReloadOwnVessel", BindingFlags.Public | BindingFlags.Static)
            : null;
        Check(reloadMethod != null, "OwnVesselReloader.ReloadOwnVessel resolved");
        if (reloadMethod != null)
        {
            bool reloadStarted = (bool)reloadMethod.Invoke(null, new object[] { reloadProto });
            Log("RELOAD_INVOKED started=" + reloadStarted);
            Check(reloadStarted, "OwnVesselReloader.ReloadOwnVessel returned true");

            yield return new WaitForSecondsRealtime(2f);
            deadline = Time.realtimeSinceStartup + 20f;
            while ((FlightGlobals.ActiveVessel == null || FlightGlobals.ActiveVessel.packed) &&
                   Time.realtimeSinceStartup < deadline)
            {
                yield return null;
            }

            v = FlightGlobals.ActiveVessel;
            Check(v != null && v.parts.Count == stackParts.Length, "Reloaded vessel preserved part count");
            if (v != null)
            {
                yield return WaitForAutoWeld(v, 180, "primary_post_reload");
                AssertWeldedInvariant(v, "primary_post_reload");
                SendVesselProto(v, "MultiplayerLab_post_reload");
            }
        }

        yield return new WaitForSecondsRealtime(2f);
    }

    private IEnumerator RunSecondarySuite()
    {
        Log("SECONDARY waiting for remote primary vessel (TW_MP_*)...");
        Vessel remote = null;
        float deadline = Time.realtimeSinceStartup + 60f;
        while (Time.realtimeSinceStartup < deadline)
        {
            remote = FlightGlobals.Vessels.FirstOrDefault(x =>
                x != null && x.vesselName.StartsWith("TW_MP_", StringComparison.Ordinal) &&
                !x.vesselName.Contains(lmpUser));
            if (remote != null)
            {
                break;
            }

            yield return new WaitForSecondsRealtime(1f);
        }

        Check(remote != null, "Secondary observed primary vessel from server");
        if (remote == null)
        {
            yield break;
        }

        Log("REMOTE_FOUND id=" + remote.id + " name=" + remote.vesselName + " locks=" + CompatGetLockSummary(remote.id));
        string skipReason;
        bool shouldSkip = CompatShouldSkipWeld(remote, out skipReason);
        Log("REMOTE_GUARD isRemote=" + CompatIsVesselRemote(remote) + " shouldSkip=" + shouldSkip + " reason=" + (skipReason ?? "none"));
        Check(!IsWelded(remote), "Remote vessel is NOT welded by secondary client");

        if (attemptDock)
        {
            string[] probeParts = { "dockingPort2", "probeCoreOcto.v2", "sasModule", "rcsTankMini" };
            yield return SpawnAndFocusVessel("TW_MP_SEC_" + lmpUser, probeParts, 150000.0, new Vector3d(15.0, 0.0, 0.0));
            Vessel own = FlightGlobals.ActiveVessel;
            if (own != null)
            {
                yield return WaitForAutoWeld(own, 180, "secondary_own_probe");
                AssertWeldedInvariant(own, "secondary_own_probe");
                SendVesselProto(own, "MultiplayerLab_secondary_probe");
                yield return new WaitForSecondsRealtime(2f);
            }
        }
    }

    private IEnumerator Start()
    {
        if (!Environment.GetCommandLineArgs().Contains("-trueweld-mp-lab"))
        {
            yield break;
        }

        ParseArgs();
        DontDestroyOnLoad(gameObject);
        Application.logMessageReceived += OnLogMessage;
        inTestPhase = true;
        yield return new WaitForSecondsRealtime(2f);

        try
        {
            SetEnabledSetting(true);
            Check(ResolveLmpTypes(), "LmpClient.dll loaded and reflected");
            if (lmpAsm == null)
            {
                yield break;
            }

            yield return ConnectAndEnterSpaceCenter();
            if (GetNetworkState() < 36)
            {
                yield break;
            }

            if (mpRole == "secondary")
            {
                yield return RunSecondarySuite();
            }
            else
            {
                yield return RunPrimarySuite();
            }
        }
        finally
        {
            inTestPhase = false;
            Application.logMessageReceived -= OnLogMessage;

            try
            {
                if (networkConnectionType != null)
                {
                    MethodInfo disconnect = networkConnectionType.GetMethod("Disconnect", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
                    if (disconnect != null)
                    {
                        disconnect.Invoke(null, new object[] { "MultiplayerLab complete" });
                    }
                }
            }
            catch
            {
                // Ignore disconnect error on exit.
            }

            Log("LOG_ERRORS=" + logErrors.Count);
            foreach (string err in logErrors.Take(20))
            {
                Log("LOG_ERR " + err);
            }

            Log("FALLBACK_WARNINGS=" + fallbackWarnings.Count);
            Check(logErrors.Count == 0, "in-flight log errors == 0");
            Check(fallbackWarnings.Count == 0, "inertia fallback warnings == 0");
            Log("DONE failures=" + failures + " checks=" + executedChecks + " role=" + mpRole);
            Application.Quit();
        }
    }
}
