using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;

// Local Issue #1 reproduction and regression test. Never include in distribution.
[KSPAddon(KSPAddon.Startup.MainMenu, true)]
public class Issue1Lab : MonoBehaviour
{
    private const string Folder = "TrueWeldLab";
    private static readonly WaitForFixedUpdate Step = new WaitForFixedUpdate();

    private int failures;
    private int executedScenarios;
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
        Debug.Log("[Issue1Lab] " + msg);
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
                 stackTrace.IndexOf("AudioMultiPooledFX", StringComparison.Ordinal) >= 0))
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

    private IEnumerator LoadFixture(string name)
    {
        HighLogic.SaveFolder = Folder;
        Game g = GamePersistence.LoadGame(name, Folder, true, false);
        if (g == null) throw new Exception("Failed to load fixture: " + name);
        // Legacy Issue #1 fixtures used roverWheel2, which is now supported by
        // multi-island welding. Ensure KerbalSeat (seatExternalCmd, still
        // intentionally ineligible) is tested instead.
        if (name == "issue1-fixture" || name == "issue1-grapple-fixture")
        {
            ReplaceLegacyWheelWithSeat(g);
        }
        g.startScene = GameScenes.FLIGHT;
        HighLogic.CurrentGame = g;
        g.Start();
        yield return new WaitForSecondsRealtime(4);
        while (!FlightGlobals.ready || FlightGlobals.ActiveVessel == null || FlightGlobals.ActiveVessel.packed)
            yield return null;
        if (HighLogic.SaveFolder != Folder) throw new Exception("Wrong save folder: " + HighLogic.SaveFolder);
        for (int i = 0; i < 15; i++) yield return Step;
    }

    private static void ReplaceLegacyWheelWithSeat(Game g)
    {
        if (g == null || g.flightState == null || g.flightState.protoVessels == null) return;
        for (int i = 0; i < g.flightState.protoVessels.Count; i++)
        {
            ProtoVessel pv = g.flightState.protoVessels[i];
            if (pv == null || pv.vesselName != "Docking Test B") continue;
            for (int j = 0; j < pv.protoPartSnapshots.Count; j++)
            {
                ProtoPartSnapshot pps = pv.protoPartSnapshots[j];
                if (pps != null && pps.partName == "roverWheel2")
                {
                    pps.partName = "seatExternalCmd";
                    pps.partInfo = PartLoader.getPartInfoByName("seatExternalCmd");
                    pps.mass = 0.05f;
                    pps.modules.Clear();
                    ConfigNode mod = new ConfigNode("MODULE");
                    mod.AddValue("name", "KerbalSeat");
                    mod.AddValue("isEnabled", "True");
                    pps.modules.Add(new ProtoPartModuleSnapshot(mod));
                    Log("Replaced legacy roverWheel2 with seatExternalCmd on Docking Test B");
                }
            }
        }
    }

    private IEnumerator WaitForAutoWeld(Vessel v, int maxSteps, string label)
    {
        int steps = 0;
        while (steps < maxSteps)
        {
            if (v != null && IsWelded(v) && CountBodies(v) == 1 && CountUnityJoints(v) == 0) break;
            yield return Step;
            steps++;
        }
        Log("WAIT_WELD " + label + " steps=" + steps + " welded=" + (v != null && IsWelded(v)) + " bodies=" + (v != null ? CountBodies(v) : -1));
        Check(steps < maxSteps, label + " auto-weld timed out");
    }

    private void AssertWeldedInvariant(Vessel v, string label)
    {
        int bodies = CountBodies(v);
        int uncached = CountUncachedBodies(v);
        int attachJ = CountAttachJoints(v);
        int unityJ = CountUnityJoints(v);
        int tfBad = CountTransformMismatches(v);
        int colBad = CountColliderMismatches(v);
        double logMass = LogicalMass(v);
        double rbMass = v.rootPart.rb.mass;
        float comErr = Vector3.Distance(v.rootPart.rb.centerOfMass, WeightedLocalCoM(v));
        bool ok = IsWelded(v) && bodies == 1 && uncached == 0 && attachJ == 0 && unityJ == 0 &&
                  tfBad == 0 && colBad == 0 && Math.Abs(rbMass - logMass) <= Math.Max(0.001, 0.001 * logMass) && comErr <= 0.005f;
        Log("WELDED_CHECK " + label + " ok=" + ok + " parts=" + v.parts.Count + " bodies=" + bodies +
            " uncached=" + uncached + " attachJ=" + attachJ + " unityJ=" + unityJ +
            " tfBad=" + tfBad + " colBad=" + colBad + " mass=" + rbMass.ToString("F4") + "/" + logMass.ToString("F4") +
            " comErr=" + comErr.ToString("F5"));
        Check(ok, label + " welded invariant failed");
    }

    private IEnumerator AssertRestoredStockIntegrity(Vessel merged, Part pa, Part pb, string label)
    {
        for (int i = 0; i < 30; i++) yield return Step;
        bool welded = IsWelded(merged);
        int bodies = CountBodies(merged);
        int uncached = CountUncachedBodies(merged);
        int attachJ = CountAttachJoints(merged);
        int demoted = CountDemotedPhysical(merged);
        int worldJ = CountWorldAnchoredJoints(merged);
        int brokenPhysical = merged.parts.Count(p => p != merged.rootPart && p.rb != null && (p.attachJoint == null || p.attachJoint.joints.Count == 0));
        int promotedPhysicsless = merged.parts.Count(p => p != merged.rootPart && p.PhysicsSignificance == 1 && (p.rb != null || p.GetComponent<Rigidbody>() != null));

        Log("STOCK_CHECK " + label + " parts=" + merged.parts.Count + " welded=" + welded +
            " bodies=" + bodies + " attachJ=" + attachJ + " diff=" + (bodies - attachJ) +
            " uncached=" + uncached + " demotedPhys=" + demoted +
            " worldAnchoredJ=" + worldJ + " brokenPhys=" + brokenPhysical +
            " promotedPhysicsless=" + promotedPhysicsless);

        Check(!welded, label + " should be unwelded");
        Check(demoted == 0, label + " demotedPhysical=" + demoted);
        Check(uncached == 0, label + " uncachedBodies=" + uncached);
        Check(bodies - attachJ == 1, label + " bodies-attachJ=" + (bodies - attachJ) + " (" + bodies + "/" + attachJ + ")");
        Check(worldJ == 0, label + " worldAnchoredJoints=" + worldJ);
        Check(brokenPhysical == 0, label + " brokenPhysical=" + brokenPhysical);
        Check(promotedPhysicsless == 0, label + " promotedPhysicsless=" + promotedPhysicsless);

        // Record relative positions of ALL parts in the merged vessel before impulse
        Transform refT = merged.rootPart.partTransform;
        Dictionary<uint, Vector3> startPos = new Dictionary<uint, Vector3>();
        foreach (Part p in merged.parts)
            startPos[p.flightID] = refT.InverseTransformPoint(p.partTransform.position);

        if (merged.rootPart.rb != null)
        {
            merged.rootPart.rb.AddTorque(new Vector3(0.1f, 0.2f, 0.3f), ForceMode.Impulse);
            merged.rootPart.rb.AddForce(Vector3.up * 0.2f, ForceMode.Impulse);
        }
        for (int i = 0; i < 70; i++) yield return Step;

        float maxDrift = 0f;
        string worstPart = "-";
        foreach (Part p in merged.parts)
        {
            if (!startPos.ContainsKey(p.flightID)) continue;
            float d = Vector3.Distance(startPos[p.flightID], refT.InverseTransformPoint(p.partTransform.position));
            if (d > maxDrift) { maxDrift = d; worstPart = p.partInfo.name + "#" + p.flightID; }
        }
        Log("DRIFT_CHECK " + label + " maxDrift=" + maxDrift.ToString("F5") + " worst=" + worstPart);
        Check(maxDrift < 0.05f, label + " part drifted " + maxDrift + "m (" + worstPart + ")");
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

    private IEnumerator Start()
    {
        if (!Environment.GetCommandLineArgs().Contains("-trueweld-issue1-lab"))
            yield break;
        running = true;
        DontDestroyOnLoad(gameObject);
        Application.logMessageReceived += OnLogMessage;
        inTestPhase = true;
        yield return new WaitForSecondsRealtime(2);

        try
        {
            SetEnabledSetting(true);

            // === SCENARIO 1: Forward dock (welded A -> ineligible B w/ seatExternalCmd) ===
            executedScenarios++;
            Log("=== SCENARIO 1: forward_dock_ineligible ===");
            yield return LoadFixture("issue1-fixture");
            Vessel a = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Docking Test A");
            Vessel b = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Docking Test B");
            yield return WaitForAutoWeld(a, 120, "s1_A");
            AssertWeldedInvariant(a, "s1_A");
            Check(b.FindPartModulesImplementing<KerbalSeat>().Count > 0, "s1_B has KerbalSeat (seatExternalCmd)");
            Check(!IsWelded(b) && CountBodies(b) == 4 && CountAttachJoints(b) == 3, "s1_B stock unwelded (4/3)");
            Part pa = a.parts.Single(x => x.flightID == 3465682425u);
            Part pb = b.parts.Single(x => x.flightID == 4034092964u);
            ModuleDockingNode da = pa.FindModuleImplementing<ModuleDockingNode>();
            ModuleDockingNode db = pb.FindModuleImplementing<ModuleDockingNode>();
            a.SetRotation(Quaternion.FromToRotation(da.nodeTransform.forward, -db.nodeTransform.forward) * a.transform.rotation);
            a.Translate(db.nodeTransform.position + db.nodeTransform.forward * 0.55f - da.nodeTransform.position);
            a.ChangeWorldVelocity(b.rootPart.rb.velocity - a.rootPart.rb.velocity - db.nodeTransform.forward * 0.15f);
            Physics.SyncTransforms();
            for (int i = 0; i < 450 && pa.vessel != pb.vessel; i++) yield return Step;
            Check(pa.vessel == pb.vessel, "s1 captured");
            if (pa.vessel == pb.vessel)
            {
                yield return AssertRestoredStockIntegrity(pa.vessel, pa, pb, "s1_merged");
                da.Undock();
                for (int i = 0; i < 10; i++) yield return Step;
                Check(pa.vessel != pb.vessel, "s1 undocked");
                if (pa.vessel != pb.vessel)
                {
                    a = pa.vessel; b = pb.vessel;
                    a.Translate(db.nodeTransform.position + db.nodeTransform.forward * 4f - da.nodeTransform.position);
                    a.ChangeWorldVelocity(b.rootPart.rb.velocity - a.rootPart.rb.velocity);
                    yield return WaitForAutoWeld(a, 120, "s1_post_undock_A");
                    AssertWeldedInvariant(a, "s1_post_undock_A");
                    Check(!IsWelded(b) && CountBodies(b) == 4 && CountAttachJoints(b) == 3 && CountUncachedBodies(b) == 0, "s1_post_undock_B stock intact");
                    yield return RunSteerHold(a, "s1_post_undock_A");
                }
            }
            yield return new WaitForSecondsRealtime(3);

            // === SCENARIO 2: Reverse dock (ineligible B active -> welded A) ===
            executedScenarios++;
            Log("=== SCENARIO 2: reverse_dock_ineligible ===");
            yield return LoadFixture("issue1-fixture");
            a = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Docking Test A");
            b = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Docking Test B");
            yield return WaitForAutoWeld(a, 120, "s2_A");
            AssertWeldedInvariant(a, "s2_A");
            FlightGlobals.SetActiveVessel(b);
            for (int i = 0; i < 15; i++) yield return Step;
            pa = a.parts.Single(x => x.flightID == 3465682425u);
            pb = b.parts.Single(x => x.flightID == 4034092964u);
            da = pa.FindModuleImplementing<ModuleDockingNode>();
            db = pb.FindModuleImplementing<ModuleDockingNode>();
            b.SetRotation(Quaternion.FromToRotation(db.nodeTransform.forward, -da.nodeTransform.forward) * b.transform.rotation);
            b.Translate(da.nodeTransform.position + da.nodeTransform.forward * 0.55f - db.nodeTransform.position);
            b.ChangeWorldVelocity(a.rootPart.rb.velocity - b.rootPart.rb.velocity - da.nodeTransform.forward * 0.15f);
            Physics.SyncTransforms();
            for (int i = 0; i < 450 && pa.vessel != pb.vessel; i++) yield return Step;
            Check(pa.vessel == pb.vessel, "s2 captured");
            if (pa.vessel == pb.vessel)
            {
                yield return AssertRestoredStockIntegrity(pa.vessel, pa, pb, "s2_merged");
                db.Undock();
                for (int i = 0; i < 10; i++) yield return Step;
                Check(pa.vessel != pb.vessel, "s2 undocked");
                if (pa.vessel != pb.vessel)
                {
                    a = pa.vessel; b = pb.vessel;
                    b.Translate(da.nodeTransform.position + da.nodeTransform.forward * 4f - db.nodeTransform.position);
                    b.ChangeWorldVelocity(a.rootPart.rb.velocity - b.rootPart.rb.velocity);
                    yield return WaitForAutoWeld(a, 120, "s2_post_undock_A");
                    AssertWeldedInvariant(a, "s2_post_undock_A");
                    Check(!IsWelded(b) && CountBodies(b) == 4 && CountAttachJoints(b) == 3 && CountUncachedBodies(b) == 0, "s2_post_undock_B stock intact");
                }
            }
            yield return new WaitForSecondsRealtime(3);

            // === SCENARIO 3: Cross-vessel Klaw grapple (welded A w/ Klaw -> ineligible B w/ seatExternalCmd) ===
            executedScenarios++;
            Log("=== SCENARIO 3: grapple_ineligible ===");
            yield return LoadFixture("issue1-grapple-fixture");
            a = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Docking Test A");
            b = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Docking Test B");
            yield return WaitForAutoWeld(a, 120, "s3_A");
            AssertWeldedInvariant(a, "s3_A");
            pa = a.parts.Single(x => x.flightID == 3465682425u);
            pb = b.parts.Single(x => x.flightID == 4034092964u);
            ModuleGrappleNode grapple = pa.FindModuleImplementing<ModuleGrappleNode>();
            Check(grapple != null, "s3 found grapple");
            if (grapple != null)
            {
                a.SetRotation(Quaternion.FromToRotation(grapple.nodeTransform.forward, -pb.partTransform.up) * a.transform.rotation);
                a.Translate(pb.partTransform.position + pb.partTransform.up * 0.55f - grapple.nodeTransform.position);
                a.ChangeWorldVelocity(b.rootPart.rb.velocity - a.rootPart.rb.velocity - pb.partTransform.up * 0.25f);
                Physics.SyncTransforms();
                for (int i = 0; i < 450 && pa.vessel != pb.vessel; i++) yield return Step;
                Check(pa.vessel == pb.vessel, "s3 captured");
                if (pa.vessel == pb.vessel)
                {
                    yield return AssertRestoredStockIntegrity(pa.vessel, pa, pb, "s3_merged");
                    grapple.Release();
                    for (int i = 0; i < 5; i++) yield return Step;
                    Check(pa.vessel != pb.vessel, "s3 released");
                    if (pa.vessel != pb.vessel)
                    {
                        a = pa.vessel; b = pb.vessel;
                        a.Translate(pb.partTransform.position + pb.partTransform.up * 4f - grapple.nodeTransform.position);
                        a.ChangeWorldVelocity(b.rootPart.rb.velocity - a.rootPart.rb.velocity);
                        yield return WaitForAutoWeld(a, 120, "s3_post_release_A");
                        AssertWeldedInvariant(a, "s3_post_release_A");
                        Check(!IsWelded(b) && CountBodies(b) == 4 && CountAttachJoints(b) == 3 && CountUncachedBodies(b) == 0, "s3_post_release_B stock intact");
                    }
                }
            }
            yield return new WaitForSecondsRealtime(3);

            // === SCENARIO 4: Dock while Enabled == false ===
            executedScenarios++;
            Log("=== SCENARIO 4: dock_while_disabled ===");
            yield return LoadFixture("fixture");
            a = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Docking Test A");
            b = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Docking Test B");
            yield return WaitForAutoWeld(a, 120, "s4_A");
            yield return WaitForAutoWeld(b, 120, "s4_B");
            SetEnabledSetting(false);
            pa = a.parts.Single(x => x.flightID == 3465682425u);
            pb = b.parts.Single(x => x.flightID == 4034092964u);
            da = pa.FindModuleImplementing<ModuleDockingNode>();
            db = pb.FindModuleImplementing<ModuleDockingNode>();
            a.SetRotation(Quaternion.FromToRotation(da.nodeTransform.forward, -db.nodeTransform.forward) * a.transform.rotation);
            a.Translate(db.nodeTransform.position + db.nodeTransform.forward * 0.55f - da.nodeTransform.position);
            a.ChangeWorldVelocity(b.rootPart.rb.velocity - a.rootPart.rb.velocity - db.nodeTransform.forward * 0.15f);
            Physics.SyncTransforms();
            for (int i = 0; i < 450 && pa.vessel != pb.vessel; i++) yield return Step;
            Check(pa.vessel == pb.vessel, "s4 captured");
            if (pa.vessel == pb.vessel)
            {
                yield return AssertRestoredStockIntegrity(pa.vessel, pa, pb, "s4_merged");
            }
            SetEnabledSetting(true);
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
            Check(executedScenarios == 4, "executedScenarios=" + executedScenarios);
            Log("DONE failures=" + failures + " executedScenarios=" + executedScenarios);
            if (HighLogic.SaveFolder == Folder) Application.Quit();
        }
    }
}
