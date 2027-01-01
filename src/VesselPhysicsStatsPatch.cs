using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace RuntimeWeldPrototype
{
    /// <summary>
    /// VesselPrecalculate normally combines many Rigidbodies and applies the
    /// parallel-axis theorem from each Rigidbody transform to the vessel CoM.
    /// Each welded island already stores its complete inertia about its shifted
    /// CoM in its island root Rigidbody; Breaking Ground BaseServo parts also
    /// carry a separate movingPartRB (Part.servoRb). Combine all live island
    /// roots and servo bodies via the parallel-axis theorem so the camera, SAS,
    /// and autopilot mods use the exact physical center and rotational model.
    ///
    /// For a single-island vessel with no servo Rigidbodies, this reduces
    /// identically to the single-body alpha.16 calculation.
    /// </summary>
    [HarmonyPatch(typeof(VesselPrecalculate), "CalculatePhysicsStats")]
    internal static class VesselPhysicsStatsPatch
    {
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Vessel ___vessel)
        {
            if (___vessel == null)
            {
                return;
            }

            Vessel vessel = ___vessel;
            if (!WeldRegistry.IsWelded(vessel) || vessel.rootPart == null ||
                vessel.rootPart.rb == null || vessel.packed)
            {
                return;
            }

            HashSet<int> seenIds = new HashSet<int>();
            List<Rigidbody> bodies = new List<Rigidbody>();
            WeldRegistry.CollectIslandRigidbodies(vessel, seenIds, bodies);
            if (bodies.Count == 0)
            {
                return;
            }

            Vector3 worldCenterOfMass;
            float totalMass;
            if (bodies.Count == 1)
            {
                Rigidbody single = bodies[0];
                worldCenterOfMass = single.worldCenterOfMass;
                totalMass = single.mass;
            }
            else
            {
                double massSum = 0.0;
                double wx = 0.0;
                double wy = 0.0;
                double wz = 0.0;
                for (int i = 0; i < bodies.Count; i++)
                {
                    Rigidbody rb = bodies[i];
                    double m = rb.mass;
                    Vector3 wc = rb.worldCenterOfMass;
                    massSum += m;
                    wx += wc.x * m;
                    wy += wc.y * m;
                    wz += wc.z * m;
                }

                if (massSum <= 0.0)
                {
                    return;
                }

                totalMass = (float)massSum;
                worldCenterOfMass = new Vector3(
                    (float)(wx / massSum),
                    (float)(wy / massSum),
                    (float)(wz / massSum));
            }

            vessel.CoM = worldCenterOfMass;
            vessel.CoMD = worldCenterOfMass;
            vessel.localCoM = vessel.vesselTransform.InverseTransformPoint(worldCenterOfMass);
            vessel.totalMass = totalMass;

            Transform referenceTransform = vessel.ReferenceTransform;
            if (referenceTransform == null)
            {
                return;
            }

            Quaternion invRefRot = Quaternion.Inverse(referenceTransform.rotation);
            if (bodies.Count == 1)
            {
                Rigidbody body = bodies[0];
                Quaternion principalToReference =
                    invRefRot * body.transform.rotation * body.inertiaTensorRotation;
                Matrix4x4 rotation = Matrix4x4.Rotate(principalToReference);
                Vector3 principal = body.inertiaTensor;

                vessel.MOI = new Vector3(
                    Square(rotation.m00) * principal.x + Square(rotation.m01) * principal.y + Square(rotation.m02) * principal.z,
                    Square(rotation.m10) * principal.x + Square(rotation.m11) * principal.y + Square(rotation.m12) * principal.z,
                    Square(rotation.m20) * principal.x + Square(rotation.m21) * principal.y + Square(rotation.m22) * principal.z);
            }
            else
            {
                double ixx = 0.0;
                double iyy = 0.0;
                double izz = 0.0;
                for (int i = 0; i < bodies.Count; i++)
                {
                    Rigidbody body = bodies[i];
                    Quaternion principalToReference =
                        invRefRot * body.transform.rotation * body.inertiaTensorRotation;
                    Matrix4x4 rotation = Matrix4x4.Rotate(principalToReference);
                    Vector3 principal = body.inertiaTensor;

                    ixx += Square(rotation.m00) * principal.x + Square(rotation.m01) * principal.y + Square(rotation.m02) * principal.z;
                    iyy += Square(rotation.m10) * principal.x + Square(rotation.m11) * principal.y + Square(rotation.m12) * principal.z;
                    izz += Square(rotation.m20) * principal.x + Square(rotation.m21) * principal.y + Square(rotation.m22) * principal.z;

                    Vector3 d = invRefRot * (body.worldCenterOfMass - worldCenterOfMass);
                    double d2 = (double)d.x * d.x + (double)d.y * d.y + (double)d.z * d.z;
                    double m = body.mass;
                    ixx += m * (d2 - (double)d.x * d.x);
                    iyy += m * (d2 - (double)d.y * d.y);
                    izz += m * (d2 - (double)d.z * d.z);
                }

                vessel.MOI = new Vector3((float)ixx, (float)iyy, (float)izz);
            }

            vessel.angularMomentum = new Vector3(
                vessel.MOI.x * (float)vessel.angularVelocityD.x,
                vessel.MOI.y * (float)vessel.angularVelocityD.y,
                vessel.MOI.z * (float)vessel.angularVelocityD.z);
        }

        private static float Square(float value)
        {
            return value * value;
        }
    }
}
