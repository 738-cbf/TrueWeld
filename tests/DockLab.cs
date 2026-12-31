using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using UnityEngine;

// Local integration test only. Never include in distribution.
[KSPAddon(KSPAddon.Startup.MainMenu, true)]
public class DockLab : MonoBehaviour
{
    const string Folder = "TrueWeldLab";
    int failures;
    bool running;
    void Check(bool ok, string message)
    {
        if (ok)
            return;
        failures++;
        Log("FAIL " + message);
    }
    bool Compound(Vessel v, int parts)
    {
        var root = v.rootPart.rb;
        return root != null && v.parts.Count == parts &&
               v.parts.Count(x => x.GetComponent<Rigidbody>() != null) == 1 &&
               v.parts.All(x => x.attachJoint == null && x.rb == x.GetComponent<Rigidbody>()) &&
               !root.GetComponentsInChildren<Joint>(true).Any() &&
               v.parts.SelectMany(x => x.GetPartColliders())
                   .Where(c => c.enabled && c.gameObject.activeInHierarchy)
                   .All(c => c.attachedRigidbody == root) &&
               Math.Abs(root.mass - v.parts.Sum(x => x.mass + x.resourceMass)) < 0.001f;
    }
    static void Log(string s)
    {
        Debug.Log("[DockLab] " + s);
    }
    static WaitForFixedUpdate Step = new WaitForFixedUpdate();
    static void Translate(FlightCtrlState state)
    {
        state.X = 0.7f;
    }
    static double Fuel(Vessel v)
    {
        return v.parts.SelectMany(p => p.Resources.Cast<PartResource>())
            .Where(r => r.resourceName == "MonoPropellant")
            .Sum(r => r.amount);
    }
    static string Body(Rigidbody b)
    {
        return b == null ? "-" : b.name + "#" + b.GetInstanceID();
    }
    static void Report(string phase, Part p, Part q)
    {
        var v = p.vessel;
        var r = v.rootPart.rb;
        var bodies = v.parts.SelectMany(x => x.GetComponents<Rigidbody>()).ToArray();
        var colliders = v.parts.SelectMany(x => x.GetPartColliders())
                            .Where(c => c.enabled && c.gameObject.activeInHierarchy)
                            .ToArray();
        Log(phase + " " + v.vesselName + " parts=" + v.parts.Count + " root=" + Body(r) +
            " components=" + bodies.Length + " uncached=" +
            String.Join(",", v.parts.Where(x => x.GetComponent<Rigidbody>() != x.rb)
                                 .Select(x => Body(x.GetComponent<Rigidbody>()))
                                 .ToArray()) +
            " ports=" + Body(p.GetComponent<Rigidbody>()) + "/" + Body(q.GetComponent<Rigidbody>()) +
            " owners=" +
            String.Join(",", colliders.GroupBy(c => Body(c.attachedRigidbody))
                                 .Select(g => g.Key + "x" + g.Count())
                                 .ToArray()) +
            " spin=" + (r == null ? -1 : r.angularVelocity.magnitude));
    }
    void Merged(GameEvents.FromToAction<Part, Part> e)
    {
        Report("coupleComplete", e.from, e.to);
    }
    void Merging(GameEvents.FromToAction<Part, Part> e)
    {
        Report("beforeCouple", e.from, e.to);
    }
    void Update()
    {
        if (running && HighLogic.SaveFolder == Folder &&
            System.IO.File.Exists(KSPUtil.ApplicationRootPath + "saves/" + Folder + "/stop.lab"))
            Application.Quit();
    }
    IEnumerator Weld(Vessel vessel)
    {
        var controller = FindObjectOfType<RuntimeWeldPrototype.RuntimeWeldController>();
        var method = controller.GetType().GetMethod("Weld", BindingFlags.NonPublic | BindingFlags.Instance);
        yield return StartCoroutine((IEnumerator)method.Invoke(controller, new object[] { vessel }));
    }

    float commandPitch, commandYaw;
    void Steer(FlightCtrlState state)
    {
        if (commandPitch != 0) state.pitch = commandPitch;
        if (commandYaw != 0) state.yaw = commandYaw;
    }

