using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;

// Opt-in KSP 1.12.5 integration test for Issue #2:
// docking/staging with autostruts (and compound struts), stray uncached Rigidbody
// recovery in DemotePreparedParts, and forced RestoreStockPhysics fallback integrity.
// Exclude from distribution builds. Launch with: KSP_x64.exe -trueweld-issue2-lab
[KSPAddon(KSPAddon.Startup.MainMenu, true)]
public class Issue2Lab : MonoBehaviour
{
    private const string Folder = "TrueWeldIssue2Lab";
    private const double OrbitSma = 850000.0; // 250 km Kerbin circular orbit
    private static readonly WaitForFixedUpdate Step = new WaitForFixedUpdate();

    private int failures;
    private int executedScenarios;
    private int nonConvergenceCount;
    private bool inTestPhase;
    private bool running;
    private float commandPitch;
    private float commandYaw;
    private readonly List<string> logErrors = new List<string>();
    private readonly List<string> fallbackWarnings = new List<string>();

    private static Assembly ModAssembly
    {
        get { return typeof(RuntimeWeldPrototype.RuntimeWeldController).Assembly; }
    }

    private static void Log(string msg)
    {
        Debug.Log("[Issue2Lab] " + msg);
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

        if (text.IndexOf("did not converge", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            nonConvergenceCount++;
            logErrors.Add("NonConvergence(" + type + "): " + text);
            return;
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

    private static bool InvokeRestoreStockPhysics(Vessel v, string reason, bool force)
    {
        Type ctrl = typeof(RuntimeWeldPrototype.RuntimeWeldController);
        MethodInfo m3 = ctrl.GetMethod(
            "RestoreStockPhysics",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
            null,
            new[] { typeof(Vessel), typeof(string), typeof(bool) },
            null);
        if (m3 != null)
        {
            Log("Invoking RestoreStockPhysics(Vessel, string, bool) force=" + force);
            return (bool)m3.Invoke(null, new object[] { v, reason, force });
        }

        MethodInfo m2 = ctrl.GetMethod(
            "RestoreStockPhysics",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
            null,
            new[] { typeof(Vessel), typeof(string) },
            null);
        if (m2 != null)
        {
            Log("Invoking fallback RestoreStockPhysics(Vessel, string) (3-arg overload not found)");
            return (bool)m2.Invoke(null, new object[] { v, reason });
        }

        throw new MissingMethodException("RuntimeWeldController.RestoreStockPhysics not found");
    }

    private IEnumerator InvokeWeld(Vessel v)
    {
        RuntimeWeldPrototype.RuntimeWeldController controller = FindObjectOfType<RuntimeWeldPrototype.RuntimeWeldController>();
        if (controller == null) throw new InvalidOperationException("RuntimeWeldController instance not found");
        MethodInfo method = controller.GetType().GetMethod("Weld", BindingFlags.NonPublic | BindingFlags.Instance);
        if (method == null) throw new MissingMethodException("RuntimeWeldController.Weld(Vessel) not found");
        yield return StartCoroutine((IEnumerator)method.Invoke(controller, new object[] { v }));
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

    private static int CountDemotedPhysical(Vessel v)
    {
        return v.parts.Count(p => p != v.rootPart && p.PhysicsSignificance != 1 && p.rb == null);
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
                    worldAnchored++;
            }
        }
        return worldAnchored;
    }

    private static int CountUnityJoints(Vessel v)
    {
        HashSet<int> ids = new HashSet<int>();
        for (int i = 0; i < v.parts.Count; i++)
        {
            Joint[] joints = v.parts[i].GetComponentsInChildren<Joint>(true);
            for (int j = 0; j < joints.Length; j++)
                if (joints[j] != null) ids.Add(joints[j].GetInstanceID());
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
                    bad++;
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

    private static double FuelAmount(Vessel v)
    {
        return v.parts.SelectMany(p => p.Resources.Cast<PartResource>())
            .Where(r => r.resourceName == "MonoPropellant").Sum(r => r.amount);
    }

    private static ConfigNode CreatePartNode(
        string name, uint uid, int parentIdx, Vector3 pos, Quaternion rot,
        int attachMode, string srfN, string[] attNs, float mass, string autostrutMode)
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
        p.SetValue("autostrutMode", String.IsNullOrEmpty(autostrutMode) ? "Off" : autostrutMode, true);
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

    private static void SetResource(ConfigNode partNode, string resName, double amount, double maxAmount)
    {
        ConfigNode[] existing = partNode.GetNodes("RESOURCE");
        for (int i = 0; i < existing.Length; i++)
        {
            if (existing[i].GetValue("name") == resName)
            {
                existing[i].SetValue("amount", amount.ToString("R", CultureInfo.InvariantCulture), true);
                existing[i].SetValue("maxAmount", maxAmount.ToString("R", CultureInfo.InvariantCulture), true);
                return;
            }
        }

        ConfigNode res = partNode.AddNode("RESOURCE");
        res.AddValue("name", resName);
        res.AddValue("amount", amount.ToString("R", CultureInfo.InvariantCulture));
        res.AddValue("maxAmount", maxAmount.ToString("R", CultureInfo.InvariantCulture));
        res.AddValue("flowState", "True");
        res.AddValue("isTweakable", "True");
        res.AddValue("hideFlow", "False");
        res.AddValue("isVisible", "True");
        res.AddValue("flowMode", "Both");
    }

    private static void SetStrutTarget(ConfigNode strutNode, uint targetUid, Vector3 localPos, Vector3 localDir)
    {
        strutNode.RemoveNodes("PARTDATA");
        ConfigNode pd = strutNode.AddNode("PARTDATA");
        pd.AddValue("tgt", targetUid.ToString(CultureInfo.InvariantCulture));
        pd.AddValue("pos", localPos.x.ToString("R", CultureInfo.InvariantCulture) + "," +
                           localPos.y.ToString("R", CultureInfo.InvariantCulture) + "," +
                           localPos.z.ToString("R", CultureInfo.InvariantCulture));
        pd.AddValue("rot", "0,0,0,1");
        pd.AddValue("dir", localDir.x.ToString("R", CultureInfo.InvariantCulture) + "," +
                           localDir.y.ToString("R", CultureInfo.InvariantCulture) + "," +
                           localDir.z.ToString("R", CultureInfo.InvariantCulture));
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

    private static List<ConfigNode> BuildStationParts(uint idBase)
    {
        // 12 stock parts, physical root Rockomax32.BW + autostruts (Heaviest/Grandparent/Root)
        //   0: Rockomax32.BW (root)
        //   1: asasmodule1-2 (top of 0, Heaviest)
        //   2: batteryBankLarge (top of 1, Grandparent)
        //   3: dockingPortLarge (top of 2, Root) -> port uid = idBase + 3
        //   4: probeCoreOcto2.v2 (bottom of 0, Root)
        //   5: RCSFuelTank (bottom of 4, Grandparent)
        //   6: rtg (+X radial on 0, Root)
        //   7: rtg (-X radial on 0, Heaviest)
        //   8..11: 4x RCSBlock.v2 (radial on 0, Heaviest/Root)
        List<ConfigNode> list = new List<ConfigNode>();

        ConfigNode tank = CreatePartNode("Rockomax32.BW", idBase + 0, 0, Vector3.zero, Quaternion.identity, 0, null,
            new[] { "top,1", "bottom,4" }, 2.0f, "Off");
        list.Add(tank);

        ConfigNode sas = CreatePartNode("asasmodule1-2", idBase + 1, 0, new Vector3(0f, 2.11f, 0f), Quaternion.identity, 0, null,
            new[] { "bottom,0", "top,2" }, 0.2f, "Heaviest");
        list.Add(sas);

        ConfigNode bat = CreatePartNode("batteryBankLarge", idBase + 2, 1, new Vector3(0f, 2.502f, 0f), Quaternion.identity, 0, null,
            new[] { "bottom,1", "top,3" }, 0.2f, "Grandparent");
        SetResource(bat, "ElectricCharge", 4000, 4000);
        list.Add(bat);

        ConfigNode port = CreatePartNode("dockingPortLarge", idBase + 3, 2, new Vector3(0f, 2.612f, 0f), Quaternion.identity, 0, null,
            new[] { "bottom,2" }, 0.2f, "Root");
        list.Add(port);

        ConfigNode core = CreatePartNode("probeCoreOcto2.v2", idBase + 4, 0, new Vector3(0f, -1.9210621f, 0f), Quaternion.identity, 0, null,
            new[] { "top,0", "bottom,5" }, 0.04f, "Root");
        SetResource(core, "ElectricCharge", 200, 200);
        list.Add(core);

        ConfigNode rcsTank = CreatePartNode("RCSFuelTank", idBase + 5, 4, new Vector3(0f, -2.2674269f, 0f), Quaternion.identity, 0, null,
            new[] { "top,4" }, 0.08f, "Grandparent");
        SetResource(rcsTank, "MonoPropellant", 250, 250);
        list.Add(rcsTank);

        list.Add(CreatePartNode("rtg", idBase + 6, 0, new Vector3(1.5768025f, 0.8f, 0f), Quaternion.Euler(0f, 0f, -90f), 1, "srfAttach,0", null, 0.08f, "Root"));
        list.Add(CreatePartNode("rtg", idBase + 7, 0, new Vector3(-1.5768025f, 0.8f, 0f), Quaternion.Euler(0f, 0f, 90f), 1, "srfAttach,0", null, 0.08f, "Heaviest"));

        list.Add(CreatePartNode("RCSBlock.v2", idBase + 8, 0, new Vector3(1.32f, 1.3f, 0f), Quaternion.Euler(0f, 180f, 0f), 1, "srfAttach,0", null, 0.04f, "Heaviest"));
        list.Add(CreatePartNode("RCSBlock.v2", idBase + 9, 0, new Vector3(-1.32f, 1.3f, 0f), Quaternion.identity, 1, "srfAttach,0", null, 0.04f, "Heaviest"));
        list.Add(CreatePartNode("RCSBlock.v2", idBase + 10, 0, new Vector3(0f, 1.3f, 1.32f), Quaternion.Euler(0f, 90f, 0f), 1, "srfAttach,0", null, 0.04f, "Root"));
        list.Add(CreatePartNode("RCSBlock.v2", idBase + 11, 0, new Vector3(0f, 1.3f, -1.32f), Quaternion.Euler(0f, -90f, 0f), 1, "srfAttach,0", null, 0.04f, "Root"));

        return list;
    }

    private static List<ConfigNode> BuildProbeParts(uint idBase)
    {
        // 9 stock parts, autostruts (Heaviest/Root/Grandparent)
        //   0: probeCoreOcto2.v2 (root)
        //   1: RCSFuelTank (top of 0, Root)
        //   2: fuelTankSmallFlat (top of 1, Heaviest)
        //   3: dockingPortLarge (top of 2, Grandparent) -> port uid = idBase + 3
        //   4: batteryPack (radial on 1, Root)
        //   5..8: 4x RCSBlock.v2 (radial on 1, Heaviest/Root)
        List<ConfigNode> list = new List<ConfigNode>();

        ConfigNode core = CreatePartNode("probeCoreOcto2.v2", idBase + 0, 0, Vector3.zero, Quaternion.identity, 0, null,
            new[] { "top,1" }, 0.04f, "Off");
        SetResource(core, "ElectricCharge", 200, 200);
        list.Add(core);

        ConfigNode rcsTank = CreatePartNode("RCSFuelTank", idBase + 1, 0, new Vector3(0f, 0.3463648f, 0f), Quaternion.identity, 0, null,
            new[] { "bottom,0", "top,2" }, 0.08f, "Root");
        SetResource(rcsTank, "MonoPropellant", 250, 250);
        list.Add(rcsTank);

        ConfigNode fuel = CreatePartNode("fuelTankSmallFlat", idBase + 2, 1, new Vector3(0f, 0.9441675f, 0f), Quaternion.identity, 0, null,
            new[] { "bottom,1", "top,3" }, 0.0625f, "Heaviest");
        list.Add(fuel);

        ConfigNode port = CreatePartNode("dockingPortLarge", idBase + 3, 2, new Vector3(0f, 1.2566675f, 0f), Quaternion.identity, 0, null,
            new[] { "bottom,2" }, 0.2f, "Grandparent");
        list.Add(port);

        ConfigNode bat = CreatePartNode("batteryPack", idBase + 4, 1, new Vector3(0.63f, 0.3463648f, 0f), Quaternion.Euler(0f, 90f, 0f), 1, "srfAttach,1", null, 0.005f, "Root");
        SetResource(bat, "ElectricCharge", 100, 100);
        list.Add(bat);

        list.Add(CreatePartNode("RCSBlock.v2", idBase + 5, 1, new Vector3(0.695f, 0.3463648f, 0f), Quaternion.Euler(0f, 180f, 0f), 1, "srfAttach,1", null, 0.04f, "Heaviest"));
        list.Add(CreatePartNode("RCSBlock.v2", idBase + 6, 1, new Vector3(-0.695f, 0.3463648f, 0f), Quaternion.identity, 1, "srfAttach,1", null, 0.04f, "Heaviest"));
        list.Add(CreatePartNode("RCSBlock.v2", idBase + 7, 1, new Vector3(0f, 0.3463648f, 0.695f), Quaternion.Euler(0f, 90f, 0f), 1, "srfAttach,1", null, 0.04f, "Root"));
        list.Add(CreatePartNode("RCSBlock.v2", idBase + 8, 1, new Vector3(0f, 0.3463648f, -0.695f), Quaternion.Euler(0f, -90f, 0f), 1, "srfAttach,1", null, 0.04f, "Root"));

        return list;
    }

    private static List<ConfigNode> BuildBoosterParts(uint idBase)
    {
        // 15 stock parts: central core + 2 radial decouplers + 2 side boosters + 2 compound struts
        // Core (5 parts):
        //   0: mk1pod.v2 (root)
        //   1: fuelTank (bottom of 0, Root) -> uid idBase + 1 (strut target)
        //   2: fuelTank (bottom of 1, Heaviest)
        //   3: liquidEngine3.v2 (bottom of 2, Grandparent)
        //   4: batteryPack (radial on 0, Root)
        // Booster +X (5 parts):
        //   5: radialDecoupler (srfAttach on 1, Root)
        //   6: fuelTank (srfAttach on 5, Heaviest) -> uid idBase + 6
        //   7: noseCone (top of 6, Grandparent)
        //   8: liquidEngine3.v2 (bottom of 6, Root)
        //   9: strutConnector (srfAttach on 6 -> tgt 1, Root)
        // Booster -X (5 parts):
        //  10: radialDecoupler (srfAttach on 1, Root)
        //  11: fuelTank (srfAttach on 10, Heaviest) -> uid idBase + 11
        //  12: noseCone (top of 11, Grandparent)
        //  13: liquidEngine3.v2 (bottom of 11, Root)
        //  14: strutConnector (srfAttach on 11 -> tgt 1, Root)
        List<ConfigNode> list = new List<ConfigNode>();

        ConfigNode pod = CreatePartNode("mk1pod.v2", idBase + 0, 0, Vector3.zero, Quaternion.identity, 0, null,
            new[] { "bottom,1" }, 0.8f, "Off");
        SetResource(pod, "ElectricCharge", 500, 500);
        list.Add(pod);

        float coreTank1Y = -0.4050379f - 0.981725f;
        ConfigNode coreTank1 = CreatePartNode("fuelTank", idBase + 1, 0, new Vector3(0f, coreTank1Y, 0f), Quaternion.identity, 0, null,
            new[] { "top,0", "bottom,2" }, 0.25f, "Root");
        list.Add(coreTank1);

        float coreTank2Y = coreTank1Y - 0.9125f - 0.981725f;
        ConfigNode coreTank2 = CreatePartNode("fuelTank", idBase + 2, 1, new Vector3(0f, coreTank2Y, 0f), Quaternion.identity, 0, null,
            new[] { "top,1", "bottom,3" }, 0.25f, "Heaviest");
        list.Add(coreTank2);

        float coreEngY = coreTank2Y - 0.9125f;
        list.Add(CreatePartNode("liquidEngine3.v2", idBase + 3, 2, new Vector3(0f, coreEngY, 0f), Quaternion.identity, 0, null,
            new[] { "top,2" }, 0.5f, "Grandparent"));

        ConfigNode bat = CreatePartNode("batteryPack", idBase + 4, 0, new Vector3(0.45f, 0f, 0f), Quaternion.Euler(0f, 90f, 0f), 1, "srfAttach,0", null, 0.005f, "Root");
        SetResource(bat, "ElectricCharge", 500, 500);
        list.Add(bat);

        // +X Booster
        list.Add(CreatePartNode("radialDecoupler", idBase + 5, 1, new Vector3(0.635f, coreTank1Y, 0f), Quaternion.Euler(0f, 180f, 0f), 1, "srfAttach,1", null, 0.025f, "Root"));
        list.Add(CreatePartNode("fuelTank", idBase + 6, 5, new Vector3(1.45f, coreTank1Y, 0f), Quaternion.identity, 1, "srfAttach,5",
            new[] { "top,7", "bottom,8" }, 0.25f, "Heaviest"));
        list.Add(CreatePartNode("noseCone", idBase + 7, 6, new Vector3(1.45f, coreTank1Y + 0.981725f, 0f), Quaternion.identity, 0, null,
            new[] { "bottom01,6" }, 0.03f, "Grandparent"));
        list.Add(CreatePartNode("liquidEngine3.v2", idBase + 8, 6, new Vector3(1.45f, coreTank1Y - 0.9125f, 0f), Quaternion.identity, 0, null,
            new[] { "top,6" }, 0.5f, "Root"));
        ConfigNode strutPos = CreatePartNode("strutConnector", idBase + 9, 6, new Vector3(0.825f, coreTank1Y + 0.45f, 0f), Quaternion.identity, 1, "srfAttach,6", null, 0.05f, "Root");
        SetStrutTarget(strutPos, idBase + 1, new Vector3(-0.20f, 0f, 0f), new Vector3(-1f, 0f, 0f));
        list.Add(strutPos);

        // -X Booster
        list.Add(CreatePartNode("radialDecoupler", idBase + 10, 1, new Vector3(-0.635f, coreTank1Y, 0f), Quaternion.identity, 1, "srfAttach,1", null, 0.025f, "Root"));
        list.Add(CreatePartNode("fuelTank", idBase + 11, 10, new Vector3(-1.45f, coreTank1Y, 0f), Quaternion.identity, 1, "srfAttach,10",
            new[] { "top,12", "bottom,13" }, 0.25f, "Heaviest"));
        list.Add(CreatePartNode("noseCone", idBase + 12, 11, new Vector3(-1.45f, coreTank1Y + 0.981725f, 0f), Quaternion.identity, 0, null,
            new[] { "bottom01,11" }, 0.03f, "Grandparent"));
        list.Add(CreatePartNode("liquidEngine3.v2", idBase + 13, 11, new Vector3(-1.45f, coreTank1Y - 0.9125f, 0f), Quaternion.identity, 0, null,
            new[] { "top,11" }, 0.5f, "Root"));
        ConfigNode strutNeg = CreatePartNode("strutConnector", idBase + 14, 11, new Vector3(-0.825f, coreTank1Y + 0.45f, 0f), Quaternion.Euler(0f, 180f, 0f), 1, "srfAttach,11", null, 0.05f, "Root");
        SetStrutTarget(strutNeg, idBase + 1, new Vector3(-0.20f, 0f, 0f), new Vector3(-1f, 0f, 0f));
        list.Add(strutNeg);

        return list;
    }

    private IEnumerator LoadGeneratedSave(List<ConfigNode> vessels, int activeVesselIndex)
    {
        string saveDir = Path.Combine(KSPUtil.ApplicationRootPath, "saves/" + Folder);
        Directory.CreateDirectory(Path.Combine(saveDir, "Ships/VAB"));
        Directory.CreateDirectory(Path.Combine(saveDir, "Ships/SPH"));

        ConfigNode game = new ConfigNode("GAME");
        string ver = Versioning.version_major + "." + Versioning.version_minor + "." + Versioning.Revision;
        game.AddValue("version", ver);
        game.AddValue("versionCreated", ver);
        game.AddValue("Title", Folder);
        game.AddValue("Description", "Disposable automated Issue #2 regression test save");
        game.AddValue("Mode", "SANDBOX");
        game.AddValue("Status", 1);
        game.AddValue("Seed", 54321);
        game.AddValue("ROCSeed", 54321);
        game.AddValue("scene", (int)GameScenes.FLIGHT);
        game.AddValue("editor", "None");
        game.AddValue("flag", "Squad/Flags/default");
        game.AddValue("defaultVABLaunchSite", "LaunchPad");
        game.AddValue("defaultSPHLaunchSite", "Runway");
        game.AddValue("launchID", vessels.Count);

        ConfigNode paramsNode = game.AddNode("PARAMETERS");
        ConfigNode flightParams = paramsNode.AddNode("FLIGHT");
        flightParams.AddValue("CanQuickSave", "True");
        flightParams.AddValue("CanQuickLoad", "True");
        flightParams.AddValue("CanAutoSave", "False");
        flightParams.AddValue("CanRestart", "True");

        ConfigNode flightState = game.AddNode("FLIGHTSTATE");
        flightState.AddValue("version", ver);
        flightState.AddValue("UT", 100);
        flightState.AddValue("activeVessel", activeVesselIndex);
        for (int i = 0; i < vessels.Count; i++) flightState.AddNode(vessels[i]);

        game.AddNode("ROSTER");
        game.AddNode("MESSAGESYSTEM");

        string savePath = Path.Combine(saveDir, "persistent.sfs");
        ConfigNode fileRoot = new ConfigNode();
        fileRoot.AddNode(game);
        fileRoot.Save(savePath);

        HighLogic.SaveFolder = Folder;
        Game loaded = GamePersistence.LoadGame("persistent", Folder, true, false);
        if (loaded == null) throw new Exception("Failed to load generated Issue2Lab save");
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
                throw new TimeoutException("Timed out waiting for Issue2Lab FlightGlobals.ready / unpacked vessel.");
            yield return null;
        }
        if (HighLogic.SaveFolder != Folder) throw new Exception("Wrong save folder: " + HighLogic.SaveFolder);
        for (int i = 0; i < 20; i++) yield return Step;
    }

    private IEnumerator WaitForAutoWeld(Vessel v, int maxSteps, string label)
    {
        int steps = 0;
        while (steps < maxSteps)
        {
            if (v != null && v.rootPart != null && v.rootPart.rb != null &&
                IsWelded(v) && CountBodies(v) == 1 && CountUncachedBodies(v) == 0 &&
                CountAttachJoints(v) == 0 && CountUnityJoints(v) == 0)
            {
                break;
            }
            yield return Step;
            steps++;
        }
        Log("WAIT_WELD " + label + " steps=" + steps + " welded=" + (v != null && IsWelded(v)) +
            " bodies=" + (v != null ? CountBodies(v) : -1) +
            " uncached=" + (v != null ? CountUncachedBodies(v) : -1) +
            " attachJ=" + (v != null ? CountAttachJoints(v) : -1) +
            " unityJ=" + (v != null ? CountUnityJoints(v) : -1));
        Check(steps < maxSteps, label + " auto-weld timed out");
    }

    private void AssertWeldedInvariant(Vessel v, string label, bool checkMassAndCoM)
    {
        int bodies = CountBodies(v);
        int uncached = CountUncachedBodies(v);
        int attachJ = CountAttachJoints(v);
        int unityJ = CountUnityJoints(v);
        int tfBad = CountTransformMismatches(v);
        int colBad = CountColliderMismatches(v);
        double logMass = LogicalMass(v);
        double rbMass = (v.rootPart != null && v.rootPart.rb != null) ? v.rootPart.rb.mass : -1.0;
        float comErr = (v.rootPart != null && v.rootPart.rb != null)
            ? Vector3.Distance(v.rootPart.rb.centerOfMass, WeightedLocalCoM(v))
            : -1f;
        bool massOk = !checkMassAndCoM || Math.Abs(rbMass - logMass) <= Math.Max(0.001, 0.001 * logMass);
        bool comOk = !checkMassAndCoM || (comErr >= 0f && comErr <= 0.005f);
        bool ok = IsWelded(v) && bodies == 1 && uncached == 0 && attachJ == 0 && unityJ == 0 &&
                  tfBad == 0 && colBad == 0 && massOk && comOk;
        Log("WELDED_CHECK " + label + " ok=" + ok + " parts=" + v.parts.Count + " bodies=" + bodies +
            " uncached=" + uncached + " attachJ=" + attachJ + " unityJ=" + unityJ +
            " tfBad=" + tfBad + " colBad=" + colBad + " mass=" + rbMass.ToString("F4") + "/" + logMass.ToString("F4") +
            " comErr=" + comErr.ToString("F5"));
        Check(ok, label + " welded invariant failed");
    }

    private IEnumerator CheckImpulseDrift(Vessel v, float maxAllowedDrift, string label)
    {
        Transform refT = v.rootPart.partTransform;
        Dictionary<uint, Vector3> startPos = new Dictionary<uint, Vector3>();
        foreach (Part p in v.parts)
            startPos[p.flightID] = refT.InverseTransformPoint(p.partTransform.position);

        if (v.rootPart.rb != null)
        {
            v.rootPart.rb.AddTorque(new Vector3(0.1f, 0.2f, 0.3f), ForceMode.Impulse);
            v.rootPart.rb.AddForce(Vector3.up * 0.2f, ForceMode.Impulse);
        }
        for (int i = 0; i < 70; i++) yield return Step;

        float maxDrift = 0f;
        string worstPart = "-";
        foreach (Part p in v.parts)
        {
            if (!startPos.ContainsKey(p.flightID)) continue;
            float d = Vector3.Distance(startPos[p.flightID], refT.InverseTransformPoint(p.partTransform.position));
            if (d > maxDrift) { maxDrift = d; worstPart = p.partInfo.name + "#" + p.flightID; }
        }
        Log("DRIFT_CHECK " + label + " maxDrift=" + maxDrift.ToString("F6") + " limit=" + maxAllowedDrift.ToString("F4") + " worst=" + worstPart);
        Check(maxDrift < maxAllowedDrift, label + " part drifted " + maxDrift + "m (limit " + maxAllowedDrift + "m, " + worstPart + ")");
    }

    private void Steer(FlightCtrlState state)
    {
        if (commandPitch != 0) state.pitch = commandPitch;
        if (commandYaw != 0) state.yaw = commandYaw;
    }

    private IEnumerator RunSteerHold(Vessel v, string label)
    {
        if (FlightGlobals.ActiveVessel != v) FlightGlobals.SetActiveVessel(v);
        for (int i = 0; i < 20; i++) yield return Step;
        Rigidbody r = v.rootPart.rb;
        v.ActionGroups.SetGroup(KSPActionGroup.SAS, true);
        v.ActionGroups.SetGroup(KSPActionGroup.RCS, true);
        double settledFuel = FuelAmount(v);
        float peak = 0f;
        v.OnFlyByWire += Steer;
        try
        {
            for (int i = 0; i < 750; i++)
            {
                commandPitch = i >= 25 && i < 43 ? 0.55f : i >= 60 && i < 78 ? -0.55f : 0f;
                commandYaw = i >= 120 && i < 138 ? 0.55f : i >= 155 && i < 173 ? -0.55f : 0f;
                yield return Step;
                if (i == 350) settledFuel = FuelAmount(v);
                if (i == 350 || i == 550 || i == 749)
                    Log("HOLD_SAMPLE " + label + " i=" + i + " av=" + r.angularVelocity.magnitude.ToString("F6") +
                        " vec=" + r.angularVelocity.ToString("F5"));
                if (i >= 350) peak = Mathf.Max(peak, r.angularVelocity.magnitude);
            }
        }
        finally
        {
            commandPitch = 0f; commandYaw = 0f;
            v.OnFlyByWire -= Steer;
        }
        double idleFuel = settledFuel - FuelAmount(v);
        Log("HOLD " + label + " peak=" + peak + " idleFuel=" + idleFuel);
        Check(peak < 0.01f && idleFuel < 0.05, label + " hold peak=" + peak + " idleFuel=" + idleFuel);
        v.ActionGroups.SetGroup(KSPActionGroup.RCS, false);
        v.ActionGroups.SetGroup(KSPActionGroup.SAS, false);
    }

    private static void EnsureDockingNodeTypes(ModuleDockingNode node, string defaultType)
    {
        if (node == null || node.nodeTypes == null) return;
        if (node.nodeTypes.Count == 0)
        {
            string t = !String.IsNullOrEmpty(node.nodeType) ? node.nodeType : defaultType;
            node.nodeType = t;
            node.nodeTypes.Add(t);
        }
    }

    private IEnumerator ApproachAndDock(Vessel mover, Part moverPortPart, Vessel target, Part targetPortPart, string label)
    {
        ModuleDockingNode dm = moverPortPart.FindModuleImplementing<ModuleDockingNode>();
        ModuleDockingNode dt = targetPortPart.FindModuleImplementing<ModuleDockingNode>();
        EnsureDockingNodeTypes(dm, "size2");
        EnsureDockingNodeTypes(dt, "size2");

        if (target.rootPart.rb != null) target.rootPart.rb.angularVelocity = Vector3.zero;
        if (mover.rootPart.rb != null) mover.rootPart.rb.angularVelocity = Vector3.zero;
        mover.SetRotation(Quaternion.FromToRotation(dm.nodeTransform.forward, -dt.nodeTransform.forward) * mover.transform.rotation);
        mover.Translate(dt.nodeTransform.position + dt.nodeTransform.forward * 0.55f - dm.nodeTransform.position);
        mover.ChangeWorldVelocity(target.rootPart.rb.velocity - mover.rootPart.rb.velocity - dt.nodeTransform.forward * 0.15f);
        Physics.SyncTransforms();

        for (int i = 0; i < 450 && moverPortPart.vessel != targetPortPart.vessel; i++)
        {
            if (i == 0 || i % 100 == 0)
            {
                float gap = Vector3.Distance(dm.nodeTransform.position, dt.nodeTransform.position);
                float dot = Vector3.Dot(dm.nodeTransform.forward, -dt.nodeTransform.forward);
                Log("DOCK_APPROACH " + label + " i=" + i + " gap=" + gap.ToString("F3") + " dot=" + dot.ToString("F3") +
                    " dm=" + dm.state + " dt=" + dt.state);
            }
            yield return Step;
        }
        Check(moverPortPart.vessel == targetPortPart.vessel, label + " captured");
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
        if (!Environment.GetCommandLineArgs().Contains("-trueweld-issue2-lab"))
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
            Log("NON_CONVERGENCE=" + nonConvergenceCount);
            Log("LOG_ERRORS=" + logErrors.Count);
            foreach (string err in logErrors.Take(20)) Log("LOG_ERR " + err);
            Log("FALLBACK_WARNINGS=" + fallbackWarnings.Count);
            Check(nonConvergenceCount == 0, "did not converge count=" + nonConvergenceCount);
            Check(logErrors.Count == 0, "in-flight log errors: " + logErrors.Count);
            Check(fallbackWarnings.Count == 0, "inertia fallback warnings: " + fallbackWarnings.Count);
            Check(executedScenarios == 4, "executedScenarios=" + executedScenarios);
            Log("DONE failures=" + failures + " executedScenarios=" + executedScenarios +
                " nonConvergence=" + nonConvergenceCount + " logErrors=" + logErrors.Count +
                " fallbackWarnings=" + fallbackWarnings.Count);
            if (running) Application.Quit();
        }
    }

    private IEnumerator RunBody()
    {
        SetEnabledSetting(true);

        // === SCENARIO 1: Docking two welded craft WITH autostruts (exact Issue #2 repro) ===
        executedScenarios++;
        Log("=== SCENARIO 1: dock_welded_with_autostruts ===");
        double probeMna = 10.0 / OrbitSma;
        List<ConfigNode> s1Vessels = new List<ConfigNode>
        {
            CreateOrbitalVessel("Issue2 Station", "Station", 0.0, BuildStationParts(70000100u)),
            CreateOrbitalVessel("Issue2 Probe", "Probe", probeMna, BuildProbeParts(70000200u))
        };
        yield return LoadGeneratedSave(s1Vessels, 0);

        Vessel station = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Issue2 Station");
        Vessel probe = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Issue2 Probe");
        yield return WaitForAutoWeld(station, 180, "s1_station");
        yield return WaitForAutoWeld(probe, 180, "s1_probe");
        AssertWeldedInvariant(station, "s1_station", true);
        AssertWeldedInvariant(probe, "s1_probe", true);

        int stationAutostruts = station.parts.Count(p => p.autoStrutMode != Part.AutoStrutMode.Off);
        int probeAutostruts = probe.parts.Count(p => p.autoStrutMode != Part.AutoStrutMode.Off);
        Log("S1_AUTOSTRUTS station=" + stationAutostruts + " probe=" + probeAutostruts);
        Check(stationAutostruts >= 6 && probeAutostruts >= 4, "s1 autostruts configured");

        Part pa = station.parts.Single(p => p.flightID == 70000103u);
        Part pb = probe.parts.Single(p => p.flightID == 70000203u);
        ModuleDockingNode da = pa.FindModuleImplementing<ModuleDockingNode>();
        ModuleDockingNode db = pb.FindModuleImplementing<ModuleDockingNode>();

        yield return ApproachAndDock(probe, pb, station, pa, "s1_dock1");
        if (pa.vessel == pb.vessel)
        {
            Vessel merged = pa.vessel;
            yield return WaitForAutoWeld(merged, 240, "s1_merged1");
            AssertWeldedInvariant(merged, "s1_merged1", true);
            Check(nonConvergenceCount == 0, "s1_merged1 zero non-convergence");
            yield return CheckImpulseDrift(merged, 0.001f, "s1_merged1");
            // Reset impulse drift residual torque before steering/hold test
        if (merged.rootPart.rb != null)
        {
            merged.rootPart.rb.angularVelocity = Vector3.zero;
        }
        yield return RunSteerHold(merged, "s1_merged1");

            // Undock
            da.Undock();
            for (int i = 0; i < 15; i++) yield return Step;
            Check(pa.vessel != pb.vessel, "s1 undocked");
            if (pa.vessel != pb.vessel)
            {
                station = pa.vessel;
                probe = pb.vessel;
                probe.Translate(da.nodeTransform.position + da.nodeTransform.forward * 5f - db.nodeTransform.position);
                probe.ChangeWorldVelocity(station.rootPart.rb.velocity - probe.rootPart.rb.velocity);
                Physics.SyncTransforms();

                yield return WaitForAutoWeld(station, 240, "s1_undocked_station");
                yield return WaitForAutoWeld(probe, 240, "s1_undocked_probe");
                AssertWeldedInvariant(station, "s1_undocked_station", false);
                AssertWeldedInvariant(probe, "s1_undocked_probe", false);

                // Redock (wait briefly for stock docking re-acquire cooldown)
                for (int i = 0; i < 60; i++) yield return Step;
                yield return ApproachAndDock(probe, pb, station, pa, "s1_redock");
                if (pa.vessel == pb.vessel)
                {
                    merged = pa.vessel;
                    yield return WaitForAutoWeld(merged, 240, "s1_redocked");
                    AssertWeldedInvariant(merged, "s1_redocked", false);
                    Check(nonConvergenceCount == 0, "s1_redocked zero non-convergence");
                }
            }
        }
        yield return new WaitForSecondsRealtime(2);

        // === SCENARIO 2: Staging radial boosters WITH autostruts + compound struts ===
        executedScenarios++;
        Log("=== SCENARIO 2: staging_boosters_with_autostruts ===");
        List<ConfigNode> s2Vessels = new List<ConfigNode>
        {
            CreateOrbitalVessel("Issue2 Booster", "Ship", 0.0, BuildBoosterParts(70000300u))
        };
        yield return LoadGeneratedSave(s2Vessels, 0);

        Vessel boosterShip = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Issue2 Booster");
        yield return WaitForAutoWeld(boosterShip, 180, "s2_pre_stage");
        AssertWeldedInvariant(boosterShip, "s2_pre_stage", false);

        Part coreRoot = boosterShip.parts.Single(p => p.flightID == 70000300u);
        Part bPosTank = boosterShip.parts.Single(p => p.flightID == 70000306u);
        Part bNegTank = boosterShip.parts.Single(p => p.flightID == 70000311u);
        List<ModuleAnchoredDecoupler> anchoredDecouplers = boosterShip.FindPartModulesImplementing<ModuleAnchoredDecoupler>();
        List<ModuleDecouple> decouplers = boosterShip.FindPartModulesImplementing<ModuleDecouple>();
        int strutCount = boosterShip.parts.Count(p => p.partInfo != null && p.partInfo.name == "strutConnector");
        int bAutostruts = boosterShip.parts.Count(p => p.autoStrutMode != Part.AutoStrutMode.Off);
        Log("S2_SETUP anchoredDecouplers=" + anchoredDecouplers.Count + " decouplers=" + decouplers.Count +
            " struts=" + strutCount + " autostruts=" + bAutostruts);
        Check(anchoredDecouplers.Count + decouplers.Count == 2, "s2 has 2 radial decouplers");
        Check(bAutostruts >= 6, "s2 autostruts configured");

        for (int i = 0; i < anchoredDecouplers.Count; i++) anchoredDecouplers[i].Decouple();
        for (int i = 0; i < decouplers.Count; i++) decouplers[i].Decouple();
        for (int i = 0; i < 40; i++) yield return Step;

        Vessel coreV = coreRoot.vessel;
        Vessel bPosV = bPosTank.vessel;
        Vessel bNegV = bNegTank.vessel;
        Check(coreV != null && bPosV != null && bNegV != null, "s2 all 3 vessels alive");
        Check(coreV != bPosV && coreV != bNegV && bPosV != bNegV, "s2 split into 3 distinct vessels");
        if (coreV != null && bPosV != null && bNegV != null &&
            coreV != bPosV && coreV != bNegV && bPosV != bNegV)
        {
            yield return WaitForAutoWeld(coreV, 240, "s2_core");
            yield return WaitForAutoWeld(bPosV, 240, "s2_booster_pos");
            yield return WaitForAutoWeld(bNegV, 240, "s2_booster_neg");
            AssertWeldedInvariant(coreV, "s2_core", false);
            AssertWeldedInvariant(bPosV, "s2_booster_pos", false);
            AssertWeldedInvariant(bNegV, "s2_booster_neg", false);
            Check(nonConvergenceCount == 0, "s2 zero non-convergence");
        }
        yield return new WaitForSecondsRealtime(2);

        // === SCENARIO 3: Stray uncached Rigidbody recovery in DemotePreparedParts ===
        executedScenarios++;
        Log("=== SCENARIO 3: stray_uncached_rb_recovery ===");
        List<ConfigNode> s3Vessels = new List<ConfigNode>
        {
            CreateOrbitalVessel("Issue2 Station", "Station", 0.0, BuildStationParts(70000400u))
        };
        yield return LoadGeneratedSave(s3Vessels, 0);

        Vessel s3 = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Issue2 Station");
        yield return WaitForAutoWeld(s3, 180, "s3_initial");
        AssertWeldedInvariant(s3, "s3_initial", false);

        Part strayPart = s3.parts.FirstOrDefault(p =>
            p != s3.rootPart && p.rb == null && p.PhysicsSignificance != 1 &&
            p.physicalSignificance == Part.PhysicalSignificance.NONE);
        if (strayPart == null)
        {
            strayPart = s3.parts.FirstOrDefault(p =>
                p != s3.rootPart && p.rb == null &&
                p.physicalSignificance == Part.PhysicalSignificance.NONE);
        }
        Check(strayPart != null, "s3 found demoted non-root part");
        if (strayPart != null)
        {
            strayPart.gameObject.AddComponent<Rigidbody>();
            int preBodies = CountBodies(s3);
            int preUncached = CountUncachedBodies(s3);
            Log("S3_INJECTED part=" + strayPart.partInfo.name + "#" + strayPart.flightID +
                " bodies=" + preBodies + " uncached=" + preUncached);
            Check(preBodies == 2 && preUncached == 1, "s3 stray rb injected (2/1) got " + preBodies + "/" + preUncached);

            yield return InvokeWeld(s3);
            for (int i = 0; i < 15; i++) yield return Step;

            AssertWeldedInvariant(s3, "s3_recovered", false);
            Check(nonConvergenceCount == 0, "s3 zero non-convergence");
        }
        yield return new WaitForSecondsRealtime(2);

        // === SCENARIO 4: Non-convergence fallback / RestoreStockPhysics(..., force: true) ===
        executedScenarios++;
        Log("=== SCENARIO 4: restore_stock_physics_force ===");
        List<ConfigNode> s4Vessels = new List<ConfigNode>
        {
            CreateOrbitalVessel("Issue2 Station", "Station", 0.0, BuildStationParts(70000500u))
        };
        yield return LoadGeneratedSave(s4Vessels, 0);

        Vessel s4 = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Issue2 Station");
        yield return WaitForAutoWeld(s4, 180, "s4_initial");
        AssertWeldedInvariant(s4, "s4_initial", false);

        Part s4StrayPart = s4.parts.FirstOrDefault(p =>
            p != s4.rootPart && p.rb == null && p.PhysicsSignificance != 1 &&
            p.physicalSignificance == Part.PhysicalSignificance.NONE);
        Check(s4StrayPart != null, "s4 found demoted physical non-root part");
        if (s4StrayPart != null)
        {
            s4StrayPart.gameObject.AddComponent<Rigidbody>();
            int preBodies = CountBodies(s4);
            int preUncached = CountUncachedBodies(s4);
            int preAttachJ = CountAttachJoints(s4);
            Log("S4_PRE_RESTORE bodies=" + preBodies + " uncached=" + preUncached + " attachJ=" + preAttachJ);
            Check(preBodies > 1 && preUncached == 1 && preAttachJ == 0, "s4 simulated failed mid-weld state");

            bool restored = InvokeRestoreStockPhysics(s4, "test fallback", true);
            Log("S4_RESTORE_RETURNED=" + restored);
            Check(restored, "s4 RestoreStockPhysics returned true");

            for (int i = 0; i < 30; i++) yield return Step;

            bool welded = IsWelded(s4);
            int bodies = CountBodies(s4);
            int uncached = CountUncachedBodies(s4);
            int attachJ = CountAttachJoints(s4);
            int demoted = CountDemotedPhysical(s4);
            int worldJ = CountWorldAnchoredJoints(s4);
            int brokenPhysical = s4.parts.Count(p => p != s4.rootPart && p.rb != null && (p.attachJoint == null || p.attachJoint.joints.Count == 0));
            int promotedPhysicsless = s4.parts.Count(p => p != s4.rootPart && p.PhysicsSignificance == 1 && (p.rb != null || p.GetComponent<Rigidbody>() != null));

            Log("STOCK_CHECK s4_restored parts=" + s4.parts.Count + " welded=" + welded +
                " bodies=" + bodies + " attachJ=" + attachJ + " diff=" + (bodies - attachJ) +
                " uncached=" + uncached + " demotedPhys=" + demoted +
                " worldAnchoredJ=" + worldJ + " brokenPhys=" + brokenPhysical +
                " promotedPhysicsless=" + promotedPhysicsless);

            Check(!welded, "s4 should be unwelded");
            Check(bodies - attachJ == 1, "s4 bodies-attachJ=" + (bodies - attachJ));
            Check(uncached == 0, "s4 uncached=" + uncached);
            Check(demoted == 0, "s4 demotedPhysical=" + demoted);
            Check(worldJ == 0, "s4 worldAnchoredJoints=" + worldJ);
            Check(brokenPhysical == 0, "s4 brokenPhysical=" + brokenPhysical);
            Check(promotedPhysicsless == 0, "s4 promotedPhysicsless=" + promotedPhysicsless);

            yield return CheckImpulseDrift(s4, 0.05f, "s4_restored");
        }
    }
}
