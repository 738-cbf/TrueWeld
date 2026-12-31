using System;
using System.Collections.Generic;
using UnityEngine;

namespace RuntimeWeldPrototype
{
    internal sealed class WeldedVesselState
    {
        internal readonly Vessel Vessel;
        internal readonly Guid VesselId;
        internal readonly HashSet<uint> PartIds;
        internal readonly int OriginalPartCount;
        internal float LastInertiaMass = -1f;
        internal Vector3 LastInertiaCenter;
        internal Vector3 AggregateInertiaTensor;
        internal Quaternion AggregateInertiaTensorRotation = Quaternion.identity;
        internal bool HasAggregateInertia;
        internal bool Invalidated;
        internal string InvalidReason;

        internal WeldedVesselState(Vessel vessel)
        {
            Vessel = vessel;
            VesselId = vessel.id;
            OriginalPartCount = vessel.parts.Count;
            PartIds = new HashSet<uint>();

            for (int i = 0; i < vessel.parts.Count; i++)
            {
                PartIds.Add(vessel.parts[i].flightID);
            }
        }
    }

    internal static class WeldRegistry
    {
        private const float MinimumMass = 0.0001f;
        private const float InertiaMassFractionThreshold = 0.01f;
        private const float InertiaCenterThresholdSquared = 0.0001f;

        private static readonly Dictionary<Guid, WeldedVesselState> States =
            new Dictionary<Guid, WeldedVesselState>();

        internal static WeldedVesselState Get(Vessel vessel)
        {
            WeldedVesselState state;
            if (vessel != null && States.TryGetValue(vessel.id, out state))
            {
                // Vessel IDs persist into save data and are reused when a craft is
                // unloaded and loaded again. Static plugin state survives that
                // transition, so an ID match alone can describe an old object that
                // no longer owns the current part rigidbodies.
                if (!object.ReferenceEquals(state.Vessel, vessel))
                {
                    States.Remove(vessel.id);
                    return null;
                }

                return state;
            }

            return null;
        }

        internal static void ResetForFlightScene()
        {
            States.Clear();
        }

        internal static bool IsWelded(Vessel vessel)
        {
            WeldedVesselState state = Get(vessel);
            return state != null && !state.Invalidated;
        }

        internal static void Register(Vessel vessel)
        {
            States[vessel.id] = new WeldedVesselState(vessel);
        }

        internal static void Remove(Vessel vessel)
        {
            if (vessel != null)
            {
                States.Remove(vessel.id);
            }
        }

        internal static void UpdateMassProperties(Vessel vessel)
        {
            WeldedVesselState state = Get(vessel);
            if (state == null || state.Invalidated || vessel.rootPart == null)
            {
                return;
            }

            Rigidbody rootBody = vessel.rootPart.rb;
            if (rootBody == null || vessel.packed)
            {
                return;
            }

            if (!TopologyMatches(state, vessel))
            {
                if (vessel.parts.Count < 2)
                {
                    States.Remove(vessel.id);
                    return;
                }

                if (TelemetryRecorder.CountPhysicalBodies(vessel) == 1 &&
                    RuntimeWeldController.CountTransformParentMismatches(vessel) == 0 &&
                    RuntimeWeldController.CountColliderBodyMismatches(vessel) == 0)
                {
                    state = new WeldedVesselState(vessel);
                    States[vessel.id] = state;
                    string refreshMsg = "Refreshed compound mass/inertia tracking for " +
                                        vessel.vesselName + " after topology change (parts=" +
                                        vessel.parts.Count + ").";
                    Debug.Log("[RuntimeWeld] " + refreshMsg);
                    BackgroundLogger.Log("TOPOLOGY", refreshMsg);
                }
                else
                {
                    state.Invalidated = true;
                    state.InvalidReason = "vessel topology changed; reload or weld each resulting vessel again";
                    Debug.LogWarning("[RuntimeWeld] Stopped mass correction for " + vessel.vesselName + ": " + state.InvalidReason);
                    BackgroundLogger.Log("WARN", "Stopped mass correction for " + vessel.vesselName + ": " + state.InvalidReason);
                    return;
                }
            }

            double totalMass = 0.0;
            double weightedX = 0.0;
            double weightedY = 0.0;
            double weightedZ = 0.0;
            Transform rootTransform = rootBody.transform;

            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                float partMass = Math.Max(part.mass + part.resourceMass, MinimumMass);
                Vector3 worldCenter = part.partTransform.TransformPoint(part.CoMOffset);
                Vector3 localCenter = rootTransform.InverseTransformPoint(worldCenter);

                totalMass += partMass;
                weightedX += localCenter.x * partMass;
                weightedY += localCenter.y * partMass;
                weightedZ += localCenter.z * partMass;
            }