    IEnumerator Hold(Vessel v, int run, int cycle)
    {
        if (FlightGlobals.ActiveVessel != v)
            FlightGlobals.SetActiveVessel(v);
        for (int i = 0; i < 25; i++) yield return Step;
        var r = v.rootPart.rb;
        string tag = "run=" + run + " cycle=" + cycle + " " + v.vesselName;
        foreach (var part in v.parts.Where(p=>p.rb!=null))
            Log("component " + tag + " " + part.name + " mass=" + part.rb.mass +
                " offset=" + v.ReferenceTransform.InverseTransformPoint(part.rb.worldCenterOfMass).ToString("F4") +
                " inertia=" + part.rb.inertiaTensor.ToString("F5") +
                " rotation=" + (Quaternion.Inverse(v.ReferenceTransform.rotation)*part.rb.rotation*part.rb.inertiaTensorRotation).eulerAngles);
        Check(FlightGlobals.ActiveVessel == v, tag + " focus");
        v.ActionGroups.SetGroup(KSPActionGroup.SAS, true);
        v.ActionGroups.SetGroup(KSPActionGroup.RCS, true);
        var initial = Fuel(v);
        double settled = initial;
        float peak = 0, sum = 0;
        var sas = v.Autopilot.SAS;
        var torque = sas.GetType().GetField("torqueVector", BindingFlags.NonPublic | BindingFlags.Instance);
        float pitchPeak = 0, yawPeak = 0, pitchReverse = 0, yawReverse = 0;
        var heading = v.ReferenceTransform.rotation;
        float pitchAngle = 0, yawAngle = 0;
        v.OnFlyByWire += Steer;
        try
        {
        for (int i = 0; i < 750; i++)
        {
            commandPitch = i >= 25 && i < 43 ? 0.55f : i >= 60 && i < 78 ? -0.55f : 0;
            commandYaw = i >= 120 && i < 138 ? 0.55f : i >= 155 && i < 173 ? -0.55f : 0;
            if (i == 120) heading = v.ReferenceTransform.rotation;
            yield return Step;
            var w = r.angularVelocity;
            var local = v.ReferenceTransform.InverseTransformDirection(w);
            if (i == 42) { pitchPeak = local.x; pitchAngle = Quaternion.Angle(heading,v.ReferenceTransform.rotation); }
            if (i == 77) pitchReverse = local.x;
            if (i == 137) { yawPeak = local.z; yawAngle = Quaternion.Angle(heading,v.ReferenceTransform.rotation); }
            if (i == 172) yawReverse = local.z;
            if (i == 350) settled = Fuel(v);
            if (i >= 350)
            {
                peak = Mathf.Max(peak, w.magnitude);
                sum += w.sqrMagnitude;
            }
            if (i==0 || (i>=25 && i<32) || i==200 || i==400 || i==599)
                Log("sample " + tag + " i=" + i + " w=" + v.ReferenceTransform.InverseTransformDirection(w).ToString("F5") +
                    " ksp=" + v.angularVelocity.ToString("F5") + " input=" + v.ctrlState.pitch + "," + v.ctrlState.roll + "," + v.ctrlState.yaw +
                    " moi=" + v.MOI.ToString("F4") + " rbI=" + r.inertiaTensor.ToString("F4") +
                    " tq=" + torque.GetValue(sas) + " fuel=" + Fuel(v));
            Check(FlightGlobals.ActiveVessel == v && v.ActionGroups[KSPActionGroup.RCS] &&
                  v.ActionGroups[KSPActionGroup.SAS], tag + " controls");
        }
        }
        finally
        {
            v.OnFlyByWire -= Steer;
        }
        Log("STEER " + tag + " pitch=" + pitchPeak + "/" + pitchReverse + " yaw=" + yawPeak + "/" + yawReverse +
            " degrees=" + pitchAngle + "/" + yawAngle);
        Check(pitchPeak*pitchReverse < -0.01f && yawPeak*yawReverse < -0.01f &&
              pitchAngle > 3 && yawAngle > 3, tag + " pitch/yaw response");
        var idle = settled - Fuel(v);
        Log("HOLD " + tag + " peak=" + peak + " rms=" + Mathf.Sqrt(sum/400) + " idleFuel=" + idle + " totalFuel=" + (initial-Fuel(v)));
        Check(v.ActionGroups[KSPActionGroup.SAS] && v.ActionGroups[KSPActionGroup.RCS] &&
              peak < 0.01f && idle < 0.05, tag + " SAS/RCS hold");
        v.ActionGroups.SetGroup(KSPActionGroup.RCS, false);
        v.ActionGroups.SetGroup(KSPActionGroup.SAS, false);
    }

