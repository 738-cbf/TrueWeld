using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RuntimeWeldPrototype
{
    internal sealed class WeldedIsland
    {
        internal readonly Part RootPart;
        internal readonly uint RootPartId;
        internal readonly List<Part> Parts;
        internal readonly HashSet<uint> PartIds;
        internal readonly bool IsWheelIsland;
        internal readonly bool IsServoIsland;
        internal readonly bool IsUnlockedGrappleChild;
        internal readonly bool IsServoMovingChild;

        internal bool HasWeldedChildren;
        internal float LastInertiaMass = -1f;
        internal Vector3 LastInertiaCenter;
        internal Vector3 AggregateInertiaTensor;
        internal Quaternion AggregateInertiaTensorRotation = Quaternion.identity;
        internal bool HasAggregateInertia;

        internal WeldedIsland(
            Part rootPart,
            bool isWheelIsland,
            bool isServoIsland,
            bool isUnlockedGrappleChild,
            bool isServoMovingChild)
        {
            RootPart = rootPart;
            RootPartId = rootPart.flightID;
            Parts = new List<Part> { rootPart };
            PartIds = new HashSet<uint> { rootPart.flightID };
            IsWheelIsland = isWheelIsland;
            IsServoIsland = isServoIsland;
            IsUnlockedGrappleChild = isUnlockedGrappleChild;
            IsServoMovingChild = isServoMovingChild;
        }

        internal void AddPart(Part part)
        {
            Parts.Add(part);
            PartIds.Add(part.flightID);
            if (!StockInertia.IsStockPhysicsless(part))
            {
                HasWeldedChildren = true;
            }
        }
    }

    internal sealed class IslandPartition
    {
        internal readonly List<WeldedIsland> Islands = new List<WeldedIsland>();
        internal readonly Dictionary<uint, WeldedIsland> PartToIsland = new Dictionary<uint, WeldedIsland>();
        internal readonly Dictionary<uint, WeldedIsland> RootIdToIsland = new Dictionary<uint, WeldedIsland>();

        internal bool IsSingleIsland
        {
            get { return Islands.Count == 1; }
        }

        internal WeldedIsland GetIsland(Part part)
        {
            WeldedIsland island;
            if (part != null && PartToIsland.TryGetValue(part.flightID, out island))
            {
                return island;
            }

            return null;
        }

        internal WeldedIsland GetIslandByRoot(Part rootPart)
        {
            WeldedIsland island;
            if (rootPart != null && RootIdToIsland.TryGetValue(rootPart.flightID, out island))
            {
                return island;
            }

            return null;
        }

        internal bool IsIslandRoot(Part part)
        {
            return part != null && RootIdToIsland.ContainsKey(part.flightID);
        }

        internal bool AreInSameIsland(Part a, Part b)
        {
            WeldedIsland ia = GetIsland(a);
            WeldedIsland ib = GetIsland(b);
            return ia != null && ReferenceEquals(ia, ib);
        }

        internal void AddIsland(WeldedIsland island)
        {
            Islands.Add(island);
            PartToIsland[island.RootPartId] = island;
            RootIdToIsland[island.RootPartId] = island;
        }

        internal void AssignPart(Part part, WeldedIsland island)
        {
            island.AddPart(part);
            PartToIsland[part.flightID] = island;
        }
    }

    /// <summary>
    /// Partitions a vessel's part tree into maximal rigid islands separated only
    /// at articulation boundaries: wheels/landing gear (ModuleWheelBase),
    /// robotic servos (BaseServo / IRoboticServo / modded robotic servos),
    /// moving-side children of servos, and unlocked Klaw grapple pivots.
    ///
    /// Pure rigid vessels with zero articulation boundaries produce exactly one
    /// island rooted at vessel.rootPart, preserving 100% alpha.16 parity.
    /// </summary>
    internal static class IslandPartitioner
    {
        private static readonly FieldInfo GrapplePivotJointField =
            AccessTools.Field(typeof(ModuleGrappleNode), "pivotJoint");
        private static readonly FieldInfo GrappleJointField =
            AccessTools.Field(typeof(ModuleGrappleNode), "GrappleJoint");

        internal static bool IsBoundaryPart(Part part)
        {
            return WheelCompat.IsWheelPart(part) || RoboticsCompat.IsRoboticServoPart(part);
        }

        internal static IslandPartition Partition(Vessel vessel)
        {
            IslandPartition partition = new IslandPartition();
            if (vessel == null || vessel.rootPart == null || vessel.parts == null)
            {
                return partition;
            }

            HashSet<uint> vesselPartIds = new HashSet<uint>();
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part p = vessel.parts[i];
                if (p != null)
                {
                    vesselPartIds.Add(p.flightID);
                }
            }

            Queue<Part> queue = new Queue<Part>();
            HashSet<uint> visited = new HashSet<uint>();

            WeldedIsland rootIsland = new WeldedIsland(
                vessel.rootPart,
                WheelCompat.IsWheelPart(vessel.rootPart),
                RoboticsCompat.IsRoboticServoPart(vessel.rootPart),
                false,
                false);
            partition.AddIsland(rootIsland);
            visited.Add(vessel.rootPart.flightID);
            queue.Enqueue(vessel.rootPart);

            while (queue.Count > 0)
            {
                Part current = queue.Dequeue();
                WeldedIsland currentIsland = partition.GetIsland(current);
                if (current.children == null)
                {
                    continue;
                }

                for (int i = 0; i < current.children.Count; i++)
                {
                    Part child = current.children[i];
                    if (child == null || !vesselPartIds.Contains(child.flightID) || !visited.Add(child.flightID))
                    {
                        continue;
                    }

                    bool isWheel = WheelCompat.IsWheelPart(child);
                    bool isServo = RoboticsCompat.IsRoboticServoPart(child);
                    bool isServoMovingChild = RoboticsCompat.IsAttachedToServoMovingSide(current, child);
                    bool isUnlockedGrappleChild = IsUnlockedGrappleBoundary(current, child);

                    if (isWheel || isServo || isServoMovingChild || isUnlockedGrappleChild)
                    {
                        WeldedIsland childIsland = new WeldedIsland(
                            child,
                            isWheel,
                            isServo,
                            isUnlockedGrappleChild,
                            isServoMovingChild);
                        partition.AddIsland(childIsland);
                    }
                    else
                    {
                        partition.AssignPart(child, currentIsland);
                    }

                    queue.Enqueue(child);
                }
            }

            // Defensive fallback for any disconnected part in vessel.parts.
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part != null && visited.Add(part.flightID))
                {
                    WeldedIsland orphanIsland = new WeldedIsland(
                        part,
                        WheelCompat.IsWheelPart(part),
                        RoboticsCompat.IsRoboticServoPart(part),
                        false,
                        false);
                    partition.AddIsland(orphanIsland);
                }
            }

            return partition;
        }

        internal static bool IsUnlockedGrappleBoundary(Part parentPart, Part childPart)
        {
            if (parentPart == null || childPart == null)
            {
                return false;
            }

            return HasUnlockedGrappleTargeting(parentPart, childPart) ||
                   HasUnlockedGrappleTargeting(childPart, parentPart);
        }

        internal static bool HasUnlockedGrapplePivot(Part part, out ActiveJointPivot pivot)
        {
            pivot = null;
            if (part == null || part.Modules == null || GrapplePivotJointField == null)
            {
                return false;
            }

            for (int i = 0; i < part.Modules.Count; i++)
            {
                ModuleGrappleNode grapple = part.Modules[i] as ModuleGrappleNode;
                if (grapple == null)
                {
                    continue;
                }

                ActiveJointPivot candidate =
                    GrapplePivotJointField.GetValue(grapple) as ActiveJointPivot;
                if (candidate != null && candidate.isValid &&
                    candidate.driveMode != ActiveJoint.DriveMode.Park &&
                    candidate.driveMode != ActiveJoint.DriveMode.NoJoint)
                {
                    pivot = candidate;
                    return true;
                }
            }

            return false;
        }

        internal static void CollectUnlockedGrappleJointIds(Vessel vessel, HashSet<int> preservedJointIds)
        {
            if (vessel == null || vessel.parts == null || preservedJointIds == null)
            {
                return;
            }

            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part == null || part.Modules == null)
                {
                    continue;
                }

                for (int m = 0; m < part.Modules.Count; m++)
                {
                    ModuleGrappleNode grapple = part.Modules[m] as ModuleGrappleNode;
                    if (grapple == null)
                    {
                        continue;
                    }

                    if (GrapplePivotJointField == null)
                    {
                        continue;
                    }

                    ActiveJointPivot pivot =
                        GrapplePivotJointField.GetValue(grapple) as ActiveJointPivot;
                    if (pivot == null || !pivot.isValid ||
                        pivot.driveMode == ActiveJoint.DriveMode.Park ||
                        pivot.driveMode == ActiveJoint.DriveMode.NoJoint)
                    {
                        continue;
                    }

                    if (GrappleJointField != null)
                    {
                        PartJoint grabJoint = GrappleJointField.GetValue(grapple) as PartJoint;
                        if (grabJoint != null && grabJoint.joints != null)
                        {
                            for (int j = 0; j < grabJoint.joints.Count; j++)
                            {
                                ConfigurableJoint cj = grabJoint.joints[j];
                                if (cj != null)
                                {
                                    preservedJointIds.Add(cj.GetInstanceID());
                                }
                            }
                        }
                    }

                    if (pivot.joint != null)
                    {
                        preservedJointIds.Add(pivot.joint.GetInstanceID());
                    }

                    if (pivot.pJoint != null && pivot.pJoint.joints != null)
                    {
                        for (int j = 0; j < pivot.pJoint.joints.Count; j++)
                        {
                            ConfigurableJoint cj = pivot.pJoint.joints[j];
                            if (cj != null)
                            {
                                preservedJointIds.Add(cj.GetInstanceID());
                            }
                        }
                    }
                }
            }
        }

        private static bool HasUnlockedGrappleTargeting(Part grapplePart, Part otherPart)
        {
            if (grapplePart.Modules == null || GrapplePivotJointField == null)
            {
                return false;
            }

            for (int i = 0; i < grapplePart.Modules.Count; i++)
            {
                ModuleGrappleNode grapple = grapplePart.Modules[i] as ModuleGrappleNode;
                if (grapple == null)
                {
                    continue;
                }

                if (grapple.dockedPartUId != otherPart.flightID)
                {
                    continue;
                }

                ActiveJointPivot pivot =
                    GrapplePivotJointField.GetValue(grapple) as ActiveJointPivot;
                if (pivot != null && pivot.isValid &&
                    pivot.driveMode != ActiveJoint.DriveMode.Park &&
                    pivot.driveMode != ActiveJoint.DriveMode.NoJoint)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
