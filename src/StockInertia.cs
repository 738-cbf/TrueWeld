using System;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace RuntimeWeldPrototype
{
    // Part identity survives docking and staging, vessel IDs and root bodies do not.
    // Snapshot each stock body's local principal axes once, before demotion. A
    // later promotion may give that Part a temporary or already compound tensor.
    internal sealed class StockInertia
    {
        private static readonly ConditionalWeakTable<Part, StockInertia> Originals =
            new ConditionalWeakTable<Part, StockInertia>();
        private static readonly ConditionalWeakTable<Part, object> StockPhysicsless =
            new ConditionalWeakTable<Part, object>();
        private static readonly object Marker = new object();

        private readonly Vector3 moments;
        private readonly Quaternion rotation;
        private readonly Vector3 center;

        private StockInertia(Rigidbody body)
        {
            // Match Part.ValidateInertiaTensor, including its one tonne floor.
            moments = body.inertiaTensor / Mathf.Max(1f, body.mass);
            rotation = body.inertiaTensorRotation;
            center = body.centerOfMass;
        }

        internal static bool IsStockPhysicsless(Part part)
        {
            if (part == null)
            {
                return false;
            }

            StockInertia existing;
            if (Originals.TryGetValue(part, out existing))
            {
                return false;
            }

            if (part.vessel != null && part == part.vessel.rootPart)
            {
                return false;
            }

            object marker;
            if (StockPhysicsless.TryGetValue(part, out marker))
            {
                return true;
            }

            return part.PhysicsSignificance == 1 &&
                   part.FindModuleImplementing<ModuleDockingNode>() == null &&
                   part.FindModuleImplementing<ModuleGrappleNode>() == null &&
                   !IslandPartitioner.IsBoundaryPart(part);
        }

        private static readonly System.Reflection.FieldInfo PartInertiaTensorField =
            HarmonyLib.AccessTools.Field(typeof(Part), "inertiaTensor");

        internal static bool TryRestoreOriginalInertia(Part part)
        {
            if (part == null || part.rb == null)
            {
                return false;
            }

            StockInertia source;
            if (!Originals.TryGetValue(part, out source))
            {
                return false;
            }

            part.rb.centerOfMass = source.center;
            part.rb.inertiaTensorRotation = source.rotation;
            if (PartInertiaTensorField != null)
            {
                PartInertiaTensorField.SetValue(part, source.moments);
            }
            part.rb.inertiaTensor = source.moments * Mathf.Max(1f, part.rb.mass);
            return true;
        }

        internal static void Capture(Vessel vessel)
        {
            foreach (Part part in vessel.parts)
            {
                StockInertia existing;
                object physicsless;
                if (part.rb == null)
                {
                    if (part.physicalSignificance == Part.PhysicalSignificance.NONE &&
                        !Originals.TryGetValue(part, out existing) &&
                        !StockPhysicsless.TryGetValue(part, out physicsless))
                    {
                        StockPhysicsless.Add(part, Marker);
                    }
                    continue;
                }

                // Never snapshot a stock-physicsless part that was later promoted
                // into a detached compound root; doing so would double-count its
                // descendants' intrinsic and parallel-axis inertia.
                if (!Originals.TryGetValue(part, out existing) &&
                    !StockPhysicsless.TryGetValue(part, out physicsless))
                {
                    Originals.Add(part, new StockInertia(part.rb));
                }
            }
        }

        internal static bool Calculate(Vessel vessel, Vector3 com, out Vector3 values, out Quaternion axes)
        {
            if (vessel == null || vessel.rootPart == null)
            {
                values = Vector3.one;
                axes = Quaternion.identity;
                return false;
            }

            return CalculateForParts(vessel.rootPart, vessel.parts, null, com, out values, out axes);
        }

        internal static bool CalculateForIsland(WeldedIsland island, Vector3 com, out Vector3 values, out Quaternion axes)
        {
            if (island == null || island.RootPart == null)
            {
                values = Vector3.one;
                axes = Quaternion.identity;
                return false;
            }

            return CalculateForParts(island.RootPart, island.Parts, island.PartIds, com, out values, out axes);
        }

        private static bool CalculateForParts(
            Part rootPart,
            System.Collections.Generic.List<Part> parts,
            System.Collections.Generic.HashSet<uint> allowedPartIds,
            Vector3 com,
            out Vector3 values,
            out Quaternion axes)
        {
            Transform root = rootPart.partTransform;
            Quaternion worldToRoot = Quaternion.Inverse(root.rotation);
            var tensor = new Matrix4x4();
            int bodies = 0;
            for (int i = 0; i < parts.Count; i++)
            {
                Part part = parts[i];
                StockInertia source;
                if (!Originals.TryGetValue(part, out source)) continue;
                bodies++;
                // A stock physicsless accessory contributed to its parent's
                // Rigidbody. Don't invent an extra intrinsic tensor for it.
                float mass = GroupMass(part, allowedPartIds);
                Vector3 displacement = root.InverseTransformPoint(
                    part.partTransform.TransformPoint(source.center)) - com;
                Quaternion orientation = worldToRoot * part.partTransform.rotation * source.rotation;
                Vector3 intrinsic = source.moments * Mathf.Max(1f, mass);
                AddOuter(ref tensor, orientation * Vector3.right, intrinsic.x);
                AddOuter(ref tensor, orientation * Vector3.up, intrinsic.y);
                AddOuter(ref tensor, orientation * Vector3.forward, intrinsic.z);
                float parallel = mass * displacement.sqrMagnitude;
                tensor.m00 += parallel;
                tensor.m11 += parallel;
                tensor.m22 += parallel;
                AddOuter(ref tensor, displacement, -mass);
            }
            tensor.m10 = tensor.m01;
            tensor.m20 = tensor.m02;
            tensor.m21 = tensor.m12;
            return PrincipalAxes(tensor, out values, out axes) && bodies > 0;
        }

        private static float GroupMass(Part part, System.Collections.Generic.HashSet<uint> allowedPartIds)
        {
            float mass = part.mass + part.resourceMass;
            foreach (Part child in part.children)
            {
                if (allowedPartIds != null && !allowedPartIds.Contains(child.flightID)) continue;
                StockInertia existing;
                if (!Originals.TryGetValue(child, out existing)) mass += GroupMass(child, allowedPartIds);
            }
            return mass;
        }

        private static void AddOuter(ref Matrix4x4 m, Vector3 v, float scale)
        {
            m.m00 += scale * v.x * v.x;
            m.m01 += scale * v.x * v.y;
            m.m02 += scale * v.x * v.z;
            m.m11 += scale * v.y * v.y;
            m.m12 += scale * v.y * v.z;
            m.m22 += scale * v.z * v.z;
        }

        // Double-precision Jacobi rotations diagonalize the real symmetric tensor.
        // Keep the rotation as well as the moments for off-axis and asymmetric craft.
        internal static bool PrincipalAxes(Matrix4x4 m, out Vector3 values, out Quaternion axes)
        {
            double[,] a = new double[3, 3];
            double[,] basis = new double[3, 3];
            for (int r = 0; r < 3; r++)
            {
                for (int c = 0; c < 3; c++)
                {
                    a[r, c] = 0.5 * ((double)m[r, c] + (double)m[c, r]);
                    basis[r, c] = r == c ? 1.0 : 0.0;
                }
            }

            double trace = a[0, 0] + a[1, 1] + a[2, 2];
            double tolerance = 1e-12 * Math.Abs(trace);
            for (int iteration = 0; iteration < 24; iteration++)
            {
                int p = 0, q = 1;
                double maxOff = Math.Abs(a[0, 1]);
                if (Math.Abs(a[0, 2]) > maxOff) { p = 0; q = 2; maxOff = Math.Abs(a[0, 2]); }
                if (Math.Abs(a[1, 2]) > maxOff) { p = 1; q = 2; maxOff = Math.Abs(a[1, 2]); }
                if (maxOff <= tolerance) break;

                double diff = a[q, q] - a[p, p];
                double angle = 0.5 * Math.Atan2(2.0 * a[p, q], diff);
                double cos = Math.Cos(angle);
                double sin = Math.Sin(angle);

                for (int i = 0; i < 3; i++)
                {
                    if (i != p && i != q)
                    {
                        double aip = a[i, p];
                        double aiq = a[i, q];
                        a[i, p] = a[p, i] = cos * aip - sin * aiq;
                        a[i, q] = a[q, i] = sin * aip + cos * aiq;
                    }
                }

                double app = a[p, p];
                double aqq = a[q, q];
                double apq = a[p, q];
                a[p, p] = cos * cos * app - 2.0 * sin * cos * apq + sin * sin * aqq;
                a[q, q] = sin * sin * app + 2.0 * sin * cos * apq + cos * cos * aqq;
                a[p, q] = a[q, p] = 0.0;

                for (int i = 0; i < 3; i++)
                {
                    double bip = basis[i, p];
                    double biq = basis[i, q];
                    basis[i, p] = cos * bip - sin * biq;
                    basis[i, q] = sin * bip + cos * biq;
                }
            }

            values = new Vector3((float)a[0, 0], (float)a[1, 1], (float)a[2, 2]);
            axes = Quaternion.identity;
            if (double.IsNaN(a[0, 0]) || double.IsNaN(a[1, 1]) || double.IsNaN(a[2, 2]) ||
                double.IsInfinity(a[0, 0]) || double.IsInfinity(a[1, 1]) || double.IsInfinity(a[2, 2]) ||
                !(values.x > 0f && values.y > 0f && values.z > 0f) ||
                float.IsInfinity(values.sqrMagnitude))
            {
                return false;
            }

            Vector3 forward = new Vector3((float)basis[0, 2], (float)basis[1, 2], (float)basis[2, 2]);
            Vector3 up = new Vector3((float)basis[0, 1], (float)basis[1, 1], (float)basis[2, 1]);
            if (forward.sqrMagnitude < 1e-12f || up.sqrMagnitude < 1e-12f)
            {
                return false;
            }

            axes = Quaternion.LookRotation(forward, up);
            return true;
        }
    }
}
