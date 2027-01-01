using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RuntimeWeldPrototype
{
    [KSPAddon(KSPAddon.Startup.Flight, false)]
    public sealed class RuntimeWeldController : MonoBehaviour
    {
        private const string VersionString = "0.3.0-alpha.16";
        private const string HarmonyId = "ksp.physicsoptimization.runtimeweldprototype";
        private const float HealthHeartbeatIntervalSeconds = 30f;

        private static bool harmonyAttempted;
        private static bool harmonyApplied;
        private static readonly bool LabMode = Environment.GetCommandLineArgs().Contains("-trueweld-lab");

        private static readonly FieldInfo PartAttachedField =
            AccessTools.Field(typeof(Part), "attached");
        private static readonly FieldInfo PartInertiaTensorField =
            AccessTools.Field(typeof(Part), "inertiaTensor");
        private static readonly FieldInfo FairingPayloadJointField =
            AccessTools.Field(typeof(ModuleProceduralFairing), "payloadJoint");
        private static readonly FieldInfo GrapplePivotJointField =
            AccessTools.Field(typeof(ModuleGrappleNode), "pivotJoint");
        private static readonly FieldInfo GrappleJointField =
            AccessTools.Field(typeof(ModuleGrappleNode), "GrappleJoint");
        private static readonly FieldInfo GrappleSameVesselField =
            AccessTools.Field(typeof(ModuleGrappleNode), "grappledSameVessel");

        private readonly Dictionary<Guid, Vessel> pendingTopologyVessels =
            new Dictionary<Guid, Vessel>();
        private readonly Dictionary<int, int> autoWeldSkipSignatures =
            new Dictionary<int, int>();
        private readonly Dictionary<int, string> lmpSkipReasons =
            new Dictionary<int, string>();
        private Part pendingDocker;
        private Part pendingDockee;
        private Vessel displayedVessel;
        private float nextStatsRefresh;
        private float nextHeartbeat;
        private int bodyCount, jointCount, physicsJointCount;

        private Rect windowRect = new Rect(20f, 120f, 390f, 200f);
        private bool windowCollapsed;
        private string status = "Ready.";
        private bool welding;
        private Coroutine topologyCoroutine;
        private int topologyGeneration;
        private bool eventsSubscribed;

        public void Awake()
        {
            // KSP creates a fresh controller for every flight scene, while these
            // registries are static. Clear references to vessels from the prior
            // scene before accepting benchmark or weld requests.
            WeldRegistry.ResetForFlightScene();
            TelemetryRecorder.ResetForFlightScene();
            RuntimeWeldSettings.Load();
            autoWeldSkipSignatures.Clear();
            lmpSkipReasons.Clear();
            nextHeartbeat = Time.unscaledTime + HealthHeartbeatIntervalSeconds;

            GameEvents.onFlightReady.Add(OnFlightReady);
            GameEvents.onVesselGoOffRails.Add(OnVesselGoOffRails);
            GameEvents.onVesselChange.Add(OnVesselChange);
            GameEvents.onVesselWasModified.Add(OnVesselWasModified);
            GameEvents.onPartDie.Add(OnPartDie);
            GameEvents.onPartDeCoupleNewVesselComplete.Add(OnPartDecoupleNewVesselComplete);
            GameEvents.onPartUndock.Add(OnPartUndock);
            GameEvents.onVesselsUndocking.Add(OnPartDecoupleNewVesselComplete);
            GameEvents.onPartCouple.Add(OnPartCouple);
            GameEvents.onPartCoupleComplete.Add(OnPartCoupleComplete);
            MultiplayerCompat.SubscribeEvents(OnLmpLockAcquired, OnLmpLockReleased);
            eventsSubscribed = true;

            ApplyHarmonyPatches();

            BackgroundLogger.Log(
                "SESSION",
                "TrueWeld " + VersionString + " flight scene initialized; enabled=" +
                RuntimeWeldSettings.Enabled + "; autoReweld=" +
                RuntimeWeldSettings.AutoReweldAfterDecouple + "; includeDetached=" +
                RuntimeWeldSettings.IncludeDetachedVessels + "; harmonyApplied=" +
                harmonyApplied + "; labMode=" + LabMode +
                "; lmpLoaded=" + MultiplayerCompat.IsLoaded + ".");
        }

        private void ApplyHarmonyPatches()
        {
            if (harmonyAttempted)
            {
                return;
            }

            harmonyAttempted = true;
            Harmony harmony = new Harmony(HarmonyId);

            Type[] corePatches =
            {
                typeof(MassPropertiesPatch),
                typeof(InertiaPropertiesPatch),
                typeof(VesselPhysicsStatsPatch),
                typeof(AutoStrutCyclePatch),
                typeof(AutoStrutSecurePatch)
            };

            Type[] featurePatches =
            {
                typeof(DockingNodeVelocityPatch),
                typeof(DockingNodeRotationPatch),
                typeof(DockingNodeSameVesselPatch),
                typeof(GrappleNodeVelocityPatch),
                typeof(GrappleNodeTransformPatch),
                typeof(GrappleNodeCapturePatch),
                typeof(GrappleNodeSameVesselPatch),
                typeof(ProceduralFairingPatch),
                typeof(FlightIntegratorTimingPatch)
            };

            bool coreOk = true;
            for (int i = 0; i < corePatches.Length; i++)
            {
                if (!TryPatchClass(harmony, corePatches[i], required: true))
                {
                    coreOk = false;
                }
            }

            int featureFailures = 0;
            for (int i = 0; i < featurePatches.Length; i++)
            {
                if (!TryPatchClass(harmony, featurePatches[i], required: false))
                {
                    featureFailures++;
                }
            }

            harmonyApplied = coreOk;
            if (coreOk)
            {
                string msg = VersionString + " Harmony patches applied." +
                             (featureFailures > 0 ? " (" + featureFailures + " optional feature patch(es) skipped)" : String.Empty);
                Debug.Log("[RuntimeWeld] " + msg);
                BackgroundLogger.Log("HARMONY", msg);
            }
            else
            {
                status = "Harmony core patch failed; see trueweld-session.log.";
                BackgroundLogger.Log("ERROR", status);
            }
        }

        private static bool TryPatchClass(Harmony harmony, Type patchType, bool required)
        {
            try
            {
                PatchClassProcessor processor = harmony.CreateClassProcessor(patchType);
                processor.Patch();
                BackgroundLogger.Log("HARMONY", "Patched " + patchType.Name + ".");
                return true;
            }
            catch (Exception exception)
            {
                string level = required ? "ERROR" : "WARN";
                string msg = "Patch failed for " + patchType.Name + ": " + exception.Message;
                if (required)
                {
                    Debug.LogError("[RuntimeWeld] " + msg);
                }
                else
                {
                    Debug.LogWarning("[RuntimeWeld] " + msg);
                }

                BackgroundLogger.Log(level, msg);
                return false;
            }
        }

        public void OnDestroy()
        {
            if (eventsSubscribed)
            {
                GameEvents.onFlightReady.Remove(OnFlightReady);
                GameEvents.onVesselGoOffRails.Remove(OnVesselGoOffRails);
                GameEvents.onVesselChange.Remove(OnVesselChange);
                GameEvents.onVesselWasModified.Remove(OnVesselWasModified);
                GameEvents.onPartDie.Remove(OnPartDie);
                GameEvents.onPartDeCoupleNewVesselComplete.Remove(OnPartDecoupleNewVesselComplete);
                GameEvents.onPartUndock.Remove(OnPartUndock);
                GameEvents.onVesselsUndocking.Remove(OnPartDecoupleNewVesselComplete);
                GameEvents.onPartCouple.Remove(OnPartCouple);
                GameEvents.onPartCoupleComplete.Remove(OnPartCoupleComplete);
                MultiplayerCompat.UnsubscribeEvents();
                eventsSubscribed = false;
            }

            pendingTopologyVessels.Clear();
            autoWeldSkipSignatures.Clear();
            lmpSkipReasons.Clear();
            topologyCoroutine = null;
        }

        public void OnGUI()
        {
            if (!HighLogic.LoadedSceneIsFlight)
            {
                return;
            }

            string title = windowCollapsed ? "TrueWeld " + VersionString : "TrueWeld " + VersionString;
            if (windowCollapsed)
            {
                windowRect.height = 0f;
            }

            windowRect = GUILayout.Window(GetInstanceID(), windowRect, DrawWindow, title);
        }

        public void Update()
        {
            if (!HighLogic.LoadedSceneIsFlight)
            {
                return;
            }

            Vessel active = FlightGlobals.ActiveVessel;
            TelemetryRecorder.UpdateFrame(active);

            if (active != null && Time.unscaledTime >= nextHeartbeat)
            {
                nextHeartbeat = Time.unscaledTime + HealthHeartbeatIntervalSeconds;
                LogHealthHeartbeat(active);
            }
        }

        public void FixedUpdate()
        {
            if (HighLogic.LoadedSceneIsFlight)
            {
                TelemetryRecorder.FixedStep(FlightGlobals.ActiveVessel);
            }
        }

        private void LogHealthHeartbeat(Vessel active)
        {
            double logicalMass = 0.0;
            for (int i = 0; i < active.parts.Count; i++)
            {
                logicalMass += active.parts[i].mass + active.parts[i].resourceMass;
            }

            float rbMass = active.rootPart != null && active.rootPart.rb != null
                ? active.rootPart.rb.mass
                : 0f;
            double ratio = logicalMass > 0.0 ? rbMass / logicalMass : 0.0;
            int bodies = TelemetryRecorder.CountPhysicalBodies(active);
            int joints = TelemetryRecorder.CountAttachmentJoints(active);
            int pJoints = CountPhysicsJoints(active);

            BackgroundLogger.Log(
                "HEALTH",
                "vessel=" + active.vesselName +
                "; parts=" + active.parts.Count +
                "; bodies=" + bodies +
                "; joints=" + joints +
                "; physicsJoints=" + pJoints +
                "; welded=" + WeldRegistry.IsWelded(active) +
                "; enabled=" + RuntimeWeldSettings.Enabled +
                "; packed=" + active.packed +
                "; fps=" + TelemetryRecorder.LiveFps.ToString("0.0", CultureInfo.InvariantCulture) +
                "; frameMs=" + TelemetryRecorder.LiveMeanFrameMs.ToString("0.0", CultureInfo.InvariantCulture) +
                "; simRate=" + TelemetryRecorder.LiveSimulationRate.ToString("0.000", CultureInfo.InvariantCulture) +
                "; massRatio=" + ratio.ToString("0.0000", CultureInfo.InvariantCulture) +
                (MultiplayerCompat.IsLoaded ? "; lmpConnected=" + MultiplayerCompat.IsConnected : String.Empty));
        }

        private void DrawWindow(int windowId)
        {
            Vessel vessel = FlightGlobals.ActiveVessel;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(windowCollapsed ? "+" : "-", GUILayout.Width(26f)))
            {
                windowCollapsed = !windowCollapsed;
                if (windowCollapsed)
                {
                    windowRect.height = 0f;
                }
            }

            if (vessel != null && vessel.rootPart != null)
            {
                GUILayout.Label(vessel.vesselName + " (" + vessel.parts.Count + "p)");
            }
            else
            {
                GUILayout.Label("No active vessel");
            }

            GUILayout.EndHorizontal();

            if (windowCollapsed)
            {
                GUI.DragWindow();
                return;
            }

            if (vessel == null || vessel.rootPart == null)
            {
                GUI.DragWindow();
                return;
            }

            // OnGUI runs multiple times per frame. Avoid walking every nested
            // collider and joint tree for each layout, repaint and input event.
            if (displayedVessel != vessel || Time.unscaledTime >= nextStatsRefresh)
            {
                displayedVessel = vessel;
                nextStatsRefresh = Time.unscaledTime + 0.25f;
                bodyCount = TelemetryRecorder.CountPhysicalBodies(vessel);
                jointCount = TelemetryRecorder.CountAttachmentJoints(vessel);
                physicsJointCount = CountPhysicsJoints(vessel);
            }

            GUILayout.Label("PhysX bodies: " + bodyCount + " | physics joints: " + physicsJointCount +
                            " | attach joints: " + jointCount);
            GUILayout.Label(
                "Live: " + TelemetryRecorder.LiveFps.ToString("0.0") + " FPS | " +
                TelemetryRecorder.LiveMeanFrameMs.ToString("0.0") + " ms | " +
                TelemetryRecorder.LiveSimulationRate.ToString("0.000") + "x sim");

            bool newEnabled = GUILayout.Toggle(RuntimeWeldSettings.Enabled, "Enable TrueWeld");
            if (newEnabled != RuntimeWeldSettings.Enabled)
            {
                RuntimeWeldSettings.Enabled = newEnabled;
                bool saved = RuntimeWeldSettings.Save();
                BackgroundLogger.Log("SETTINGS", "Enabled set to " + newEnabled + " (saved=" + saved + ").");
                if (newEnabled)
                {
                    autoWeldSkipSignatures.Clear();
                    status = saved ? "TrueWeld enabled. Scanning loaded craft..." : "TrueWeld enabled (settings save failed).";
                    QueueEligibleLoadedVessels();
                }
                else
                {
                    status = "Disabled. F5/F9 to restore stock physics on welded craft.";
                }
            }

            WeldedVesselState state = WeldRegistry.Get(vessel);
            if (state != null && state.Invalidated)
            {
                GUILayout.Label("Tracking stopped: " + state.InvalidReason);
            }

            GUILayout.Label(status);
            GUILayout.Label("Auto-logging active (PluginData/trueweld-session.log). F5 before testing.");

#if DEBUG
            GUILayout.Label(TelemetryRecorder.StatusText);

            GUI.enabled = topologyCoroutine == null;
            bool autoReweld = GUILayout.Toggle(
                RuntimeWeldSettings.AutoReweldAfterDecouple,
                "Auto-reweld after staging/docking");
            if (autoReweld != RuntimeWeldSettings.AutoReweldAfterDecouple)
            {
                RuntimeWeldSettings.AutoReweldAfterDecouple = autoReweld;
                SaveSettingsStatus();
            }

            GUI.enabled = topologyCoroutine == null && RuntimeWeldSettings.AutoReweldAfterDecouple;
            bool includeDetached = GUILayout.Toggle(
                RuntimeWeldSettings.IncludeDetachedVessels,
                "Include detached stages and debris");
            if (includeDetached != RuntimeWeldSettings.IncludeDetachedVessels)
            {
                RuntimeWeldSettings.IncludeDetachedVessels = includeDetached;
                SaveSettingsStatus();
            }

            GUI.enabled = !welding && topologyCoroutine == null && !TelemetryRecorder.IsBusy;
            if (GUILayout.Button("Capture benchmark (5s warmup + 20s recording)"))
            {
                string benchmarkRejection;
                if (TelemetryRecorder.Start(vessel, out benchmarkRejection))
                {
                    ScreenMessages.PostScreenMessage("Runtime Weld benchmark warmup started", 4f, ScreenMessageStyle.UPPER_CENTER);
                }
                else
                {
                    status = benchmarkRejection;
                    ScreenMessages.PostScreenMessage("Benchmark: " + benchmarkRejection, 5f, ScreenMessageStyle.UPPER_CENTER);
                }
            }

            GUI.enabled = !welding && topologyCoroutine == null && !TelemetryRecorder.IsBusy &&
                          !vessel.packed && !WeldRegistry.IsWelded(vessel);
            if (GUILayout.Button("Weld active vessel to one Rigidbody"))
            {
                string rejection;
                if (Validate(vessel, out rejection))
                {
                    StartCoroutine(Weld(vessel));
                }
                else
                {
                    status = rejection;
                    ScreenMessages.PostScreenMessage("Runtime Weld: " + rejection, 6f, ScreenMessageStyle.UPPER_CENTER);
                }
            }

            GUI.enabled = topologyCoroutine == null;
            if (GUILayout.Button("Log active vessel physics snapshot"))
            {
                LogPhysicsSnapshot(vessel, "manual");
                status = "Physics snapshot written to KSP.log.";
            }

            GUI.enabled = true;
            GUILayout.Label("Debug scope: vacuum staging, fairings, cross-vessel docking, locked-pivot grappling.");
#endif

            GUI.DragWindow();
        }

        private void OnFlightReady()
        {
            QueueEligibleLoadedVessels();
        }

        private void OnVesselGoOffRails(Vessel vessel)
        {
            if (vessel == null)
            {
                return;
            }

            string lmpReason;
            if (MultiplayerCompat.IsVesselRemote(vessel, out lmpReason))
            {
                if (WeldRegistry.Get(vessel) != null || HasDemotedPhysicalParts(vessel))
                {
                    RestoreStockPhysics(vessel, lmpReason);
                }

                return;
            }

            if (WeldRegistry.IsWelded(vessel))
            {
                WeldRegistry.UpdateMassProperties(vessel);
                return;
            }

            TryQueueAutoWeld(vessel);
        }

        private void OnLmpLockAcquired(Guid vesselId)
        {
            Vessel vessel = FindLoadedVessel(vesselId);
            if (vessel == null)
            {
                return;
            }

            int instanceId = vessel.GetInstanceID();
            autoWeldSkipSignatures.Remove(instanceId);
            lmpSkipReasons.Remove(instanceId);
            BackgroundLogger.Log("LMP", "Local lock acquired for " + vessel.vesselName + "; re-evaluating weld.");
            TryQueueAutoWeld(vessel);
        }

        private void OnLmpLockReleased(Guid vesselId)
        {
            Vessel vessel = FindLoadedVessel(vesselId);
            if (vessel == null)
            {
                return;
            }

            string lmpReason;
            if (MultiplayerCompat.IsVesselRemote(vessel, out lmpReason) &&
                (WeldRegistry.Get(vessel) != null || HasDemotedPhysicalParts(vessel)))
            {
                RestoreStockPhysics(vessel, lmpReason);
                BackgroundLogger.Log("LMP", "Restored stock physics for " + vessel.vesselName + ": " + lmpReason + ".");
            }
        }

        private static Vessel FindLoadedVessel(Guid vesselId)
        {
            if (FlightGlobals.VesselsLoaded == null)
            {
                return null;
            }

            for (int i = 0; i < FlightGlobals.VesselsLoaded.Count; i++)
            {
                Vessel vessel = FlightGlobals.VesselsLoaded[i];
                if (vessel != null && vessel.id == vesselId)
                {
                    return vessel;
                }
            }

            return null;
        }

        private void OnVesselChange(Vessel vessel)
        {
            if (vessel != null)
            {
                TryQueueAutoWeld(vessel);
            }
        }

        private void OnVesselWasModified(Vessel vessel)
        {
            if (vessel == null)
            {
                return;
            }

            if (WeldRegistry.Get(vessel) != null)
            {
                return;
            }

            TryQueueAutoWeld(vessel);
        }

        private void QueueEligibleLoadedVessels()
        {
            if (!CanAutoWeldNow() || FlightGlobals.VesselsLoaded == null)
            {
                return;
            }

            for (int i = 0; i < FlightGlobals.VesselsLoaded.Count; i++)
            {
                TryQueueAutoWeld(FlightGlobals.VesselsLoaded[i]);
            }
        }

        private bool CanAutoWeldNow()
        {
            return !LabMode && RuntimeWeldSettings.Enabled && harmonyApplied && FlightGlobals.ready;
        }

        private void TryQueueAutoWeld(Vessel vessel)
        {
            if (!CanAutoWeldNow() || !IsVesselLiveAndUnpacked(vessel))
            {
                return;
            }

            if (welding || vessel.parts.Count < 2 || WeldRegistry.IsWelded(vessel) ||
                pendingTopologyVessels.ContainsKey(vessel.id))
            {
                return;
            }

            int instanceId = vessel.GetInstanceID();
            int partCount = vessel.parts.Count;
            string lmpReason;
            if (MultiplayerCompat.ShouldSkipWeld(vessel, out lmpReason))
            {
                string previousLmpReason;
                if (!lmpSkipReasons.TryGetValue(instanceId, out previousLmpReason) ||
                    !String.Equals(previousLmpReason, lmpReason, StringComparison.Ordinal))
                {
                    lmpSkipReasons[instanceId] = lmpReason;
                    string msg = "Auto-weld deferred for " + vessel.vesselName +
                                 " (parts=" + partCount + "): " + lmpReason;
                    Debug.Log("[RuntimeWeld][LMP] " + msg);
                    BackgroundLogger.Log("LMP_SKIP", msg);
                }

                return;
            }

            lmpSkipReasons.Remove(instanceId);

            string rejection;
            if (!Validate(vessel, out rejection))
            {
                int previousPartCount;
                if (!autoWeldSkipSignatures.TryGetValue(instanceId, out previousPartCount) ||
                    previousPartCount != partCount)
                {
                    autoWeldSkipSignatures[instanceId] = partCount;
                    string msg = "Auto-weld skipped for " + vessel.vesselName +
                                 " (parts=" + partCount + "): " + rejection;
                    Debug.Log("[RuntimeWeld] " + msg);
                    BackgroundLogger.Log("AUTOWELD_SKIP", msg);
                }

                return;
            }

            autoWeldSkipSignatures.Remove(instanceId);
            QueueTopologyVessel(vessel);
            topologyGeneration++;
            BackgroundLogger.Log("AUTOWELD_QUEUE", "Queued " + vessel.vesselName + " (parts=" + partCount + ").");
            if (topologyCoroutine == null)
            {
                topologyCoroutine = StartCoroutine(ReconcileTopologyWhenSettled());
            }
        }

        private IEnumerator Weld(Vessel vessel)
        {
            welding = true;
            status = "Welding...";
            try
            {
                // Wait until the end of the current physics work before destroying
                // joints and rigidbodies. This mirrors the timing discipline used by
                // mature joint-management mods.
                yield return new WaitForFixedUpdate();

                if (!IsVesselLiveAndUnpacked(vessel))
                {
                    status = "Vessel became unavailable before welding.";
                    yield break;
                }

                try
                {
                    PrepareVesselForWeld(vessel);
                }
                catch (Exception exception)
                {
                    WeldRegistry.Remove(vessel);
                    status = "Weld failed; reload the craft. " + exception.Message;
                    Debug.LogException(exception);
                    BackgroundLogger.Log("ERROR", "Manual weld prepare failed for " + vessel.vesselName + ": " + exception);
                    ScreenMessages.PostScreenMessage("Runtime Weld failed - reload the craft", 8f, ScreenMessageStyle.UPPER_CENTER);
                    yield break;
                }

                // PartJoint.DestroyJoint() and ReleaseAutoStruts() use deferred
                // Component destruction. Let Unity remove every Joint component
                // before asking it to remove a Rigidbody that the joint references.
                yield return null;

                if (!IsVesselLiveAndUnpacked(vessel))
                {
                    WeldRegistry.Remove(vessel);
                    status = "Vessel became unavailable during welding.";
                    yield break;
                }

                try
                {
                    DemotePreparedParts(vessel);
                }
                catch (Exception exception)
                {
                    WeldRegistry.Remove(vessel);
                    status = "Weld failed; reload the craft. " + exception.Message;
                    Debug.LogException(exception);
                    BackgroundLogger.Log("ERROR", "Manual weld demotion failed for " + vessel.vesselName + ": " + exception);
                    ScreenMessages.PostScreenMessage("Runtime Weld failed - reload the craft", 8f, ScreenMessageStyle.UPPER_CENTER);
                    yield break;
                }

                // Rigidbody destruction is deferred too. Compute compound mass and
                // inertia only after the old bodies have actually disappeared.
                yield return null;

                if (!IsVesselLiveAndUnpacked(vessel))
                {
                    WeldRegistry.Remove(vessel);
                    status = "Vessel became unavailable during welding.";
                    yield break;
                }

                RepairLogicalTransformHierarchy(vessel);
                Physics.SyncTransforms();
                yield return null;

                if (!IsVesselLiveAndUnpacked(vessel))
                {
                    WeldRegistry.Remove(vessel);
                    status = "Vessel became unavailable after transform repair.";
                    yield break;
                }

                int bodies = TelemetryRecorder.CountPhysicalBodies(vessel);
                int joints = TelemetryRecorder.CountAttachmentJoints(vessel);
                int physicsJoints = CountPhysicsJoints(vessel);
                int hierarchyMismatches = CountTransformParentMismatches(vessel);
                int colliderBodyMismatches = CountColliderBodyMismatches(vessel);
                if (bodies != 1 || joints != 0 || physicsJoints != 0 ||
                    hierarchyMismatches != 0 || colliderBodyMismatches != 0)
                {
                    status = "Weld incomplete: " + bodies + " bodies, " + joints +
                             " attachment and " + physicsJoints +
                             " physics joints, " + hierarchyMismatches +
                             " hierarchy and " + colliderBodyMismatches +
                             " collider ownership mismatches remain; reload the craft.";
                    string snapshot = WeldRegistry.GetPhysicsSnapshot(vessel);
                    Debug.LogError("[RuntimeWeld] " + vessel.vesselName +
                                   " did not converge to one body. " + snapshot);
                    BackgroundLogger.Log("ERROR", vessel.vesselName + " weld incomplete. " + snapshot);
                    ScreenMessages.PostScreenMessage("Runtime Weld incomplete - reload the craft", 8f, ScreenMessageStyle.UPPER_CENTER);
                    yield break;
                }

                WeldRegistry.Register(vessel);
                WeldRegistry.UpdateMassProperties(vessel);

                status = "Welded: 1 body, 0 physics joints remain.";
                string okMsg = vessel.vesselName + ": " + vessel.parts.Count +
                               " logical parts -> " + bodies + " Rigidbody, " + joints + " attachment joints.";
                Debug.Log("[RuntimeWeld] " + okMsg);
                BackgroundLogger.Log("WELD", okMsg);
                ScreenMessages.PostScreenMessage("TrueWeld: " + vessel.vesselName + " welded (1 body)", 5f, ScreenMessageStyle.UPPER_CENTER);
            }
            finally
            {
                welding = false;
            }
        }

        private void OnPartDie(Part deadPart)
        {
            if (deadPart == null || deadPart.vessel == null)
            {
                return;
            }

            Vessel vessel = deadPart.vessel;
            bool tracked = WeldRegistry.Get(vessel) != null ||
                           pendingTopologyVessels.ContainsKey(vessel.id);
            if (!tracked)
            {
                return;
            }

            BackgroundLogger.Log(
                "PART_DIE",
                "Part died on tracked vessel " + vessel.vesselName + ": " +
                (deadPart.partInfo != null ? deadPart.partInfo.name : deadPart.name) +
                "#" + deadPart.flightID + ".");
            QueueTopologyVessel(vessel);
            topologyGeneration++;
            if (topologyCoroutine == null)
            {
                topologyCoroutine = StartCoroutine(ReconcileTopologyWhenSettled());
            }
        }

        private void OnPartDecoupleNewVesselComplete(Vessel originalVessel, Vessel newVessel)
        {
            if (originalVessel == null)
            {
                return;
            }

            bool trackedSource = WeldRegistry.Get(originalVessel) != null ||
                                 pendingTopologyVessels.ContainsKey(originalVessel.id);
            if (!trackedSource)
            {
                return;
            }

            // Maintain mass/CoM/inertia on single-body compounds immediately so
            // decoupler ejection forces never hit bare-root mass, and detached
            // compounds with demoted children are never left untracked.
            MaintainImmediateCompound(originalVessel);
            MaintainImmediateCompound(newVessel);

            BackgroundLogger.Log(
                "SPLIT",
                "Topology split: original=" + originalVessel.vesselName +
                " (" + originalVessel.parts.Count + "p)" +
                (newVessel != null ? ", detached=" + newVessel.vesselName + " (" + newVessel.parts.Count + "p)" : String.Empty) + ".");

            if (!RuntimeWeldSettings.Enabled || !RuntimeWeldSettings.AutoReweldAfterDecouple)
            {
                status = "Split completed; auto-reweld disabled.";
                return;
            }

            if (originalVessel.parts.Count >= 2)
            {
                QueueTopologyVessel(originalVessel);
            }

            if (RuntimeWeldSettings.IncludeDetachedVessels &&
                newVessel != null && newVessel.parts.Count >= 2)
            {
                QueueTopologyVessel(newVessel);
            }

            if (pendingTopologyVessels.Count > 0)
            {
                topologyGeneration++;
                status = "Topology changed; settling resulting vessels...";
                if (topologyCoroutine == null)
                {
                    topologyCoroutine = StartCoroutine(ReconcileTopologyWhenSettled());
                }
            }
        }

        private static void MaintainImmediateCompound(Vessel vessel)
        {
            if (vessel == null || vessel.rootPart == null || vessel.state == Vessel.State.DEAD)
            {
                return;
            }

            if (vessel.parts.Count < 2)
            {
                WeldRegistry.Remove(vessel);
                return;
            }

            if (!vessel.packed && vessel.rootPart.rb != null &&
                TelemetryRecorder.CountPhysicalBodies(vessel) == 1)
            {
                WeldRegistry.Register(vessel);
                WeldRegistry.UpdateMassProperties(vessel);
            }
        }

        private void OnPartUndock(Part port)
        {
            if (port == null || port.parent == null ||
                (!WeldRegistry.IsWelded(port.vessel) && port.rb != null))
            {
                return;
            }

            DockedVesselInfo info = null;
            bool matched = false;
            string kind = null;

            ModuleDockingNode dockPort = port.FindModuleImplementing<ModuleDockingNode>();
            ModuleDockingNode dockParent = port.parent.FindModuleImplementing<ModuleDockingNode>();
            if (dockPort != null && dockParent != null)
            {
                // Stock Part.Undock explicitly supports newVesselInfo == null by
                // defaulting the new vessel root to port.
                info = dockPort.vesselInfo;
                matched = true;
                kind = "dock";
            }
            else
            {
                ModuleGrappleNode grapplePort = port.FindModuleImplementing<ModuleGrappleNode>();
                ModuleGrappleNode grappleParent = port.parent.FindModuleImplementing<ModuleGrappleNode>();
                if (grapplePort != null &&
                    (grapplePort.dockedPartUId == port.parent.flightID || grapplePort.dockedPartUId == port.flightID))
                {
                    info = grapplePort.vesselInfo;
                    matched = true;
                    kind = "grapple-self";
                }
                else if (grappleParent != null &&
                         (grappleParent.dockedPartUId == port.flightID || grappleParent.dockedPartUId == port.parent.flightID))
                {
                    info = grappleParent.otherVesselInfo;
                    matched = true;
                    kind = "grapple-other";
                }
            }

            if (!matched)
            {
                return;
            }

            Part root = info != null ? port.vessel[info.rootPartUId] : null;
            if (root == null || !port.hasIndirectChild(root))
            {
                root = port;
            }

            if (root.rb == null)
            {
                root.PromoteToPhysicalPart();
            }

            string msg = "Undock root (" + kind + "): " + root.flightID;
            Debug.Log("[RuntimeWeld][Docking] " + msg);
            BackgroundLogger.Log("UNDOCK", msg);
        }

        private static bool PromotePort(Part port)
        {
            if (port.rb != null || !WeldRegistry.IsWelded(port.vessel))
            {
                return false;
            }

            port.PromoteToPhysicalPart();
            return true;
        }

        internal static bool HasDemotedPhysicalParts(Vessel vessel)
        {
            if (vessel == null || vessel.rootPart == null || vessel.parts == null)
            {
                return false;
            }

            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part != null && part != vessel.rootPart &&
                    part.rb == null && !StockInertia.IsStockPhysicsless(part))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool CanAutoReweldCouple(Vessel fromVessel, Vessel toVessel, out string skipReason)
        {
            if (!RuntimeWeldSettings.Enabled)
            {
                skipReason = "TrueWeld disabled";
                return false;
            }

            if (!RuntimeWeldSettings.AutoReweldAfterDecouple)
            {
                skipReason = "auto-reweld disabled";
                return false;
            }

            if (!harmonyApplied)
            {
                skipReason = "Harmony mass correction unavailable";
                return false;
            }

            if (fromVessel.isEVA || toVessel.isEVA)
            {
                skipReason = "EVA vessels are unsupported";
                return false;
            }

            if (MultiplayerCompat.ShouldSkipWeld(fromVessel, out skipReason) ||
                MultiplayerCompat.ShouldSkipWeld(toVessel, out skipReason))
            {
                return false;
            }

            string reason;
            if (!ValidateParts(fromVessel, out reason) || !ValidateParts(toVessel, out reason))
            {
                skipReason = reason ?? "vessel ineligible";
                return false;
            }

            skipReason = null;
            return true;
        }

        /// <summary>
        /// Synchronously restores stock Rigidbodies, mass/CoM/inertia, velocities,
        /// attachment joints, and secondary strut joints on a welded vessel before
        /// coupling to an ineligible vessel (or when abandoning welding). Must run
        /// before Part.Couple() or ModuleGrappleNode.Grapple() builds its pose map.
        /// </summary>
        internal static bool RestoreStockPhysics(Vessel vessel, string reason)
        {
            if (!IsVesselLiveAndUnpacked(vessel))
            {
                WeldRegistry.Remove(vessel);
                return false;
            }

            bool wasTracked = WeldRegistry.Get(vessel) != null;
            bool hasDemoted = HasDemotedPhysicalParts(vessel);
            if (!wasTracked && !hasDemoted)
            {
                return false;
            }

            Rigidbody rootBody = vessel.rootPart.rb;
            Vector3 rootVel = rootBody != null ? rootBody.velocity : Vector3.zero;
            Vector3 rootAngVel = rootBody != null ? rootBody.angularVelocity : Vector3.zero;
            Vector3 rootWorldCoM = rootBody != null ? rootBody.worldCenterOfMass : vessel.rootPart.partTransform.position;

            // Remove tracking BEFORE promoting or resetting joints so AutoStrutPatch,
            // MassPropertiesPatch, and InertiaPropertiesPatch immediately stand down.
            WeldRegistry.Remove(vessel);

            List<Part> toPromote = new List<Part>();
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part != null && part != vessel.rootPart &&
                    part.rb == null && !StockInertia.IsStockPhysicsless(part))
                {
                    toPromote.Add(part);
                }
            }

            toPromote.Sort(delegate(Part left, Part right)
            {
                return GetDepth(left).CompareTo(GetDepth(right));
            });

            // Pass 1: Detach all to-be-promoted transforms BEFORE adding any Rigidbody
            // so PhysX never computes an inflated compound inertia tensor on parents.
            for (int i = 0; i < toPromote.Count; i++)
            {
                toPromote[i].partTransform.SetParent(null, true);
            }

            // Pass 2: Promote top-down so FindNonPhysicslessChildren stays empty and
            // never rewires descendants to skip an intermediate parent.
            for (int i = 0; i < toPromote.Count; i++)
            {
                toPromote[i].PromoteToPhysicalPart();
            }

            Physics.SyncTransforms();

            // Pass 3: Reset mass, physicsMass, maxAngularVelocity, CoM, inertia tensor
            // & rotation, and rigid-body point velocity (v + w x r) on root + promoted.
            ResetRestoredBodyProperties(vessel.rootPart, rootVel, rootAngVel, rootWorldCoM);
            for (int i = 0; i < toPromote.Count; i++)
            {
                ResetRestoredBodyProperties(toPromote[i], rootVel, rootAngVel, rootWorldCoM);
            }

            // Pass 4: Recreate stock attach joints now that all physical bodies exist.
            for (int i = 0; i < toPromote.Count; i++)
            {
                Part part = toPromote[i];
                bool isAttached = PartAttachedField == null || (bool)PartAttachedField.GetValue(part);
                if (part.parent != null && isAttached && part.attachJoint == null)
                {
                    part.CreateAttachJoint(part.attachMode);
                }
                part.ResetJoints();
            }

            // Pass 5: Restore root autostruts and secondary compound strut joints.
            vessel.rootPart.ResetJoints();
            int restoredStruts = 0;
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                CompoundPart compound = vessel.parts[i] as CompoundPart;
                if (compound == null ||
                    compound.attachState != CompoundPart.AttachState.Attached ||
                    compound.target == null)
                {
                    continue;
                }

                CompoundParts.CModuleStrut strut =
                    compound.FindModuleImplementing<CompoundParts.CModuleStrut>();
                if (strut != null && strut.strutJoint == null)
                {
                    strut.OnTargetSet(compound.target);
                    restoredStruts++;
                }
            }

            int bodies = TelemetryRecorder.CountPhysicalBodies(vessel);
            int attachJoints = TelemetryRecorder.CountAttachmentJoints(vessel);
            string msg = "Restored stock physics for " + vessel.vesselName +
                         ": promoted=" + toPromote.Count +
                         ", struts=" + restoredStruts +
                         ", bodies=" + bodies +
                         ", attachJoints=" + attachJoints +
                         " (" + (reason ?? "ineligible") + ").";
            Debug.Log("[RuntimeWeld][Restore] " + msg);
            BackgroundLogger.Log("RESTORE", msg);
            return true;
        }

        private static void ResetRestoredBodyProperties(
            Part part,
            Vector3 rootVel,
            Vector3 rootAngVel,
            Vector3 rootWorldCoM)
        {
            if (part == null || part.rb == null)
            {
                return;
            }

            float minMass = part.partInfo != null ? part.partInfo.MinimumRBMass : 0.0001f;
            float rbMass = Mathf.Max(minMass, ComputeStockGroupMass(part));
            part.rb.mass = rbMass;
            part.physicsMass = rbMass;
            part.rb.maxAngularVelocity = PhysicsGlobals.MaxAngularVelocity;

            if (!StockInertia.TryRestoreOriginalInertia(part))
            {
                part.rb.centerOfMass = part.CoMOffset;
                part.rb.ResetInertiaTensor();
                if (PartInertiaTensorField != null)
                {
                    PartInertiaTensorField.SetValue(part, part.rb.inertiaTensor / Mathf.Max(1f, rbMass));
                }
            }

            part.rb.velocity = rootVel + Vector3.Cross(rootAngVel, part.rb.worldCenterOfMass - rootWorldCoM);
            part.rb.angularVelocity = rootAngVel;
        }

        private static float ComputeStockGroupMass(Part part)
        {
            float mass = part.mass + part.resourceMass;
            for (int i = 0; i < part.children.Count; i++)
            {
                Part child = part.children[i];
                if (child != null && child.rb == null)
                {
                    mass += ComputeStockGroupMass(child);
                }
            }

            return mass;
        }

        private void OnPartCouple(GameEvents.FromToAction<Part, Part> action)
        {
            if (action.from == null || action.to == null)
            {
                return;
            }

            Vessel fromVessel = action.from.vessel;
            Vessel toVessel = action.to.vessel;
            bool tracked = WeldRegistry.IsWelded(fromVessel) ||
                           WeldRegistry.IsWelded(toVessel) ||
                           HasDemotedPhysicalParts(fromVessel) ||
                           HasDemotedPhysicalParts(toVessel);
            if (!tracked)
            {
                return;
            }

            if (fromVessel == null || toVessel == null || fromVessel == toVessel)
            {
                return;
            }

            bool isDockPair = action.from.FindModuleImplementing<ModuleDockingNode>() != null &&
                              action.to.FindModuleImplementing<ModuleDockingNode>() != null;
            bool isGrapple = action.from.FindModuleImplementing<ModuleGrappleNode>() != null ||
                             action.to.FindModuleImplementing<ModuleGrappleNode>() != null;
            if (!isDockPair && !isGrapple)
            {
                return;
            }

            string skipReason;
            if (!CanAutoReweldCouple(fromVessel, toVessel, out skipReason))
            {
                bool restoredFrom = RestoreStockPhysics(fromVessel, skipReason);
                bool restoredTo = RestoreStockPhysics(toVessel, skipReason);
                status = (restoredFrom || restoredTo)
                    ? "Restored stock physics (" + skipReason + ")."
                    : "Capture kept stock joints (" + skipReason + ").";
                Debug.LogWarning("[RuntimeWeld][Docking] " + status);
                BackgroundLogger.Log("WARN", status + " (" + fromVessel.vesselName + " + " + toVessel.vesselName + ")");
                ScreenMessages.PostScreenMessage("TrueWeld: " + status, 7f, ScreenMessageStyle.UPPER_CENTER);
                return;
            }

            // Creating a ConfigurableJoint on a physicsless port implicitly adds
            // a Rigidbody that KSP never caches in Part.rb. Give participating
            // ports real KSP-managed bodies first. Stock reroots the source, but
            // the target needs its existing parent connection restored explicitly.
            PromotePort(action.from);
            if (PromotePort(action.to))
            {
                action.to.CreateAttachJoint(action.to.attachMode);
            }

            WeldRegistry.Remove(fromVessel);
            WeldRegistry.Remove(toVessel);

            pendingDocker = action.from;
            pendingDockee = action.to;
            string kind = isGrapple && !isDockPair ? "Grapple" : "Docking";
            status = kind + " capture; waiting for combined vessel to settle...";
            Debug.Log("[RuntimeWeld][Docking] Capture started: " +
                      fromVessel.vesselName + " + " + toVessel.vesselName + ".");
            BackgroundLogger.Log("COUPLE", kind + " capture started: " + fromVessel.vesselName + " + " + toVessel.vesselName + ".");
        }

        private void OnPartCoupleComplete(GameEvents.FromToAction<Part, Part> action)
        {
            if (pendingDocker == null || action.from != pendingDocker || action.to != pendingDockee)
            {
                return;
            }

            pendingDocker = null;
            pendingDockee = null;
            Vessel combinedVessel = action.to != null ? action.to.vessel : null;
            if (combinedVessel == null && action.from != null)
            {
                combinedVessel = action.from.vessel;
            }

            if (combinedVessel == null)
            {
                status = "Docking completed, but the combined vessel was unavailable.";
                return;
            }

            QueueTopologyVessel(combinedVessel);
            topologyGeneration++;
            Debug.Log("[RuntimeWeld][Docking] Logical merge completed: " +
                      combinedVessel.vesselName + " has " +
                      combinedVessel.parts.Count + " parts; queuing one-body reconciliation.");
            BackgroundLogger.Log("COUPLE", "Merged " + combinedVessel.vesselName + " (" + combinedVessel.parts.Count + "p); queued reweld.");
            if (topologyCoroutine == null)
            {
                topologyCoroutine = StartCoroutine(ReconcileTopologyWhenSettled());
            }
        }

        private IEnumerator ReconcileTopologyWhenSettled()
        {
            try
            {
                int observedGeneration;
                do
                {
                    observedGeneration = topologyGeneration;
                    yield return new WaitForFixedUpdate();
                    yield return new WaitForFixedUpdate();
                }
                while (observedGeneration != topologyGeneration);

                List<Vessel> vessels = new List<Vessel>(pendingTopologyVessels.Values);
                pendingTopologyVessels.Clear();
                int tracked = 0;
                int skipped = 0;
                List<Vessel> preparedVessels = new List<Vessel>();

                for (int i = 0; i < vessels.Count; i++)
                {
                    Vessel vessel = vessels[i];
                    if (!IsVesselLiveAndUnpacked(vessel))
                    {
                        skipped++;
                        continue;
                    }

                    if (vessel.parts.Count < 2)
                    {
                        WeldRegistry.Remove(vessel);
                        continue;
                    }

                    string reason;
                    bool lmpSkip = MultiplayerCompat.ShouldSkipWeld(vessel, out reason);
                    if (lmpSkip || !ValidateParts(vessel, out reason) || vessel.isEVA)
                    {
                        string ineligibleReason = vessel.isEVA ? "EVA unsupported" : reason;
                        if (WeldRegistry.Get(vessel) != null || HasDemotedPhysicalParts(vessel))
                        {
                            RestoreStockPhysics(vessel, ineligibleReason);
                        }
                        else
                        {
                            WeldRegistry.Remove(vessel);
                        }
                        skipped++;
                        if (lmpSkip)
                        {
                            lmpSkipReasons[vessel.GetInstanceID()] = ineligibleReason;
                        }
                        else
                        {
                            autoWeldSkipSignatures[vessel.GetInstanceID()] = vessel.parts.Count;
                        }
                        string skipMsg = "Skipped weld for " + vessel.vesselName + ": " + ineligibleReason;
                        Debug.LogWarning("[RuntimeWeld][Topology] " + skipMsg);
                        BackgroundLogger.Log("WARN", skipMsg);
                        ScreenMessages.PostScreenMessage("TrueWeld: " + skipMsg, 6f, ScreenMessageStyle.UPPER_CENTER);
                        continue;
                    }

                    try
                    {
                        PrepareVesselForWeld(vessel);
                        preparedVessels.Add(vessel);
                    }
                    catch (Exception exception)
                    {
                        WeldRegistry.Remove(vessel);
                        skipped++;
                        Debug.LogError("[RuntimeWeld] Automatic topology reweld failed for " +
                                       vessel.vesselName + ": " + exception);
                        BackgroundLogger.Log("ERROR", "Prepare failed for " + vessel.vesselName + ": " + exception);
                    }
                }

                if (preparedVessels.Count == 0)
                {
                    status = skipped > 0
                        ? "Topology settled (" + skipped + " skipped)."
                        : "Ready.";
                    yield break;
                }

                // Preserve the same joint-before-body ordering as a manual weld.
                yield return null;

                for (int i = 0; i < preparedVessels.Count; i++)
                {
                    Vessel vessel = preparedVessels[i];
                    if (!IsVesselLiveAndUnpacked(vessel))
                    {
                        WeldRegistry.Remove(vessel);
                        preparedVessels.RemoveAt(i--);
                        skipped++;
                        continue;
                    }

                    try
                    {
                        DemotePreparedParts(vessel);
                    }
                    catch (Exception exception)
                    {
                        WeldRegistry.Remove(vessel);
                        preparedVessels.RemoveAt(i--);
                        skipped++;
                        Debug.LogError("[RuntimeWeld] Automatic topology body demotion failed for " +
                                       vessel.vesselName + ": " + exception);
                        BackgroundLogger.Log("ERROR", "Demotion failed for " + vessel.vesselName + ": " + exception);
                    }
                }

                yield return null;

                for (int i = 0; i < preparedVessels.Count; i++)
                {
                    Vessel vessel = preparedVessels[i];
                    if (!IsVesselLiveAndUnpacked(vessel))
                    {
                        WeldRegistry.Remove(vessel);
                        preparedVessels.RemoveAt(i--);
                        skipped++;
                        continue;
                    }

                    try
                    {
                        RepairLogicalTransformHierarchy(vessel);
                    }
                    catch (Exception exception)
                    {
                        WeldRegistry.Remove(vessel);
                        preparedVessels.RemoveAt(i--);
                        skipped++;
                        Debug.LogError("[RuntimeWeld] Transform repair failed for " +
                                       vessel.vesselName + ": " + exception);
                        BackgroundLogger.Log("ERROR", "Transform repair failed for " + vessel.vesselName + ": " + exception);
                    }
                }

                Physics.SyncTransforms();
                yield return null;

                List<Vessel> weldedVessels = new List<Vessel>();
                for (int i = 0; i < preparedVessels.Count; i++)
                {
                    Vessel vessel = preparedVessels[i];
                    if (!IsVesselLiveAndUnpacked(vessel))
                    {
                        WeldRegistry.Remove(vessel);
                        skipped++;
                        continue;
                    }

                    int bodies = TelemetryRecorder.CountPhysicalBodies(vessel);
                    int joints = TelemetryRecorder.CountAttachmentJoints(vessel);
                    int physicsJoints = CountPhysicsJoints(vessel);
                    int hierarchyMismatches = CountTransformParentMismatches(vessel);
                    int colliderBodyMismatches = CountColliderBodyMismatches(vessel);
                    if (bodies != 1 || joints != 0 || physicsJoints != 0 ||
                        hierarchyMismatches != 0 || colliderBodyMismatches != 0)
                    {
                        WeldRegistry.Remove(vessel);
                        skipped++;
                        string snapshot = WeldRegistry.GetPhysicsSnapshot(vessel);
                        Debug.LogError("[RuntimeWeld][Topology] " + vessel.vesselName +
                                       " did not converge to one body. " + snapshot);
                        BackgroundLogger.Log("ERROR", vessel.vesselName + " did not converge to one body. " + snapshot);
                        continue;
                    }

                    WeldRegistry.Register(vessel);
                    WeldRegistry.UpdateMassProperties(vessel);
                    weldedVessels.Add(vessel);
                    tracked++;
                }

                for (int i = 0; i < weldedVessels.Count; i++)
                {
                    Vessel vessel = weldedVessels[i];
                    string summary = vessel.vesselName + ": " +
                                     vessel.parts.Count + " logical parts -> " +
                                     TelemetryRecorder.CountPhysicalBodies(vessel) + " Rigidbody, " +
                                     TelemetryRecorder.CountAttachmentJoints(vessel) + " attachment joints.";
                    Debug.Log("[RuntimeWeld][Topology] " + summary);
                    BackgroundLogger.Log("WELD", summary);
                    LogPhysicsSnapshot(vessel, "topology+2-fixed");
                }

                status = "Topology settled: " + tracked + " resulting vessel" +
                         (tracked == 1 ? String.Empty : "s") + " welded" +
                         (skipped > 0 ? "; " + skipped + " skipped" : String.Empty) + ".";
                if (tracked > 0 || skipped > 0)
                {
                    ScreenMessages.PostScreenMessage("TrueWeld: " + status, 5f, ScreenMessageStyle.UPPER_CENTER);
                }

                if (weldedVessels.Count > 0)
                {
                    StartCoroutine(LogDelayedTopologySnapshots(weldedVessels));
                }
            }
            finally
            {
                topologyCoroutine = null;
                if (pendingTopologyVessels.Count > 0)
                {
                    topologyCoroutine = StartCoroutine(ReconcileTopologyWhenSettled());
                }
            }
        }

        private IEnumerator LogDelayedTopologySnapshots(List<Vessel> vessels)
        {
            for (int i = 0; i < 8; i++)
            {
                yield return new WaitForFixedUpdate();
            }

            for (int i = 0; i < vessels.Count; i++)
            {
                Vessel vessel = vessels[i];
                if (IsVesselLiveAndUnpacked(vessel) && WeldRegistry.IsWelded(vessel))
                {
                    LogPhysicsSnapshot(vessel, "topology+10-fixed");
                }
            }
        }

        private static bool IsVesselLiveAndUnpacked(Vessel vessel)
        {
            return vessel != null &&
                   vessel.rootPart != null &&
                   vessel.state != Vessel.State.DEAD &&
                   vessel.loaded &&
                   vessel.parts != null &&
                   vessel.parts.Count > 0 &&
                   !vessel.packed;
        }

        private void QueueTopologyVessel(Vessel vessel)
        {
            if (vessel != null)
            {
                pendingTopologyVessels[vessel.id] = vessel;
            }
        }

        private void SaveSettingsStatus()
        {
            status = RuntimeWeldSettings.Save()
                ? "Topology settings saved."
                : "Could not save topology settings; see KSP.log.";
        }

        private static void LogPhysicsSnapshot(Vessel vessel, string context)
        {
            if (vessel != null)
            {
                string msg = context + "; vessel=" +
                             vessel.vesselName + "; id=" + vessel.id.ToString("N") + "; " +
                             WeldRegistry.GetPhysicsSnapshot(vessel);
                Debug.Log("[RuntimeWeld][Physics] " + msg);
                BackgroundLogger.Log("PHYSICS", msg);
            }
        }

        private static void PrepareVesselForWeld(Vessel vessel)
        {
            if (!IsVesselLiveAndUnpacked(vessel))
            {
                throw new InvalidOperationException("Vessel is unavailable or packed.");
            }

            StockInertia.Capture(vessel);

            // Destroy every structural and auto-strut joint first. Unity refuses
            // to remove a Rigidbody while any Joint still depends on
            // it, even when both Components were queued for destruction together.
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                part.ReleaseAutoStruts();
                if (part != vessel.rootPart && part.attachJoint != null)
                {
                    part.attachJoint.DestroyJoint();
                }
            }

            DestroyFairingPayloadJoints(vessel);
            DestroySecondaryPartJoints(vessel);
            DestroyPhysicsJointComponents(vessel);
        }

        private static void DestroySecondaryPartJoints(Vessel vessel)
        {
            int strutJoints = 0;
            int sameVesselDockJoints = 0;
            int grappleJoints = 0;
            int grapplePivots = 0;
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];

                CompoundParts.CModuleStrut strut =
                    part.FindModuleImplementing<CompoundParts.CModuleStrut>();
                if (strut != null && strut.strutJoint != null)
                {
                    strut.strutJoint.DestroyJoint();
                    strut.strutJoint = null;
                    strutJoints++;
                }

                List<ModuleDockingNode> dockingNodes = part.FindModulesImplementing<ModuleDockingNode>();
                for (int d = 0; d < dockingNodes.Count; d++)
                {
                    ModuleDockingNode dockingNode = dockingNodes[d];
                    if (dockingNode != null && dockingNode.sameVesselDockJoint != null)
                    {
                        dockingNode.sameVesselDockJoint.DestroyJoint();
                        dockingNode.sameVesselDockJoint = null;
                        sameVesselDockJoints++;
                    }
                }

                List<ModuleGrappleNode> grappleNodes = part.FindModulesImplementing<ModuleGrappleNode>();
                for (int g = 0; g < grappleNodes.Count; g++)
                {
                    ModuleGrappleNode grapple = grappleNodes[g];
                    if (grapple == null)
                    {
                        continue;
                    }

                    // CRITICAL: ActiveJoint.Terminate() calls SetDriveMode(Park), not NoJoint,
                    // while nulling moduleHost/pJoint. updateGrappleTransform() only skips when
                    // driveMode == NoJoint and does NOT null-check pivotJoint. Always switch to
                    // NoJoint FIRST, then Terminate(), and keep the terminated object non-null.
                    if (GrapplePivotJointField != null)
                    {
                        ActiveJointPivot pivot = GrapplePivotJointField.GetValue(grapple) as ActiveJointPivot;
                        if (pivot != null && pivot.isValid && pivot.driveMode != ActiveJoint.DriveMode.NoJoint)
                        {
                            pivot.SetDriveMode(ActiveJoint.DriveMode.NoJoint);
                            pivot.Terminate();
                            grapplePivots++;
                        }
                    }

                    if (GrappleJointField != null)
                    {
                        PartJoint grabJoint = GrappleJointField.GetValue(grapple) as PartJoint;
                        if (grabJoint != null)
                        {
                            grabJoint.DestroyJoint();
                            GrappleJointField.SetValue(grapple, null);
                            grappleJoints++;
                        }
                    }
                }
            }

            if (strutJoints > 0 || sameVesselDockJoints > 0 || grappleJoints > 0 || grapplePivots > 0)
            {
                Debug.Log("[RuntimeWeld] Removed secondary PartJoint wrappers: " +
                          "strut=" + strutJoints +
                          ", sameVesselDock=" + sameVesselDockJoints +
                          ", grappleJoint=" + grappleJoints +
                          ", grapplePivot=" + grapplePivots + ".");
            }
        }

        private static void DestroyPhysicsJointComponents(Vessel vessel)
        {
            // PartJoint.DestroyJoint covers the logical tree joints, but docking
            // can leave rotation/capture joints that are owned by a
            // docking module rather than exposed as Part.attachJoint. Queue every
            // actual physics joint for destruction before any source Rigidbody is
            // demoted. Destroy is intentionally deferred; both weld coroutines
            // provide a frame barrier before DemotePreparedParts.
            HashSet<int> jointIds = new HashSet<int>();
            Dictionary<string, int> jointTypes = new Dictionary<string, int>();
            if (CountTransformParentMismatches(vessel) == 0)
            {
                Joint[] joints = vessel.rootPart.GetComponentsInChildren<Joint>(true);
                QueueDestroyJoints(joints, jointIds, jointTypes);
            }
            else
            {
                for (int i = 0; i < vessel.parts.Count; i++)
                {
                    Joint[] joints = vessel.parts[i].GetComponentsInChildren<Joint>(true);
                    QueueDestroyJoints(joints, jointIds, jointTypes);
                }
            }

            if (jointIds.Count > 0)
            {
                Debug.Log("[RuntimeWeld] Queued " + jointIds.Count +
                          " Unity Joint component" +
                          (jointIds.Count == 1 ? String.Empty : "s") +
                          " for removal before body consolidation: " +
                          FormatJointTypeCounts(jointTypes) + ".");
            }
        }

        private static void QueueDestroyJoints(
            Joint[] joints,
            HashSet<int> jointIds,
            Dictionary<string, int> jointTypes)
        {
            for (int j = 0; j < joints.Length; j++)
            {
                Joint joint = joints[j];
                if (joint != null && jointIds.Add(joint.GetInstanceID()))
                {
                    string typeName = joint.GetType().Name;
                    int typeCount;
                    jointTypes.TryGetValue(typeName, out typeCount);
                    jointTypes[typeName] = typeCount + 1;
                    UnityEngine.Object.Destroy(joint);
                }
            }
        }

        private static void DestroyFairingPayloadJoints(Vessel vessel)
        {
            if (FairingPayloadJointField == null)
            {
                throw new MissingFieldException("ModuleProceduralFairing.payloadJoint was not found.");
            }

            int destroyed = 0;
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                ModuleProceduralFairing fairing =
                    vessel.parts[i].FindModuleImplementing<ModuleProceduralFairing>();
                if (fairing == null)
                {
                    continue;
                }

                PartJoint payloadJoint = FairingPayloadJointField.GetValue(fairing) as PartJoint;
                if (payloadJoint != null)
                {
                    payloadJoint.DestroyJoint();
                    FairingPayloadJointField.SetValue(fairing, null);
                    destroyed++;
                }
            }

            if (destroyed > 0)
            {
                Debug.Log("[RuntimeWeld] Removed " + destroyed +
                          " procedural-fairing payload joint" +
                          (destroyed == 1 ? String.Empty : "s") + ".");
            }
        }

        private static void DemotePreparedParts(Vessel vessel)
        {
            if (!IsVesselLiveAndUnpacked(vessel))
            {
                throw new InvalidOperationException("Vessel is unavailable or packed.");
            }

            List<Part> candidates = new List<Part>();
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part != vessel.rootPart &&
                    part.physicalSignificance == Part.PhysicalSignificance.FULL)
                {
                    candidates.Add(part);
                }
            }

            candidates.Sort(delegate(Part left, Part right)
            {
                return GetDepth(right).CompareTo(GetDepth(left));
            });

            for (int i = 0; i < candidates.Count; i++)
            {
                candidates[i].DemoteToPhysicslessPart();
            }

            // ModuleDockingNode normally disables its FSM when its Part becomes
            // physicsless. Keep every stock docking FSM active: its forces route
            // through Part.AddForce* and direct velocity reads are adapted by
            // DockingNodeVelocityPatch.
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                List<ModuleDockingNode> dockingNodes =
                    vessel.parts[i].FindModulesImplementing<ModuleDockingNode>();
                for (int d = 0; d < dockingNodes.Count; d++)
                {
                    dockingNodes[d].PromoteToPhysicalPart();
                }
            }
        }

        private static void RepairLogicalTransformHierarchy(Vessel vessel)
        {
            List<Part> mismatchedParts = new List<Part>();
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part != vessel.rootPart && part.parent != null &&
                    part.partTransform.parent != part.parent.partTransform)
                {
                    mismatchedParts.Add(part);
                }
            }

            if (mismatchedParts.Count == 0)
            {
                return;
            }

            // Docking calls Part.setParent(), which updates the logical tree but
            // does not parent an already-physicsless docking-port Transform to
            // the destination port. Detach mismatches first to avoid transient
            // cycles left by SetHierarchyRoot(), then rebuild in logical order
            // without changing any world-space pose.
            for (int i = 0; i < mismatchedParts.Count; i++)
            {
                mismatchedParts[i].partTransform.SetParent(null, true);
            }

            mismatchedParts.Sort(delegate(Part left, Part right)
            {
                return GetDepth(left).CompareTo(GetDepth(right));
            });

            for (int i = 0; i < mismatchedParts.Count; i++)
            {
                Part part = mismatchedParts[i];
                part.partTransform.SetParent(part.parent.partTransform, true);
            }

            Debug.Log("[RuntimeWeld][Topology] Repaired " + mismatchedParts.Count +
                      " logical-to-Transform parent relationship" +
                      (mismatchedParts.Count == 1 ? String.Empty : "s") +
                      " after source Rigidbody destruction.");
        }

        private static bool Validate(Vessel vessel, out string rejection)
        {
            if (!harmonyApplied)
            {
                rejection = "Harmony mass correction is unavailable.";
                return false;
            }

            if (vessel == null || vessel.rootPart == null)
            {
                rejection = "Vessel is unavailable.";
                return false;
            }

            if (vessel.isEVA)
            {
                rejection = "EVA vessels are unsupported.";
                return false;
            }

            if (vessel.packed)
            {
                rejection = "Wait until the vessel is off rails.";
                return false;
            }

            if (vessel.parts.Count < 2)
            {
                rejection = "The vessel already has only one logical part.";
                return false;
            }

            if (MultiplayerCompat.ShouldSkipWeld(vessel, out rejection))
            {
                return false;
            }

            return ValidateParts(vessel, out rejection);
        }

        private static bool ValidateParts(Vessel vessel, out string rejection)
        {
            if (vessel == null || vessel.parts == null)
            {
                rejection = "Vessel parts are unavailable.";
                return false;
            }

            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part == null)
                {
                    continue;
                }

                string partTitle = part.partInfo != null ? part.partInfo.title : part.name;
                if (part.isLaunchClamp())
                {
                    rejection = "Launch clamps are unsupported; release them first.";
                    return false;
                }

                for (int j = 0; j < part.Modules.Count; j++)
                {
                    PartModule module = part.Modules[j];
                    if (module == null)
                    {
                        continue;
                    }

                    string moduleName = module.moduleName ?? String.Empty;
                    if (module is ModuleWheelBase || moduleName == "ModuleWheelBase")
                    {
                        rejection = "Wheels are unsupported: " + partTitle;
                        return false;
                    }

                    if (module is ModuleAsteroid || module is ModuleComet ||
                        moduleName == "ModuleAsteroid" || moduleName == "ModuleComet")
                    {
                        rejection = "Asteroids/comets are unsupported: " + partTitle;
                        return false;
                    }

                    if (module is KerbalSeat || moduleName == "KerbalSeat")
                    {
                        rejection = "External command seats are unsupported: " + partTitle;
                        return false;
                    }

                    if (module is ModuleGrappleNode)
                    {
                        ModuleGrappleNode grapple = (ModuleGrappleNode)module;
                        bool sameVessel = GrappleSameVesselField != null &&
                                          (bool)GrappleSameVesselField.GetValue(grapple);
                        if (sameVessel || grapple.state == "Grappled (same vessel)")
                        {
                            rejection = "Same-vessel grapple is unsupported: " + partTitle;
                            return false;
                        }

                        if (GrapplePivotJointField != null)
                        {
                            ActiveJointPivot pivot = GrapplePivotJointField.GetValue(grapple) as ActiveJointPivot;
                            if (pivot != null &&
                                pivot.driveMode != ActiveJoint.DriveMode.Park &&
                                pivot.driveMode != ActiveJoint.DriveMode.NoJoint)
                            {
                                rejection = "Unlocked grapple pivot is unsupported (lock pivot first): " + partTitle;
                                return false;
                            }
                        }
                    }

                    if (moduleName.IndexOf("Robotic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        moduleName.IndexOf("Servo", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        rejection = "Robotics/servos are unsupported: " + partTitle + " (" + moduleName + ")";
                        return false;
                    }
                }
            }

            rejection = null;
            return true;
        }

        private static int GetDepth(Part part)
        {
            int depth = 0;
            Part cursor = part.parent;
            while (cursor != null)
            {
                depth++;
                cursor = cursor.parent;
            }

            return depth;
        }

        internal static int CountPhysicsJoints(Vessel vessel)
        {
            // A converged weld is one transform tree. Traverse it only once.
            if (WeldRegistry.IsWelded(vessel) && CountTransformParentMismatches(vessel) == 0)
            {
                return vessel.rootPart.GetComponentsInChildren<Joint>(true).Length;
            }

            HashSet<int> jointIds = new HashSet<int>();
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Joint[] joints = vessel.parts[i].GetComponentsInChildren<Joint>(true);
                for (int j = 0; j < joints.Length; j++)
                {
                    if (joints[j] != null)
                    {
                        jointIds.Add(joints[j].GetInstanceID());
                    }
                }
            }

            return jointIds.Count;
        }

        internal static int CountTransformParentMismatches(Vessel vessel)
        {
            int mismatches = 0;
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part != vessel.rootPart &&
                    (part.parent == null ||
                     part.partTransform.parent != part.parent.partTransform))
                {
                    mismatches++;
                }
            }

            return mismatches;
        }

        internal static int CountColliderBodyMismatches(Vessel vessel)
        {
            if (vessel == null || vessel.rootPart == null || vessel.rootPart.rb == null)
            {
                return -1;
            }

            Rigidbody rootBody = vessel.rootPart.rb;
            HashSet<int> colliderIds = new HashSet<int>();
            int mismatches = 0;
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Collider[] colliders = vessel.parts[i].GetPartColliders();
                for (int j = 0; j < colliders.Length; j++)
                {
                    Collider collider = colliders[j];
                    if (collider != null && collider.enabled &&
                        collider.gameObject.activeInHierarchy &&
                        colliderIds.Add(collider.GetInstanceID()) &&
                        collider.attachedRigidbody != rootBody)
                    {
                        mismatches++;
                    }
                }
            }

            return mismatches;
        }

        private static string FormatJointTypeCounts(Dictionary<string, int> counts)
        {
            List<string> entries = new List<string>();
            foreach (KeyValuePair<string, int> entry in counts)
            {
                entries.Add(entry.Key + "=" + entry.Value);
            }

            entries.Sort(StringComparer.Ordinal);
            return String.Join(",", entries.ToArray());
        }
    }
}
