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
        internal readonly IslandPartition Partition;
        internal bool Invalidated;
        internal string InvalidReason;

        internal List<WeldedIsland> Islands
        {
            get { return Partition.Islands; }
        }

        internal bool IsSingleIsland
        {
            get { return Partition.IsSingleIsland; }
        }

        internal WeldedVesselState(Vessel vessel, IslandPartition partition)
        {
            Vessel = vessel;
            VesselId = vessel.id;
            OriginalPartCount = vessel.parts.Count;
            PartIds = new HashSet<uint>();
            Partition = partition ?? IslandPartitioner.Partition(vessel);

            for (int i = 0; i < vessel.parts.Count; i++)
            {
                PartIds.Add(vessel.parts[i].flightID);
            }
        }

        internal WeldedIsland GetIsland(Part part)
        {
            return Partition.GetIsland(part);
        }

        internal WeldedIsland GetIslandByRoot(Part rootPart)
        {
            return Partition.GetIslandByRoot(rootPart);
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
            Register(vessel, IslandPartitioner.Partition(vessel));
        }

        internal static void Register(Vessel vessel, IslandPartition partition)
        {
            States[vessel.id] = new WeldedVesselState(vessel, partition);
            ModCompat.SnapshotDynamicParts(vessel);
        }

        internal static void ForceInertiaRecompute(Vessel vessel)
        {
            WeldedVesselState state = Get(vessel);
            if (state == null || state.Invalidated)
            {
                return;
            }

            List<WeldedIsland> islands = state.Islands;
            for (int i = 0; i < islands.Count; i++)
            {
                if (islands[i] != null)
                {
                    islands[i].LastInertiaMass = -1f;
                }
            }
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

                IslandPartition candidatePartition = IslandPartitioner.Partition(vessel);
                if (RuntimeWeldController.IsConverged(vessel, candidatePartition))
                {
                    state = new WeldedVesselState(vessel, candidatePartition);
                    States[vessel.id] = state;
                    ModCompat.SnapshotDynamicParts(vessel);
                    string refreshMsg = "Refreshed compound mass/inertia tracking for " +
                                        vessel.vesselName + " after topology change (parts=" +
                                        vessel.parts.Count + ", islands=" +
                                        candidatePartition.Islands.Count + ").";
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

            bool inertiaStale;
            string mutationDetail;
            if (ModCompat.CheckDynamicMutation(vessel, out inertiaStale, out mutationDetail) && inertiaStale)
            {
                List<WeldedIsland> staleIslands = state.Islands;
                for (int i = 0; i < staleIslands.Count; i++)
                {
                    if (staleIslands[i] != null)
                    {
                        staleIslands[i].LastInertiaMass = -1f;
                    }
                }
            }

            List<WeldedIsland> islands = state.Islands;
            for (int i = 0; i < islands.Count; i++)
            {
                UpdateIslandMassProperties(islands[i]);
            }
        }

        private static void UpdateIslandMassProperties(WeldedIsland island)
        {
            if (island == null || island.RootPart == null || island.RootPart.rb == null)
            {
                return;
            }

            // Single-part islands (e.g. a rover wheel, landing gear, or bare
            // servo root with no welded children) retain stock mass/CoM/inertia
            // untouched so FlightIntegrator and BaseServo remain authoritative.
            if (!island.HasWeldedChildren || island.Parts.Count < 2)
            {
                return;
            }

            Part islandRoot = island.RootPart;
            Rigidbody body = islandRoot.rb;
            double totalMass = 0.0;
            double weightedX = 0.0;
            double weightedY = 0.0;
            double weightedZ = 0.0;
            Transform rootTransform = body.transform;

            for (int i = 0; i < island.Parts.Count; i++)
            {
                Part part = island.Parts[i];
                if (part == null)
                {
                    continue;
                }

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

            body.mass = Math.Max(aggregateMass, MinimumMass);
            body.centerOfMass = aggregateCenter;
            islandRoot.physicsMass = aggregateMass;

            // Rebuild from stock body properties after a split, merge or
            // meaningful change in fuel load. Never reuse a merged tensor.
            float massDelta = island.LastInertiaMass < 0f
                ? float.PositiveInfinity
                : Math.Abs(aggregateMass - island.LastInertiaMass) / Math.Max(island.LastInertiaMass, MinimumMass);
            float centerDeltaSquared = (aggregateCenter - island.LastInertiaCenter).sqrMagnitude;

            if (massDelta >= InertiaMassFractionThreshold ||
                centerDeltaSquared >= InertiaCenterThresholdSquared)
            {
                if (!StockInertia.CalculateForIsland(
                        island,
                        aggregateCenter,
                        out island.AggregateInertiaTensor,
                        out island.AggregateInertiaTensorRotation))
                {
                    body.ResetInertiaTensor();
                    island.AggregateInertiaTensor = body.inertiaTensor;
                    island.AggregateInertiaTensorRotation = body.inertiaTensorRotation;
                    Debug.LogWarning("[RuntimeWeld] Missing stock inertia, using collider fallback.");
                }

                island.LastInertiaMass = aggregateMass;
                island.LastInertiaCenter = aggregateCenter;
                island.HasAggregateInertia = true;
            }

            ApplyIslandInertia(island);
        }

        internal static void RestoreInertiaProperties(Part islandRoot)
        {
            if (islandRoot == null || islandRoot.vessel == null || islandRoot.rb == null ||
                islandRoot.vessel.packed)
            {
                return;
            }

            WeldedVesselState state = Get(islandRoot.vessel);
            if (state == null || state.Invalidated)
            {
                return;
            }

            WeldedIsland island = state.GetIslandByRoot(islandRoot);
            if (island != null && island.HasAggregateInertia && island.HasWeldedChildren)
            {
                ApplyIslandInertia(island);
            }
        }

        internal static void RestoreInertiaProperties(Vessel vessel)
        {
            WeldedVesselState state = Get(vessel);
            if (state == null || state.Invalidated || vessel.packed)
            {
                return;
            }

            List<WeldedIsland> islands = state.Islands;
            for (int i = 0; i < islands.Count; i++)
            {
                WeldedIsland island = islands[i];
                if (island != null && island.HasAggregateInertia && island.HasWeldedChildren &&
                    island.RootPart != null && island.RootPart.rb != null)
                {
                    ApplyIslandInertia(island);
                }
            }
        }

        private static void ApplyIslandInertia(WeldedIsland island)
        {
            // Part.ValidateInertiaTensor() runs every fixed update and restores
            // the island root part's own cached tensor scaled by the whole
            // Rigidbody mass. For an island rooted on a tiny part that produces
            // an unrealistically small MOI and twitchy attitude control.
            // Reapply the aggregate tensor immediately after stock validates it.
            Rigidbody body = island.RootPart.rb;
            body.inertiaTensorRotation = island.AggregateInertiaTensorRotation;
            body.inertiaTensor = island.AggregateInertiaTensor;
        }

        internal static void CollectIslandRigidbodies(Vessel vessel, HashSet<int> seenIds, List<Rigidbody> bodies)
        {
            WeldedVesselState state = Get(vessel);
            if (state != null && !state.Invalidated)
            {
                List<WeldedIsland> islands = state.Islands;
                for (int i = 0; i < islands.Count; i++)
                {
                    Part root = islands[i].RootPart;
                    if (root != null && root.rb != null && seenIds.Add(root.rb.GetInstanceID()))
                    {
                        bodies.Add(root.rb);
                    }
                }
            }
            else if (vessel != null && vessel.rootPart != null && vessel.rootPart.rb != null)
            {
                if (seenIds.Add(vessel.rootPart.rb.GetInstanceID()))
                {
                    bodies.Add(vessel.rootPart.rb);
                }
            }

            RoboticsCompat.CollectServoRigidbodies(vessel, seenIds, bodies);
        }

        internal static string GetPhysicsSnapshot(Vessel vessel)
        {
            if (vessel == null || vessel.rootPart == null || vessel.rootPart.rb == null)
            {
                return "vessel or root Rigidbody unavailable";
            }

            WeldedVesselState state = Get(vessel);
            IslandPartition partition = state != null ? state.Partition : IslandPartitioner.Partition(vessel);

            Rigidbody body = vessel.rootPart.rb;
            double logicalMass = 0.0;
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                logicalMass += vessel.parts[i].mass + vessel.parts[i].resourceMass;
            }

            double totalRbMass = 0.0;
            HashSet<int> bodyIds = new HashSet<int>();
            List<Rigidbody> bodies = new List<Rigidbody>();
            if (state != null && !state.Invalidated)
            {
                CollectIslandRigidbodies(vessel, bodyIds, bodies);
            }
            else
            {
                for (int i = 0; i < vessel.parts.Count; i++)
                {
                    Part p = vessel.parts[i];
                    if (p != null && p.rb != null && bodyIds.Add(p.rb.GetInstanceID()))
                    {
                        bodies.Add(p.rb);
                    }
                }
                RoboticsCompat.CollectServoRigidbodies(vessel, bodyIds, bodies);
            }

            for (int i = 0; i < bodies.Count; i++)
            {
                totalRbMass += bodies[i].mass;
            }

            Vector3 inertia = body.inertiaTensor;
            Vector3 center = body.centerOfMass;
            Vector3 vesselMoi = vessel.MOI;
            Vector3 bodyVesselLocalCenter =
                vessel.vesselTransform.InverseTransformPoint(body.worldCenterOfMass);
            double ratio = logicalMass > 0.0 ? totalRbMass / logicalMass : 0.0;

            return "parts=" + vessel.parts.Count +
                   "; islands=" + partition.Islands.Count +
                   "; bodies=" + TelemetryRecorder.CountPhysicalBodies(vessel) +
                   "; servoRbs=" + RoboticsCompat.CountLiveServoRigidbodies(vessel) +
                   "; joints=" + TelemetryRecorder.CountAttachmentJoints(vessel) +
                   "; physicsJoints=" + RuntimeWeldController.CountPhysicsJoints(vessel) +
                   "; transformMismatches=" + RuntimeWeldController.CountTransformParentMismatches(vessel, partition) +
                   "; colliderBodyMismatches=" + RuntimeWeldController.CountColliderBodyMismatches(vessel, partition) +
                   "; logicalMass=" + logicalMass.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + "t" +
                   "; rbMass=" + totalRbMass.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + "t" +
                   "; massRatio=" + ratio.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) +
                   "; rbCoM=" + FormatVector(center) +
                   "; rbVesselLocalCoM=" + FormatVector(bodyVesselLocalCenter) +
                   "; vesselLocalCoM=" + FormatVector(vessel.localCoM) +
                   "; rbInertia=" + FormatVector(inertia) +
                   "; vesselMOI=" + FormatVector(vesselMoi) +
                   "; angularVelocity=" + FormatVector(body.angularVelocity) +
                   "; physicalParts=" + FormatPhysicalParts(vessel) +
                   "; colliderMismatchParts=" + FormatColliderMismatchParts(vessel, partition);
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

        private static string FormatColliderMismatchParts(Vessel vessel, IslandPartition partition)
        {
            const int MaximumListedParts = 8;
            System.Text.StringBuilder result = new System.Text.StringBuilder("[");
            HashSet<int> colliderIds = new HashSet<int>();
            int mismatchParts = 0;
            bool first = true;

            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                WeldedIsland island = partition.GetIsland(part);
                Rigidbody expectedRb = island != null && island.RootPart != null
                    ? island.RootPart.rb
                    : vessel.rootPart.rb;
                Rigidbody allowedServoRb = island != null && island.RootPart != null &&
                                           island.IsServoIsland
                    ? island.RootPart.servoRb
                    : null;

                Collider[] colliders = part.GetPartColliders();
                int partMismatches = 0;
                string attachedBody = null;
                for (int j = 0; j < colliders.Length; j++)
                {
                    Collider collider = colliders[j];
                    if (collider == null || !collider.enabled ||
                        !collider.gameObject.activeInHierarchy ||
                        !colliderIds.Add(collider.GetInstanceID()) ||
                        collider.attachedRigidbody == expectedRb ||
                        (allowedServoRb != null && collider.attachedRigidbody == allowedServoRb))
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
