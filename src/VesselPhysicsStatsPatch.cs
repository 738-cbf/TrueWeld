using HarmonyLib;
using UnityEngine;

namespace RuntimeWeldPrototype
{
    /// <summary>
    /// VesselPrecalculate normally combines many Rigidbodies and applies the
    /// parallel-axis theorem from each Rigidbody transform to the vessel CoM.
    /// A welded vessel already stores its complete inertia about its shifted CoM
    /// in one Rigidbody. Stock also derives Vessel.CoM from the remaining root
    /// Part's original CoMOffset instead of the Rigidbody's aggregate center.
    /// Correct both values so the camera, SAS, and control modules use the same
    /// physical center and rotational model as PhysX.
    /// </summary>
    [HarmonyPatch(typeof(VesselPrecalculate), "CalculatePhysicsStats")]
    internal static class VesselPhysicsStatsPatch
    {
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

            Rigidbody body = vessel.rootPart.rb;
            Vector3 worldCenterOfMass = body.worldCenterOfMass;
            vessel.CoM = worldCenterOfMass;
            vessel.CoMD = worldCenterOfMass;
            vessel.localCoM = vessel.vesselTransform.InverseTransformPoint(worldCenterOfMass);
            vessel.totalMass = body.mass;

            Transform referenceTransform = vessel.ReferenceTransform;
            if (referenceTransform == null)
            {
                return;
            }

            Quaternion principalToReference =
                Quaternion.Inverse(referenceTransform.rotation) *
                body.transform.rotation *
                body.inertiaTensorRotation;
            Matrix4x4 rotation = Matrix4x4.Rotate(principalToReference);
            Vector3 principal = body.inertiaTensor;

            vessel.MOI = new Vector3(
                Square(rotation.m00) * principal.x + Square(rotation.m01) * principal.y + Square(rotation.m02) * principal.z,
                Square(rotation.m10) * principal.x + Square(rotation.m11) * principal.y + Square(rotation.m12) * principal.z,
                Square(rotation.m20) * principal.x + Square(rotation.m21) * principal.y + Square(rotation.m22) * principal.z);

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