            if (totalMass <= 0.0)
            {
                return;
            }

            Vector3 aggregateCenter = new Vector3(
                (float)(weightedX / totalMass),
                (float)(weightedY / totalMass),
                (float)(weightedZ / totalMass));
            float aggregateMass = (float)totalMass;

            rootBody.mass = Math.Max(aggregateMass, MinimumMass);
            rootBody.centerOfMass = aggregateCenter;
            vessel.rootPart.physicsMass = aggregateMass;

            // Rebuild from stock body properties after a split, merge or
            // meaningful change in fuel load. Never reuse a merged tensor.
            float massDelta = state.LastInertiaMass < 0f
                ? float.PositiveInfinity
                : Math.Abs(aggregateMass - state.LastInertiaMass) / Math.Max(state.LastInertiaMass, MinimumMass);
            float centerDeltaSquared = (aggregateCenter - state.LastInertiaCenter).sqrMagnitude;

            if (massDelta >= InertiaMassFractionThreshold ||
                centerDeltaSquared >= InertiaCenterThresholdSquared)
            {
                if (!StockInertia.Calculate(vessel, aggregateCenter, out state.AggregateInertiaTensor,
                                            out state.AggregateInertiaTensorRotation))
                {
                    rootBody.ResetInertiaTensor();
                    state.AggregateInertiaTensor = rootBody.inertiaTensor;
                    state.AggregateInertiaTensorRotation = rootBody.inertiaTensorRotation;
                    Debug.LogWarning("[RuntimeWeld] Missing stock inertia, using collider fallback.");
                }
                state.LastInertiaMass = aggregateMass;
                state.LastInertiaCenter = aggregateCenter;
                state.HasAggregateInertia = true;
            }

            RestoreInertiaProperties(vessel);
        }

        internal static void RestoreInertiaProperties(Vessel vessel)
        {
            WeldedVesselState state = Get(vessel);
            if (state == null || state.Invalidated || !state.HasAggregateInertia ||
                vessel.rootPart == null || vessel.rootPart.rb == null || vessel.packed)
            {
                return;
            }

            // Part.ValidateInertiaTensor() runs every fixed update and restores
            // the root part's own cached tensor scaled by the whole Rigidbody
            // mass. For a vessel rooted on a tiny probe core that produces an
            // unrealistically small MOI and extremely twitchy attitude control.
            // Reapply the aggregate tensor captured above immediately
            // after stock validates the welded physical root.
            Rigidbody rootBody = vessel.rootPart.rb;
            rootBody.inertiaTensorRotation = state.AggregateInertiaTensorRotation;
            rootBody.inertiaTensor = state.AggregateInertiaTensor;
        }

        internal static string GetPhysicsSnapshot(Vessel vessel)
        {
            if (vessel == null || vessel.rootPart == null || vessel.rootPart.rb == null)
            {
                return "vessel or root Rigidbody unavailable";
            }

            Rigidbody body = vessel.rootPart.rb;
            double logicalMass = 0.0;
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                logicalMass += vessel.parts[i].mass + vessel.parts[i].resourceMass;
            }

            Vector3 inertia = body.inertiaTensor;
            Vector3 center = body.centerOfMass;
            Vector3 vesselMoi = vessel.MOI;
            Vector3 bodyVesselLocalCenter =
                vessel.vesselTransform.InverseTransformPoint(body.worldCenterOfMass);
            double ratio = logicalMass > 0.0 ? body.mass / logicalMass : 0.0;

