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
        private const string VersionString = "0.3.0-beta.3";
        private const string HarmonyId = "ksp.physicsoptimization.runtimeweldprototype";
        private const float HealthHeartbeatIntervalSeconds = 30f;
        private const float DeferredRetryIntervalSeconds = 1.0f;

        private static bool harmonyAttempted;
        private static bool harmonyApplied;
        private static readonly bool LabMode = Environment.GetCommandLineArgs().Contains("-trueweld-lab");
        private static readonly HashSet<Guid> weldTransitioningVessels = new HashSet<Guid>();
        private static Guid activeManualWeldVesselId;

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
        private readonly List<int> deferredRetryKeys = new List<int>();
        private readonly List<Vessel> deferredRetryVessels = new List<Vessel>();
        private readonly List<Guid> staleTransitionIds = new List<Guid>();
        private Part pendingDocker;
        private Part pendingDockee;
        private Vessel displayedVessel;
        private float nextStatsRefresh;
        private float nextHeartbeat;
        private float nextDeferredRetry;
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
            ModCompat.ResetForFlightScene();
            RuntimeWeldSettings.Load();
            autoWeldSkipSignatures.Clear();
            lmpSkipReasons.Clear();
            weldTransitioningVessels.Clear();
            activeManualWeldVesselId = Guid.Empty;
            nextHeartbeat = Time.unscaledTime + HealthHeartbeatIntervalSeconds;
            nextDeferredRetry = 0f;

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
            ModCompat.Initialize();
            ModCompat.LogHarmonyAudit(HarmonyId);

            BackgroundLogger.Log(
                "SESSION",
                "TrueWeld " + VersionString + " flight scene initialized; enabled=" +
                RuntimeWeldSettings.Enabled + "; autoReweld=" +
                RuntimeWeldSettings.AutoReweldAfterDecouple + "; includeDetached=" +
                RuntimeWeldSettings.IncludeDetachedVessels + "; harmonyApplied=" +
                harmonyApplied + "; labMode=" + LabMode +
                "; lmpLoaded=" + MultiplayerCompat.IsLoaded +
                "; mods=" + ModCompat.GetActiveSummary() + ".");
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
            deferredRetryKeys.Clear();
            deferredRetryVessels.Clear();
            staleTransitionIds.Clear();
            weldTransitioningVessels.Clear();
            activeManualWeldVesselId = Guid.Empty;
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

            if (CanAutoWeldNow() && lmpSkipReasons.Count > 0 && Time.unscaledTime >= nextDeferredRetry)
            {
                nextDeferredRetry = Time.unscaledTime + DeferredRetryIntervalSeconds;
                RetryDeferredVessels();
            }
        }

        private void RetryDeferredVessels()
        {
            deferredRetryVessels.Clear();
            deferredRetryKeys.Clear();

            List<Vessel> loaded = FlightGlobals.VesselsLoaded;
            if (loaded != null)
            {
                for (int i = 0; i < loaded.Count; i++)
                {
                    Vessel candidate = loaded[i];
                    if (candidate != null &&
                        candidate.parts != null &&
                        candidate.parts.Count >= 2 &&
                        !WeldRegistry.IsWelded(candidate) &&
                        lmpSkipReasons.ContainsKey(candidate.GetInstanceID()))
                    {
                        deferredRetryVessels.Add(candidate);
                    }
                }
            }

            foreach (int key in lmpSkipReasons.Keys)
            {
                bool found = false;
                for (int i = 0; i < deferredRetryVessels.Count; i++)
                {
                    if (deferredRetryVessels[i].GetInstanceID() == key)
                    {
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    deferredRetryKeys.Add(key);
                }
            }

            for (int i = 0; i < deferredRetryKeys.Count; i++)
            {
                lmpSkipReasons.Remove(deferredRetryKeys[i]);
            }

            for (int i = 0; i < deferredRetryVessels.Count; i++)
            {
                TryQueueAutoWeld(deferredRetryVessels[i]);
            }

            deferredRetryKeys.Clear();
            deferredRetryVessels.Clear();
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
                    lmpSkipReasons.Clear();
                    status = saved ? "TrueWeld enabled. Scanning loaded craft..." : "TrueWeld enabled (settings save failed).";
                    QueueEligibleLoadedVessels();
                    if (pendingTopologyVessels.Count == 0 && topologyCoroutine == null && vessel != null)
                    {
                        UpdateActiveVesselStatus(vessel);
                    }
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
            if (vessel == null)
            {
                return;
            }

            WeldedVesselState activeState = WeldRegistry.Get(vessel);
            if (activeState != null && !activeState.Invalidated)
            {
                status = FormatWeldedStatus(vessel, activeState);
                return;
            }

            TryQueueAutoWeld(vessel);
        }

        private static string FormatWeldedStatus(Vessel vessel, WeldedVesselState state)
        {
            if (state == null || state.IsSingleIsland)
            {
                return "Welded: 1 body, 0 physics joints remain.";
            }

            int bodies = TelemetryRecorder.CountPhysicalBodies(vessel);
            int joints = TelemetryRecorder.CountAttachmentJoints(vessel);
            return "Welded: " + bodies + " bodies (" + state.Islands.Count +
                   " islands), " + joints + " boundary attach joints.";
        }

        private void UpdateActiveVesselStatus(Vessel vessel)
        {
            if (vessel == null)
            {
                status = "Ready.";
                return;
            }

            WeldedVesselState activeState = WeldRegistry.Get(vessel);
            if (activeState != null && !activeState.Invalidated)
            {
                status = FormatWeldedStatus(vessel, activeState);
                return;
            }

            string lmpReason;
            if (lmpSkipReasons.TryGetValue(vessel.GetInstanceID(), out lmpReason))
            {
                status = "Deferred: " + lmpReason + ".";
                return;
            }

            if (autoWeldSkipSignatures.ContainsKey(vessel.GetInstanceID()))
            {
                string rejection;
                if (!Validate(vessel, out rejection))
                {
                    status = "Skipped: " + rejection;
                    return;
                }
            }

            if (vessel.packed)
            {
                status = "Skipped: Wait until the vessel is off rails.";
                return;
            }

            status = "Ready.";
        }

        private void OnVesselWasModified(Vessel vessel)
        {
            if (vessel == null)
            {
                return;
            }

            if (WeldRegistry.Get(vessel) != null)
            {
                bool inertiaStale;
                string modReason;
                if (ModCompat.NotifyVesselModified(vessel, out inertiaStale, out modReason))
                {
                    if (inertiaStale)
                    {
                        WeldRegistry.ForceInertiaRecompute(vessel);
                    }

                    WeldRegistry.UpdateMassProperties(vessel);
                }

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

                if (vessel == FlightGlobals.ActiveVessel)
                {
                    status = "Deferred: " + lmpReason + ".";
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

                if (vessel == FlightGlobals.ActiveVessel)
                {
                    status = "Skipped: " + rejection;
                }

                return;
            }

            autoWeldSkipSignatures.Remove(instanceId);
            QueueTopologyVessel(vessel);
            topologyGeneration++;
            if (vessel == FlightGlobals.ActiveVessel)
            {
                status = "Welding " + vessel.vesselName + "...";
            }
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
                if (vessel != null)
                {
                    activeManualWeldVesselId = vessel.id;
                    weldTransitioningVessels.Add(vessel.id);
                }

                // Wait until the end of the current physics work before destroying
                // joints and rigidbodies. This mirrors the timing discipline used by
                // mature joint-management mods.
                yield return new WaitForFixedUpdate();

                if (!IsVesselLiveAndUnpacked(vessel))
                {
                    status = "Vessel became unavailable before welding.";
                    yield break;
                }

                IslandPartition partition = IslandPartitioner.Partition(vessel);
                List<Part> boundaryPartsToReanchor;
                try
                {
                    PrepareVesselForWeld(vessel, partition, out boundaryPartsToReanchor);
                }
                catch (Exception exception)
                {
                    if (IsVesselLiveAndUnpacked(vessel))
                    {
                        weldTransitioningVessels.Remove(vessel.id);
                        RestoreStockPhysics(vessel, "weld exception", force: true);
                        autoWeldSkipSignatures[vessel.GetInstanceID()] = vessel.parts.Count;
                    }
                    else
                    {
                        WeldRegistry.Remove(vessel);
                    }
                    status = "Weld failed; restored stock physics. " + exception.Message;
                    Debug.LogException(exception);
                    BackgroundLogger.Log("ERROR", "Manual weld prepare failed for " + vessel.vesselName + ": " + exception);
                    ScreenMessages.PostScreenMessage("Runtime Weld failed - restored stock physics", 8f, ScreenMessageStyle.UPPER_CENTER);
                    yield break;
                }

                // PartJoint.DestroyJoint() and ReleaseAutoStruts() use deferred
                // Component destruction. Let Unity remove every queued Joint
                // component before asking it to remove a Rigidbody that depended on it.
                yield return null;

                if (!IsVesselLiveAndUnpacked(vessel))
                {
                    WeldRegistry.Remove(vessel);
                    status = "Vessel became unavailable during welding.";
                    yield break;
                }

                try
                {
                    DemotePreparedParts(vessel, partition);
                }
                catch (Exception exception)
                {
                    if (IsVesselLiveAndUnpacked(vessel))
                    {
                        weldTransitioningVessels.Remove(vessel.id);
                        RestoreStockPhysics(vessel, "weld exception", force: true);
                        autoWeldSkipSignatures[vessel.GetInstanceID()] = vessel.parts.Count;
                    }
                    else
                    {
                        WeldRegistry.Remove(vessel);
                    }
                    status = "Weld failed; restored stock physics. " + exception.Message;
                    Debug.LogException(exception);
                    BackgroundLogger.Log("ERROR", "Manual weld demotion failed for " + vessel.vesselName + ": " + exception);
                    ScreenMessages.PostScreenMessage("Runtime Weld failed - restored stock physics", 8f, ScreenMessageStyle.UPPER_CENTER);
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

                try
                {
                    RepairLogicalTransformHierarchy(vessel, partition);
                }
                catch (Exception exception)
                {
                    if (IsVesselLiveAndUnpacked(vessel))
                    {
                        weldTransitioningVessels.Remove(vessel.id);
                        RestoreStockPhysics(vessel, "weld exception", force: true);
                        autoWeldSkipSignatures[vessel.GetInstanceID()] = vessel.parts.Count;
                    }
                    else
                    {
                        WeldRegistry.Remove(vessel);
                    }
                    status = "Weld failed; restored stock physics. " + exception.Message;
                    Debug.LogException(exception);
                    BackgroundLogger.Log("ERROR", "Manual weld transform repair failed for " + vessel.vesselName + ": " + exception);
                    ScreenMessages.PostScreenMessage("Runtime Weld failed - restored stock physics", 8f, ScreenMessageStyle.UPPER_CENTER);
                    yield break;
                }
                Physics.SyncTransforms();
                yield return null;

                if (!IsVesselLiveAndUnpacked(vessel))
                {
                    WeldRegistry.Remove(vessel);
                    status = "Vessel became unavailable after transform repair.";
                    yield break;
                }

                int reanchored = ReanchorBoundaryJoints(vessel, boundaryPartsToReanchor);
                int refreshedWheels = WheelCompat.RefreshWheelTargets(vessel);
                if (reanchored > 0)
                {
                    Physics.SyncTransforms();
                    yield return null;
                    if (!IsVesselLiveAndUnpacked(vessel))
                    {
                        WeldRegistry.Remove(vessel);
                        status = "Vessel became unavailable after boundary joint re-anchor.";
                        yield break;
                    }
                }

                int bodies = TelemetryRecorder.CountPhysicalBodies(vessel);
                int joints = TelemetryRecorder.CountAttachmentJoints(vessel);
                int physicsJoints = CountPhysicsJoints(vessel);
                int hierarchyMismatches = CountTransformParentMismatches(vessel, partition);
                int colliderBodyMismatches = CountColliderBodyMismatches(vessel, partition);
                int strayJoints = CountStrayPhysicsJoints(vessel, partition);
                bool singleIslandOk = !partition.IsSingleIsland || (bodies == 1 && joints == 0 && physicsJoints == 0);
                bool multiIslandOk = bodies == partition.Islands.Count && strayJoints == 0;
                if (!singleIslandOk || !multiIslandOk ||
                    hierarchyMismatches != 0 || colliderBodyMismatches != 0)
                {
                    status = "Weld incomplete: " + bodies + "/" + partition.Islands.Count + " bodies, " + joints +
                             " attachment and " + physicsJoints +
                             " physics joints (" + strayJoints + " stray), " + hierarchyMismatches +
                             " hierarchy and " + colliderBodyMismatches +
                             " collider ownership mismatches remain; restored stock physics.";
                    string snapshot = WeldRegistry.GetPhysicsSnapshot(vessel);
                    Debug.LogError("[RuntimeWeld] " + vessel.vesselName +
                                   " did not converge. " + snapshot);
                    BackgroundLogger.Log("ERROR", vessel.vesselName + " weld incomplete. " + snapshot);
                    weldTransitioningVessels.Remove(vessel.id);
                    RestoreStockPhysics(vessel, "weld did not converge", force: true);
                    autoWeldSkipSignatures[vessel.GetInstanceID()] = vessel.parts.Count;
                    ScreenMessages.PostScreenMessage("Runtime Weld incomplete - restored stock physics", 8f, ScreenMessageStyle.UPPER_CENTER);
                    yield break;
                }

                WeldRegistry.Register(vessel, partition);
                WeldRegistry.UpdateMassProperties(vessel);

                status = partition.IsSingleIsland
                    ? "Welded: 1 body, 0 physics joints remain."
                    : "Welded: " + bodies + " bodies (" + partition.Islands.Count +
                      " islands), " + joints + " boundary attach joints.";
                string okMsg = vessel.vesselName + ": " + vessel.parts.Count +
                               " logical parts -> " + bodies + " Rigidbody" + (bodies == 1 ? String.Empty : "s") +
                               " (" + partition.Islands.Count + " island" + (partition.Islands.Count == 1 ? String.Empty : "s") +
                               "), " + joints + " attachment joints" +
                               (reanchored > 0 ? ", reanchored=" + reanchored : String.Empty) +
                               (refreshedWheels > 0 ? ", refreshedWheels=" + refreshedWheels : String.Empty) + ".";
                Debug.Log("[RuntimeWeld] " + okMsg);
                BackgroundLogger.Log("WELD", okMsg);
                ScreenMessages.PostScreenMessage(
                    "TrueWeld: " + vessel.vesselName + " welded (" + bodies + (bodies == 1 ? " body)" : " bodies)"),
                    5f, ScreenMessageStyle.UPPER_CENTER);
            }
            finally
            {
                if (activeManualWeldVesselId != Guid.Empty &&
                    !pendingTopologyVessels.ContainsKey(activeManualWeldVesselId))
                {
                    weldTransitioningVessels.Remove(activeManualWeldVesselId);
                }

                activeManualWeldVesselId = Guid.Empty;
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

            if (!vessel.packed && vessel.rootPart.rb != null)
            {
                IslandPartition partition = IslandPartitioner.Partition(vessel);
                if (IsConverged(vessel, partition))
                {
                    WeldRegistry.Register(vessel, partition);
                    WeldRegistry.UpdateMassProperties(vessel);
                }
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

        internal static bool IsVesselWeldTransitioning(Vessel vessel)
        {
            return vessel != null && weldTransitioningVessels.Contains(vessel.id);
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
        internal static bool RestoreStockPhysics(Vessel vessel, string reason, bool force = false)
        {
            if (!IsVesselLiveAndUnpacked(vessel))
            {
                if (vessel != null)
                {
                    weldTransitioningVessels.Remove(vessel.id);
                }
                WeldRegistry.Remove(vessel);
                return false;
            }

            bool wasTracked = WeldRegistry.Get(vessel) != null;
            bool hasDemoted = HasDemotedPhysicalParts(vessel);
            if (!force && !wasTracked && !hasDemoted)
            {
                weldTransitioningVessels.Remove(vessel.id);
                return false;
            }

            Rigidbody rootBody = vessel.rootPart.rb;
            Vector3 rootVel = rootBody != null ? rootBody.velocity : Vector3.zero;
            Vector3 rootAngVel = rootBody != null ? rootBody.angularVelocity : Vector3.zero;
            Vector3 rootWorldCoM = rootBody != null ? rootBody.worldCenterOfMass : vessel.rootPart.partTransform.position;

            // Remove tracking and transition state BEFORE promoting or resetting joints
            // so AutoStrutPatch, MassPropertiesPatch, and InertiaPropertiesPatch
            // immediately stand down and Pass 4/5 ResetJoints() re-enables stock autostruts.
            weldTransitioningVessels.Remove(vessel.id);
            WeldRegistry.Remove(vessel);

            // Clean up any stray uncached Rigidbodies on stock-physicsless non-root
            // parts before Pass 1 (e.g., left behind by a stray joint before failure).
            int strayRemoved = 0;
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part == null || part == vessel.rootPart ||
                    part.rb != null || !StockInertia.IsStockPhysicsless(part) ||
                    part.GetComponent<Joint>() != null)
                {
                    continue;
                }

                Rigidbody[] strayRbs = part.GetComponents<Rigidbody>();
                for (int r = 0; r < strayRbs.Length; r++)
                {
                    Rigidbody strayRb = strayRbs[r];
                    if (strayRb != null && strayRb != rootBody && strayRb != part.servoRb)
                    {
                        UnityEngine.Object.Destroy(strayRb);
                        strayRemoved++;
                    }
                }
            }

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

            // Pass 4: Recreate stock attach joints now that all physical bodies exist,
            // and reconnect any boundary island root whose logical parent was just
            // promoted back to a physical Rigidbody.
            HashSet<uint> promotedIds = new HashSet<uint>();
            for (int i = 0; i < toPromote.Count; i++)
            {
                promotedIds.Add(toPromote[i].flightID);
            }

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

            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part == null || part == vessel.rootPart || promotedIds.Contains(part.flightID) ||
                    part.rb == null || part.parent == null)
                {
                    continue;
                }

                bool isAttached = PartAttachedField == null || (bool)PartAttachedField.GetValue(part);
                if (!isAttached)
                {
                    continue;
                }

                if (promotedIds.Contains(part.parent.flightID))
                {
                    if (part.attachJoint != null)
                    {
                        part.attachJoint.DestroyJoint();
                    }

                    part.CreateAttachJoint(part.attachMode);
                    part.ResetJoints();
                }
                else if (part.attachJoint == null)
                {
                    part.CreateAttachJoint(part.attachMode);
                    part.ResetJoints();
                }
            }

            WheelCompat.RefreshWheelTargets(vessel);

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
                         (strayRemoved > 0 ? ", strayRbsRemoved=" + strayRemoved : String.Empty) +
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

            weldTransitioningVessels.Add(fromVessel.id);
            weldTransitioningVessels.Add(toVessel.id);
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

            weldTransitioningVessels.Add(combinedVessel.id);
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
                Dictionary<Guid, IslandPartition> preparedPartitions = new Dictionary<Guid, IslandPartition>();
                Dictionary<Guid, List<Part>> preparedReanchors = new Dictionary<Guid, List<Part>>();

                for (int i = 0; i < vessels.Count; i++)
                {
                    Vessel vessel = vessels[i];
                    if (!IsVesselLiveAndUnpacked(vessel))
                    {
                        if (vessel != null && !pendingTopologyVessels.ContainsKey(vessel.id))
                        {
                            weldTransitioningVessels.Remove(vessel.id);
                        }
                        skipped++;
                        continue;
                    }

                    if (vessel.parts.Count < 2)
                    {
                        if (!pendingTopologyVessels.ContainsKey(vessel.id))
                        {
                            weldTransitioningVessels.Remove(vessel.id);
                        }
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
                            if (!pendingTopologyVessels.ContainsKey(vessel.id))
                            {
                                weldTransitioningVessels.Remove(vessel.id);
                            }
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
                        IslandPartition partition = IslandPartitioner.Partition(vessel);
                        List<Part> reanchorList;
                        PrepareVesselForWeld(vessel, partition, out reanchorList);
                        preparedVessels.Add(vessel);
                        preparedPartitions[vessel.id] = partition;
                        preparedReanchors[vessel.id] = reanchorList;
                    }
                    catch (Exception exception)
                    {
                        if (IsVesselLiveAndUnpacked(vessel))
                        {
                            weldTransitioningVessels.Remove(vessel.id);
                            RestoreStockPhysics(vessel, "weld exception", force: true);
                            autoWeldSkipSignatures[vessel.GetInstanceID()] = vessel.parts.Count;
                        }
                        else
                        {
                            if (!pendingTopologyVessels.ContainsKey(vessel.id))
                            {
                                weldTransitioningVessels.Remove(vessel.id);
                            }
                            WeldRegistry.Remove(vessel);
                        }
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
                        if (vessel != null && !pendingTopologyVessels.ContainsKey(vessel.id))
                        {
                            weldTransitioningVessels.Remove(vessel.id);
                        }
                        WeldRegistry.Remove(vessel);
                        preparedVessels.RemoveAt(i--);
                        skipped++;
                        continue;
                    }

                    try
                    {
                        DemotePreparedParts(vessel, preparedPartitions[vessel.id]);
                    }
                    catch (Exception exception)
                    {
                        if (IsVesselLiveAndUnpacked(vessel))
                        {
                            weldTransitioningVessels.Remove(vessel.id);
                            RestoreStockPhysics(vessel, "weld exception", force: true);
                            autoWeldSkipSignatures[vessel.GetInstanceID()] = vessel.parts.Count;
                        }
                        else
                        {
                            if (!pendingTopologyVessels.ContainsKey(vessel.id))
                            {
                                weldTransitioningVessels.Remove(vessel.id);
                            }
                            WeldRegistry.Remove(vessel);
                        }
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
                        if (vessel != null && !pendingTopologyVessels.ContainsKey(vessel.id))
                        {
                            weldTransitioningVessels.Remove(vessel.id);
                        }
                        WeldRegistry.Remove(vessel);
                        preparedVessels.RemoveAt(i--);
                        skipped++;
                        continue;
                    }

                    try
                    {
                        RepairLogicalTransformHierarchy(vessel, preparedPartitions[vessel.id]);
                    }
                    catch (Exception exception)
                    {
                        if (IsVesselLiveAndUnpacked(vessel))
                        {
                            weldTransitioningVessels.Remove(vessel.id);
                            RestoreStockPhysics(vessel, "weld exception", force: true);
                            autoWeldSkipSignatures[vessel.GetInstanceID()] = vessel.parts.Count;
                        }
                        else
                        {
                            if (!pendingTopologyVessels.ContainsKey(vessel.id))
                            {
                                weldTransitioningVessels.Remove(vessel.id);
                            }
                            WeldRegistry.Remove(vessel);
                        }
                        preparedVessels.RemoveAt(i--);
                        skipped++;
                        Debug.LogError("[RuntimeWeld] Transform repair failed for " +
                                       vessel.vesselName + ": " + exception);
                        BackgroundLogger.Log("ERROR", "Transform repair failed for " + vessel.vesselName + ": " + exception);
                    }
                }

                Physics.SyncTransforms();
                yield return null;

                bool anyReanchored = false;
                for (int i = 0; i < preparedVessels.Count; i++)
                {
                    Vessel vessel = preparedVessels[i];
                    if (!IsVesselLiveAndUnpacked(vessel))
                    {
                        if (vessel != null && !pendingTopologyVessels.ContainsKey(vessel.id))
                        {
                            weldTransitioningVessels.Remove(vessel.id);
                        }
                        WeldRegistry.Remove(vessel);
                        preparedVessels.RemoveAt(i--);
                        skipped++;
                        continue;
                    }

                    int reanchored = ReanchorBoundaryJoints(vessel, preparedReanchors[vessel.id]);
                    WheelCompat.RefreshWheelTargets(vessel);
                    if (reanchored > 0)
                    {
                        anyReanchored = true;
                    }
                }

                if (anyReanchored)
                {
                    Physics.SyncTransforms();
                    yield return null;
                }

                List<Vessel> weldedVessels = new List<Vessel>();
                for (int i = 0; i < preparedVessels.Count; i++)
                {
                    Vessel vessel = preparedVessels[i];
                    if (!IsVesselLiveAndUnpacked(vessel))
                    {
                        if (vessel != null && !pendingTopologyVessels.ContainsKey(vessel.id))
                        {
                            weldTransitioningVessels.Remove(vessel.id);
                        }
                        WeldRegistry.Remove(vessel);
                        skipped++;
                        continue;
                    }

                    IslandPartition partition = preparedPartitions[vessel.id];
                    int bodies = TelemetryRecorder.CountPhysicalBodies(vessel);
                    int joints = TelemetryRecorder.CountAttachmentJoints(vessel);
                    int physicsJoints = CountPhysicsJoints(vessel);
                    int hierarchyMismatches = CountTransformParentMismatches(vessel, partition);
                    int colliderBodyMismatches = CountColliderBodyMismatches(vessel, partition);
                    int strayJoints = CountStrayPhysicsJoints(vessel, partition);
                    bool singleIslandOk = !partition.IsSingleIsland || (bodies == 1 && joints == 0 && physicsJoints == 0);
                    bool multiIslandOk = bodies == partition.Islands.Count && strayJoints == 0;
                    if (!singleIslandOk || !multiIslandOk ||
                        hierarchyMismatches != 0 || colliderBodyMismatches != 0)
                    {
                        skipped++;
                        string snapshot = WeldRegistry.GetPhysicsSnapshot(vessel);
                        Debug.LogError("[RuntimeWeld][Topology] " + vessel.vesselName +
                                       " did not converge. " + snapshot);
                        BackgroundLogger.Log("ERROR", vessel.vesselName + " did not converge. " + snapshot);
                        weldTransitioningVessels.Remove(vessel.id);
                        RestoreStockPhysics(vessel, "weld did not converge", force: true);
                        autoWeldSkipSignatures[vessel.GetInstanceID()] = vessel.parts.Count;
                        continue;
                    }

                    WeldRegistry.Register(vessel, partition);
                    WeldRegistry.UpdateMassProperties(vessel);
                    if (!pendingTopologyVessels.ContainsKey(vessel.id))
                    {
                        weldTransitioningVessels.Remove(vessel.id);
                    }
                    weldedVessels.Add(vessel);
                    tracked++;
                }

                for (int i = 0; i < weldedVessels.Count; i++)
                {
                    Vessel vessel = weldedVessels[i];
                    IslandPartition partition = preparedPartitions[vessel.id];
                    string summary = vessel.vesselName + ": " +
                                     vessel.parts.Count + " logical parts -> " +
                                     TelemetryRecorder.CountPhysicalBodies(vessel) + " Rigidbody" +
                                     (partition.IsSingleIsland ? String.Empty : "s (" + partition.Islands.Count + " islands)") + ", " +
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
                staleTransitionIds.Clear();
                foreach (Guid id in weldTransitioningVessels)
                {
                    if (id != activeManualWeldVesselId && !pendingTopologyVessels.ContainsKey(id))
                    {
                        staleTransitionIds.Add(id);
                    }
                }

                for (int i = 0; i < staleTransitionIds.Count; i++)
                {
                    weldTransitioningVessels.Remove(staleTransitionIds[i]);
                }

                staleTransitionIds.Clear();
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
                weldTransitioningVessels.Add(vessel.id);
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

        private static void PrepareVesselForWeld(
            Vessel vessel,
            IslandPartition partition,
            out List<Part> boundaryPartsToReanchor)
        {
            if (!IsVesselLiveAndUnpacked(vessel))
            {
                throw new InvalidOperationException("Vessel is unavailable or packed.");
            }

            StockInertia.Capture(vessel);
            boundaryPartsToReanchor = new List<Part>();

            // Collect Unity Joint IDs that MUST survive consolidation:
            // Breaking Ground servoJoint/pJoint components and unlocked Klaw pivots.
            HashSet<int> preservedJointIds = new HashSet<int>();
            int servoJointsPreserved = RoboticsCompat.CollectPreservedServoJointIds(vessel, preservedJointIds);
            IslandPartitioner.CollectUnlockedGrappleJointIds(vessel, preservedJointIds);

            // Identify Rigidbodies (including uncached stray components) that will
            // be destroyed when non-root parts inside each island are demoted.
            HashSet<int> doomedRbIds = new HashSet<int>();
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part == null ||
                    partition.IsIslandRoot(part) ||
                    IslandPartitioner.IsBoundaryPart(part))
                {
                    continue;
                }

                Rigidbody[] rbs = part.GetComponents<Rigidbody>();
                for (int r = 0; r < rbs.Length; r++)
                {
                    Rigidbody rb = rbs[r];
                    if (rb != null && rb != vessel.rootPart.rb && rb != part.servoRb)
                    {
                        doomedRbIds.Add(rb.GetInstanceID());
                    }
                }
            }

            // Destroy every internal structural and auto-strut joint first.
            // Preserve inter-island boundary attachJoints whose connectedBody
            // survives; mark any boundary joint pointing to a doomed Rigidbody
            // for destruction now and recreation against the parent island root
            // Rigidbody after demotion.
            int boundaryPreserved = 0;
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                part.ReleaseAutoStruts();
                if (part == vessel.rootPart)
                {
                    continue;
                }

                bool isIslandRoot = partition.IsIslandRoot(part);
                if (!isIslandRoot)
                {
                    if (part.attachJoint != null && !IsPartJointPreserved(part.attachJoint, preservedJointIds))
                    {
                        part.attachJoint.DestroyJoint();
                    }
                    continue;
                }

                bool isAttached = PartAttachedField == null || (bool)PartAttachedField.GetValue(part);
                if (!isAttached)
                {
                    continue;
                }

                if (part.attachJoint == null)
                {
                    boundaryPartsToReanchor.Add(part);
                    continue;
                }

                bool connectedToDoomed = false;
                for (int j = 0; j < part.attachJoint.joints.Count; j++)
                {
                    ConfigurableJoint cj = part.attachJoint.joints[j];
                    if (cj != null && cj.connectedBody != null &&
                        doomedRbIds.Contains(cj.connectedBody.GetInstanceID()))
                    {
                        connectedToDoomed = true;
                        break;
                    }
                }

                if (connectedToDoomed)
                {
                    part.attachJoint.DestroyJoint();
                    boundaryPartsToReanchor.Add(part);
                }
                else
                {
                    for (int j = 0; j < part.attachJoint.joints.Count; j++)
                    {
                        ConfigurableJoint cj = part.attachJoint.joints[j];
                        if (cj != null && preservedJointIds.Add(cj.GetInstanceID()))
                        {
                            boundaryPreserved++;
                        }
                    }
                }
            }

            if (servoJointsPreserved > 0 || boundaryPreserved > 0 || boundaryPartsToReanchor.Count > 0)
            {
                Debug.Log("[RuntimeWeld] Multi-island prepare for " + vessel.vesselName +
                          ": islands=" + partition.Islands.Count +
                          ", preservedBoundaryJoints=" + boundaryPreserved +
                          ", preservedServoJoints=" + servoJointsPreserved +
                          ", reanchorBoundaryParts=" + boundaryPartsToReanchor.Count + ".");
            }

            DestroyFairingPayloadJoints(vessel);
            DestroySecondaryPartJoints(vessel, preservedJointIds);
            DestroyPhysicsJointComponents(vessel, preservedJointIds);
        }

        private static bool IsPartJointPreserved(PartJoint partJoint, HashSet<int> preservedJointIds)
        {
            if (partJoint == null || partJoint.joints == null || preservedJointIds.Count == 0)
            {
                return false;
            }

            for (int j = 0; j < partJoint.joints.Count; j++)
            {
                ConfigurableJoint cj = partJoint.joints[j];
                if (cj != null && preservedJointIds.Contains(cj.GetInstanceID()))
                {
                    return true;
                }
            }

            return false;
        }

        private static int ReanchorBoundaryJoints(Vessel vessel, List<Part> boundaryPartsToReanchor)
        {
            if (boundaryPartsToReanchor == null || boundaryPartsToReanchor.Count == 0)
            {
                return 0;
            }

            int reanchored = 0;
            for (int i = 0; i < boundaryPartsToReanchor.Count; i++)
            {
                Part part = boundaryPartsToReanchor[i];
                if (part == null || part.vessel != vessel || part.rb == null || part.parent == null)
                {
                    continue;
                }

                bool isAttached = PartAttachedField == null || (bool)PartAttachedField.GetValue(part);
                if (!isAttached || part.attachJoint != null)
                {
                    continue;
                }

                part.CreateAttachJoint(part.attachMode);
                if (part.attachJoint != null)
                {
                    reanchored++;
                }
            }

            if (reanchored > 0)
            {
                Debug.Log("[RuntimeWeld] Re-anchored " + reanchored +
                          " inter-island boundary attach joint" +
                          (reanchored == 1 ? String.Empty : "s") +
                          " on " + vessel.vesselName + ".");
            }

            return reanchored;
        }

        private static void DestroySecondaryPartJoints(Vessel vessel, HashSet<int> preservedJointIds)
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
                    // Unlocked grapple pivots are preserved as island boundaries.
                    if (GrapplePivotJointField != null)
                    {
                        ActiveJointPivot pivot = GrapplePivotJointField.GetValue(grapple) as ActiveJointPivot;
                        if (pivot != null && pivot.isValid &&
                            pivot.driveMode != ActiveJoint.DriveMode.Park &&
                            pivot.driveMode != ActiveJoint.DriveMode.NoJoint)
                        {
                            // Keep unlocked Klaw pivot alive as an articulation boundary.
                            continue;
                        }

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
                        if (grabJoint != null && !IsPartJointPreserved(grabJoint, preservedJointIds))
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

        private static void DestroyPhysicsJointComponents(Vessel vessel, HashSet<int> preservedJointIds)
        {
            // PartJoint.DestroyJoint covers the logical tree joints, but docking
            // can leave rotation/capture joints that are owned by a
            // docking module rather than exposed as Part.attachJoint. Queue every
            // non-preserved actual physics joint for destruction before any source
            // Rigidbody is demoted. Destroy is intentionally deferred; both weld
            // coroutines provide a frame barrier before DemotePreparedParts.
            HashSet<int> jointIds = new HashSet<int>();
            Dictionary<string, int> jointTypes = new Dictionary<string, int>();
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Joint[] joints = vessel.parts[i].GetComponentsInChildren<Joint>(true);
                QueueDestroyJoints(joints, jointIds, preservedJointIds, jointTypes);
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
            HashSet<int> preservedJointIds,
            Dictionary<string, int> jointTypes)
        {
            for (int j = 0; j < joints.Length; j++)
            {
                Joint joint = joints[j];
                if (joint == null)
                {
                    continue;
                }

                int instanceId = joint.GetInstanceID();
                if (preservedJointIds != null && preservedJointIds.Contains(instanceId))
                {
                    continue;
                }

                if (jointIds.Add(instanceId))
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

        private static void DemotePreparedParts(Vessel vessel, IslandPartition partition)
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
                    !partition.IsIslandRoot(part) &&
                    !IslandPartitioner.IsBoundaryPart(part) &&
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

            // Purge any remaining or uncached stray Rigidbodies on non-root,
            // non-island-root, non-boundary parts before docking FSM reactivation.
            int strayPurged = 0;
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part == null || part == vessel.rootPart ||
                    partition.IsIslandRoot(part) ||
                    IslandPartitioner.IsBoundaryPart(part))
                {
                    continue;
                }

                Rigidbody[] rbs = part.GetComponents<Rigidbody>();
                for (int r = 0; r < rbs.Length; r++)
                {
                    Rigidbody rb = rbs[r];
                    if (rb == null || rb == vessel.rootPart.rb || rb == part.servoRb)
                    {
                        continue;
                    }

                    if (part.rb == rb && part.physicalSignificance != Part.PhysicalSignificance.FULL)
                    {
                        part.rb = null;
                        UnityEngine.Object.Destroy(rb);
                    }
                    else if (part.rb != rb)
                    {
                        UnityEngine.Object.Destroy(rb);
                        strayPurged++;
                    }
                }
            }

            if (strayPurged > 0)
            {
                string strayMsg = "Purged " + strayPurged +
                                  " uncached stray Rigidbody component" +
                                  (strayPurged == 1 ? String.Empty : "s") +
                                  " on " + vessel.vesselName + " during demotion.";
                Debug.LogWarning("[RuntimeWeld] " + strayMsg);
                BackgroundLogger.Log("WARN", strayMsg);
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

        private static void RepairLogicalTransformHierarchy(Vessel vessel, IslandPartition partition)
        {
            List<Part> mismatchedParts = new List<Part>();
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                // Only repair non-root parts within each island. Island roots
                // stay untouched so servo moving-side children and wheels keep
                // their native Unity transform parenting intact.
                if (part != vessel.rootPart && !partition.IsIslandRoot(part) &&
                    part.parent != null &&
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
            // A converged single-island weld is one transform tree. Traverse it
            // only once; multi-island vessels keep physical island roots detached
            // under vesselTransform so always walk vessel.parts with deduplication.
            WeldedVesselState state = WeldRegistry.Get(vessel);
            if (state != null && !state.Invalidated && state.IsSingleIsland &&
                CountTransformParentMismatches(vessel, state.Partition) == 0)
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
            WeldedVesselState state = WeldRegistry.Get(vessel);
            IslandPartition partition = state != null ? state.Partition : IslandPartitioner.Partition(vessel);
            return CountTransformParentMismatches(vessel, partition);
        }

        internal static int CountTransformParentMismatches(Vessel vessel, IslandPartition partition)
        {
            int mismatches = 0;
            Transform vesselTransform = vessel != null ? vessel.vesselTransform : null;
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part == vessel.rootPart)
                {
                    continue;
                }

                if (part.parent == null)
                {
                    mismatches++;
                    continue;
                }

                bool isIslandRoot = partition != null && partition.IsIslandRoot(part);
                Transform tfParent = part.partTransform.parent;
                if (!isIslandRoot)
                {
                    if (tfParent == null || tfParent != part.parent.partTransform)
                    {
                        mismatches++;
                    }
                }
                else
                {
                    // Physical island roots own an independent Rigidbody. In KSP
                    // and PhysX they live directly under vessel.vesselTransform
                    // (or scene root/null), not necessarily under a demoted
                    // logical parent's partTransform.
                    if (tfParent != null &&
                        tfParent != vesselTransform &&
                        tfParent != part.parent.partTransform &&
                        !tfParent.IsChildOf(part.parent.partTransform))
                    {
                        mismatches++;
                    }
                }
            }

            return mismatches;
        }

        internal static int CountColliderBodyMismatches(Vessel vessel)
        {
            WeldedVesselState state = WeldRegistry.Get(vessel);
            IslandPartition partition = state != null ? state.Partition : IslandPartitioner.Partition(vessel);
            return CountColliderBodyMismatches(vessel, partition);
        }

        internal static int CountColliderBodyMismatches(Vessel vessel, IslandPartition partition)
        {
            if (vessel == null || vessel.rootPart == null || vessel.rootPart.rb == null)
            {
                return -1;
            }

            HashSet<int> colliderIds = new HashSet<int>();
            int mismatches = 0;
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                WeldedIsland island = partition != null ? partition.GetIsland(part) : null;
                Rigidbody expectedRb = island != null && island.RootPart != null
                    ? island.RootPart.rb
                    : vessel.rootPart.rb;
                Rigidbody allowedServoRb = island != null && island.RootPart != null &&
                                           island.IsServoIsland
                    ? island.RootPart.servoRb
                    : null;

                Collider[] colliders = part.GetPartColliders();
                for (int j = 0; j < colliders.Length; j++)
                {
                    Collider collider = colliders[j];
                    if (collider != null && collider.enabled &&
                        collider.gameObject.activeInHierarchy &&
                        colliderIds.Add(collider.GetInstanceID()) &&
                        collider.attachedRigidbody != expectedRb &&
                        (allowedServoRb == null || collider.attachedRigidbody != allowedServoRb))
                    {
                        mismatches++;
                    }
                }
            }

            return mismatches;
        }

        internal static int CountStrayPhysicsJoints(Vessel vessel, IslandPartition partition)
        {
            if (vessel == null || vessel.rootPart == null || partition == null)
            {
                return -1;
            }

            HashSet<int> allowedIds = new HashSet<int>();
            RoboticsCompat.CollectPreservedServoJointIds(vessel, allowedIds);
            IslandPartitioner.CollectUnlockedGrappleJointIds(vessel, allowedIds);

            for (int i = 0; i < partition.Islands.Count; i++)
            {
                Part root = partition.Islands[i].RootPart;
                if (root == null || root == vessel.rootPart || root.attachJoint == null)
                {
                    continue;
                }

                for (int j = 0; j < root.attachJoint.joints.Count; j++)
                {
                    ConfigurableJoint cj = root.attachJoint.joints[j];
                    if (cj != null)
                    {
                        allowedIds.Add(cj.GetInstanceID());
                    }
                }
            }

            HashSet<int> seenIds = new HashSet<int>();
            int stray = 0;
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Joint[] joints = vessel.parts[i].GetComponentsInChildren<Joint>(true);
                for (int j = 0; j < joints.Length; j++)
                {
                    Joint jt = joints[j];
                    if (jt != null && seenIds.Add(jt.GetInstanceID()) &&
                        !allowedIds.Contains(jt.GetInstanceID()))
                    {
                        stray++;
                    }
                }
            }

            return stray;
        }

        internal static bool IsConverged(Vessel vessel, IslandPartition partition)
        {
            if (vessel == null || vessel.rootPart == null || partition == null ||
                partition.Islands.Count == 0)
            {
                return false;
            }

            if (TelemetryRecorder.CountPhysicalBodies(vessel) != partition.Islands.Count)
            {
                return false;
            }

            for (int i = 0; i < partition.Islands.Count; i++)
            {
                Part root = partition.Islands[i].RootPart;
                if (root == null || root.rb == null)
                {
                    return false;
                }
            }

            if (partition.IsSingleIsland && CountPhysicsJoints(vessel) != 0)
            {
                return false;
            }

            return CountTransformParentMismatches(vessel, partition) == 0 &&
                   CountColliderBodyMismatches(vessel, partition) == 0 &&
                   CountStrayPhysicsJoints(vessel, partition) == 0;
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