    IEnumerator Start()
    {
        if (!Environment.GetCommandLineArgs().Contains("-trueweld-lab"))
            yield break;
        running = true;
        DontDestroyOnLoad(gameObject);
        yield return new WaitForSecondsRealtime(2);
        bool focused = Environment.GetCommandLineArgs().Contains("-hold-only");
        foreach (int run in focused ? new[] {4} : new[] {0, 4, 1, 2, 3})
        {
            Log("Loading run " + run);
            HighLogic.SaveFolder = Folder;
            Game g = GamePersistence.LoadGame("fixture", Folder, true, false);
            if (g == null || g.flightState.activeVesselIdx != 10)
                throw new Exception("Bad fixture");
            g.startScene = GameScenes.FLIGHT;
            HighLogic.CurrentGame = g;
            g.Start();
            yield return new WaitForSecondsRealtime(4);
            while (!FlightGlobals.ready || FlightGlobals.ActiveVessel == null ||
                   FlightGlobals.ActiveVessel.packed)
                yield return null;
            if (HighLogic.SaveFolder != Folder)
                throw new Exception("Wrong save");
            var a = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Docking Test A");
            var b = FlightGlobals.VesselsLoaded.Single(x => x.vesselName == "Docking Test B");
            if (a.parts.Count != 15 || b.parts.Count != 15 || b.packed)
                throw new Exception("Wrong craft");
            var pa = a.parts.Single(x => x.flightID == 3465682425u);
            var pb = b.parts.Single(x => x.flightID == 4034092964u);
            var da = pa.FindModuleImplementing<ModuleDockingNode>();
            var db = pb.FindModuleImplementing<ModuleDockingNode>();
            foreach (var v in new[] { a, b })
            {
                v.ActionGroups.SetGroup(KSPActionGroup.SAS, false);
                v.ActionGroups.SetGroup(KSPActionGroup.RCS, false);
                if (run == 1 || (run == 2 && v == a) || (run == 3 && v == b))
                {
                    yield return Weld(v);
                }
            }
            yield return Step;
            GameEvents.onPartCoupleComplete.Add(Merged);
            GameEvents.onPartCouple.Add(Merging);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var na = da.nodeTransform;
                var nb = db.nodeTransform;
                foreach (var v in new[] { a, b })
                    foreach (var x in v.parts)
                        if (x.rb != null)
                            x.rb.angularVelocity = Vector3.zero;
                a.SetRotation(Quaternion.FromToRotation(na.forward, -nb.forward) * a.transform.rotation);
                a.Translate(nb.position + nb.forward * 0.55f - na.position);
                a.ChangeWorldVelocity(b.rootPart.rb.velocity - a.rootPart.rb.velocity - nb.forward * 0.15f);
                Physics.SyncTransforms();
                Report("approach", pa, pb);
                Log("gap=" + Vector3.Distance(na.position, nb.position) +
                    " dot=" + Vector3.Dot(na.forward, nb.forward) + " states=" + da.state + "/" + db.state);
                for (int i = 0; i < 450 && pa.vessel != pb.vessel; i++)
                {
                    if (i % 75 == 0)
                        Log("gap=" + Vector3.Distance(na.position, nb.position) + " states=" + da.state + "/" +
                            db.state);
                    yield return Step;
                }
                if (pa.vessel != pb.vessel)
                {
                    Check(false, "capture timeout");
                    break;
                }
                for (int i = 0; i < 55; i++)
                    yield return Step;
                if (run == 4 && attempt == 0) yield return Weld(pa.vessel);
                Report("settled", pa, pb);
                if (run > 0)
                    Check(Compound(pa.vessel, 30), "merged structure");
                var root = pa.vessel.rootPart.rb;
                var start = root.transform.InverseTransformPoint(pa.partTransform.position);
                root.AddTorque(new Vector3(0.1f, 0.2f, 0.3f), ForceMode.Impulse);
                root.AddForce(Vector3.up * 0.2f, ForceMode.Impulse);
                for (int i = 0; i < 70; i++)
                    yield return Step;
                Report("motion", pa, pb);
                {
                    var merged = pa.vessel;
                    var fuel = Fuel(merged);
                    merged.ActionGroups.SetGroup(KSPActionGroup.RCS, true);
                    merged.ActionGroups.SetGroup(KSPActionGroup.SAS, true);
                    for (int i = 0; i < 170; i++)
                        yield return Step;
                    var rate = root.angularVelocity.magnitude;
                    var velocity = merged.obt_velocity;
                    merged.OnFlyByWire += Translate;
                    for (int i = 0; i < 40; i++)
                        yield return Step;
                    merged.OnFlyByWire -= Translate;
                    var dv = merged.obt_velocity - velocity;
                    Check(merged.ActionGroups[KSPActionGroup.SAS] && rate < 0.01f &&
                              root.angularVelocity.magnitude < 0.02f,
                          "attitude hold");
                    Check(fuel > Fuel(merged) &&
                              Vector3.ProjectOnPlane((Vector3)dv, (Vector3)merged.upAxis).magnitude > 0.1f,
                          "RCS response");
                    Log("controls active=" + (merged == FlightGlobals.ActiveVessel) +
                        " SAS=" + merged.ActionGroups[KSPActionGroup.SAS] + " rate=" + rate +
                        " final=" + root.angularVelocity.magnitude + " propellant=" + (fuel - Fuel(merged)) +
                        " horizontalDV=" +
                        Vector3.ProjectOnPlane((Vector3)dv, (Vector3)merged.upAxis).magnitude);
                    merged.ActionGroups.SetGroup(KSPActionGroup.SAS, false);
                    merged.ActionGroups.SetGroup(KSPActionGroup.RCS, false);
                }
                Log("drift=" +
                    Vector3.Distance(start, root.transform.InverseTransformPoint(pa.partTransform.position)) +
                    " gap=" + Vector3.Distance(na.position, nb.position) + " states=" + da.state + "/" +
                    db.state);
                Check(Vector3.Distance(start, root.transform.InverseTransformPoint(pa.partTransform.position)) <
                              0.001f &&
                          Vector3.Distance(na.position, nb.position) < 0.005f,
                      "port drift or gap");
                da.Undock();
                for (int i = 0; i < 60; i++)
                    yield return Step;
                Report("undock A", pa, pb);
                Report("undock B", pb, pa);
                Check(pa.vessel != pb.vessel && (run==0 || (Compound(pa.vessel, 15) && Compound(pb.vessel, 15))),
                      "split structure");
                if (pa.vessel == pb.vessel)
                    break;
                a = pa.vessel;
                b = pb.vessel;
                a.Translate(nb.position + nb.forward * 4f - na.position);
                a.ChangeWorldVelocity(b.rootPart.rb.velocity - a.rootPart.rb.velocity);
                yield return Hold(b, run, attempt);
                yield return Hold(a, run, attempt);
                // Let residual stock reaction-wheel and RCS inputs clear before repositioning.
                for (int i = 0; i < 15; i++) yield return Step;
            }
            GameEvents.onPartCoupleComplete.Remove(Merged);
            GameEvents.onPartCouple.Remove(Merging);
            // Let pooled RCS audio finish before unloading the flight scene.
            yield return new WaitForSecondsRealtime(3);
            Log("END run " + run);
        }
        Log("DONE failures=" + failures);
        if (HighLogic.SaveFolder == Folder)
            Application.Quit();
    }
}