            return "parts=" + vessel.parts.Count +
                   "; bodies=" + TelemetryRecorder.CountPhysicalBodies(vessel) +
                   "; joints=" + TelemetryRecorder.CountAttachmentJoints(vessel) +
                   "; physicsJoints=" + RuntimeWeldController.CountPhysicsJoints(vessel) +
                   "; transformMismatches=" + RuntimeWeldController.CountTransformParentMismatches(vessel) +
                   "; colliderBodyMismatches=" + RuntimeWeldController.CountColliderBodyMismatches(vessel) +
                   "; logicalMass=" + logicalMass.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + "t" +
                   "; rbMass=" + body.mass.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + "t" +
                   "; massRatio=" + ratio.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) +
                   "; rbCoM=" + FormatVector(center) +
                   "; rbVesselLocalCoM=" + FormatVector(bodyVesselLocalCenter) +
                   "; vesselLocalCoM=" + FormatVector(vessel.localCoM) +
                   "; rbInertia=" + FormatVector(inertia) +
                   "; vesselMOI=" + FormatVector(vesselMoi) +
                   "; angularVelocity=" + FormatVector(body.angularVelocity) +
                   "; physicalParts=" + FormatPhysicalParts(vessel) +
                   "; colliderMismatchParts=" + FormatColliderMismatchParts(vessel, body);
        }

        private static string FormatPhysicalParts(Vessel vessel)
        {
            const int MaximumListedParts = 8;
            System.Text.StringBuilder result = new System.Text.StringBuilder("[");
            bool first = true;
            int physicalCount = 0;
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                Rigidbody actual = part.GetComponent<Rigidbody>();
                if (actual == null)
                {
                    continue;
                }

                physicalCount++;
                if (physicalCount > MaximumListedParts)
                {
                    continue;
                }

                if (!first)
                {
                    result.Append(",");
                }

                first = false;
                result.Append(part.partInfo != null ? part.partInfo.name : part.name);
                result.Append("#");
                result.Append(part.flightID);
                result.Append("@");
                result.Append(FormatVector(actual.centerOfMass));
                if (actual != part.rb)
                {
                    result.Append("(uncached:");
                    result.Append(actual.GetInstanceID());
                    result.Append(")");
                }
                result.Append(ReferenceEquals(part, vessel.rootPart) ? "(root)" : String.Empty);
            }

            if (physicalCount > MaximumListedParts)
            {
                result.Append(",...+");
                result.Append(physicalCount - MaximumListedParts);
            }

            result.Append("]");
            return result.ToString();
        }

        private static string FormatColliderMismatchParts(Vessel vessel, Rigidbody rootBody)
        {
            const int MaximumListedParts = 8;
            System.Text.StringBuilder result = new System.Text.StringBuilder("[");
            HashSet<int> colliderIds = new HashSet<int>();
            int mismatchParts = 0;
            bool first = true;

            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                Collider[] colliders = part.GetPartColliders();
                int partMismatches = 0;
                string attachedBody = null;
                for (int j = 0; j < colliders.Length; j++)
                {
                    Collider collider = colliders[j];
                    if (collider == null || !collider.enabled ||
                        !collider.gameObject.activeInHierarchy ||
                        !colliderIds.Add(collider.GetInstanceID()) ||
                        collider.attachedRigidbody == rootBody)
                    {
                        continue;
                    }

                    partMismatches++;
                    attachedBody = collider.attachedRigidbody == null
                        ? "static"
                        : collider.attachedRigidbody.GetInstanceID().ToString();
                }

                if (partMismatches == 0)
                {
                    continue;
                }

                mismatchParts++;
                if (mismatchParts > MaximumListedParts)
                {
                    continue;
                }

                if (!first)
                {
                    result.Append(",");
                }

                first = false;
                result.Append(part.partInfo != null ? part.partInfo.name : part.name);
                result.Append("#");
                result.Append(part.flightID);
                result.Append("x");
                result.Append(partMismatches);
                result.Append("->");
                result.Append(attachedBody);
            }

            if (mismatchParts > MaximumListedParts)
            {
                result.Append(",...+");
                result.Append(mismatchParts - MaximumListedParts);
            }

            result.Append("]");
            return result.ToString();
        }

        private static string FormatVector(Vector3 value)
        {
            return "(" +
                   value.x.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + "," +
                   value.y.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + "," +
                   value.z.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + ")";
        }

        private static bool TopologyMatches(WeldedVesselState state, Vessel vessel)
        {
            if (vessel.parts.Count != state.OriginalPartCount)
            {
                return false;
            }

            for (int i = 0; i < vessel.parts.Count; i++)
            {
                if (!state.PartIds.Contains(vessel.parts[i].flightID))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
