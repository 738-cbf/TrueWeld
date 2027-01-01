using System;
using System.Collections.Generic;
using System.Reflection;
using Expansions.Serenity;
using HarmonyLib;
using UnityEngine;

namespace RuntimeWeldPrototype
{
    /// <summary>
    /// Breaking Ground (Expansions.Serenity) and modded robotics compatibility
    /// helpers. All Serenity types reside in Assembly-CSharp.dll, so no DLC DLL
    /// reference is required.
    ///
    /// Every BaseServo subclass owns a second Rigidbody (movingPartRB, cached on
    /// Part.servoRb) linked to the servo's base Rigidbody by servoJoint. Servos
    /// stay un-demoted island roots, their base-side children may weld into the
    /// servo base island, and their moving-side children start separate islands
    /// whose preserved attachJoints connect to movingPartRB.
    ///
    /// Non-articulating controllers such as ModuleRoboticController (KAL-1000)
    /// have no separate Rigidbody or Joint and weld safely into their parent island.
    /// </summary>
    internal static class RoboticsCompat
    {
        private static readonly Type RoboticServoInterfaceType =
            typeof(BaseServo).Assembly.GetType("Expansions.Serenity.IRoboticServo");
        private static readonly FieldInfo ServoJointField =
            AccessTools.Field(typeof(BaseServo), "servoJoint");
        private static readonly FieldInfo MovingPartObjectField =
            AccessTools.Field(typeof(BaseServo), "movingPartObject");
        private static readonly FieldInfo MovingPartRbField =
            AccessTools.Field(typeof(BaseServo), "movingPartRB");

        internal static bool IsRoboticControllerOnly(Part part)
        {
            if (part == null || part.Modules == null)
            {
                return false;
            }

            bool hasController = false;
            bool hasServo = false;
            for (int i = 0; i < part.Modules.Count; i++)
            {
                PartModule module = part.Modules[i];
                if (module == null)
                {
                    continue;
                }

                string name = module.moduleName ?? String.Empty;
                if (module is ModuleRoboticController || name == "ModuleRoboticController")
                {
                    hasController = true;
                }
                else if (IsServoModule(module, name))
                {
                    hasServo = true;
                }
            }

            return hasController && !hasServo;
        }

        internal static bool IsRoboticServoPart(Part part)
        {
            if (part == null || part.Modules == null)
            {
                return false;
            }

            BaseServo baseServo;
            if (part.isBaseServo(out baseServo) && baseServo != null)
            {
                return true;
            }

            for (int i = 0; i < part.Modules.Count; i++)
            {
                PartModule module = part.Modules[i];
                if (module == null)
                {
                    continue;
                }

                if (IsServoModule(module, module.moduleName ?? String.Empty))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsStockBaseServoPart(Part part, out BaseServo servo)
        {
            servo = null;
            if (part == null || part.Modules == null)
            {
                return false;
            }

            if (part.isBaseServo(out servo) && servo != null)
            {
                return true;
            }

            for (int i = 0; i < part.Modules.Count; i++)
            {
                BaseServo candidate = part.Modules[i] as BaseServo;
                if (candidate != null)
                {
                    servo = candidate;
                    return true;
                }
            }

            return false;
        }

        private static bool IsServoModule(PartModule module, string moduleName)
        {
            if (module is BaseServo ||
                (RoboticServoInterfaceType != null && RoboticServoInterfaceType.IsInstanceOfType(module)))
            {
                return true;
            }

            if (module is ModuleRoboticController ||
                String.Equals(moduleName, "ModuleRoboticController", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return moduleName.IndexOf("Robotic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   moduleName.IndexOf("Servo", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static bool IsAttachedToServoMovingSide(Part parentPart, Part childPart)
        {
            if (parentPart == null || childPart == null)
            {
                return false;
            }

            BaseServo servo;
            if (!IsStockBaseServoPart(parentPart, out servo))
            {
                // For non-BaseServo modded robotic parts, conservatively keep
                // direct children as separate islands so any custom moving joint
                // remains intact.
                return IsRoboticServoPart(parentPart);
            }

            Rigidbody movingRb = GetMovingRigidbody(parentPart, servo);

            AttachNode parentNode = parentPart.FindAttachNodeByPart(childPart);
            if (parentNode != null)
            {
                Rigidbody attachRb = servo.AttachServoRigidBody(parentNode);
                if (movingRb != null && attachRb == movingRb)
                {
                    return true;
                }

                if (attachRb != null && attachRb == parentPart.rb)
                {
                    return false;
                }

                if (NodeMatchesList(parentNode.id, servo.servoAttachNodes) ||
                    NodeMatchesList(parentNode.srfAttachMeshName, servo.servoSrfMeshNames))
                {
                    return true;
                }
            }

            if (childPart.attachJoint != null && movingRb != null)
            {
                for (int i = 0; i < childPart.attachJoint.joints.Count; i++)
                {
                    ConfigurableJoint joint = childPart.attachJoint.joints[i];
                    if (joint != null && joint.connectedBody == movingRb)
                    {
                        return true;
                    }
                }
            }

            if (childPart.attachMode == AttachModes.SRF_ATTACH &&
                childPart.srfAttachNode != null &&
                NodeMatchesList(childPart.srfAttachNode.srfAttachMeshName, servo.servoSrfMeshNames))
            {
                return true;
            }

            GameObject movingObj = MovingPartObjectField != null
                ? MovingPartObjectField.GetValue(servo) as GameObject
                : null;
            if (movingObj != null && childPart.partTransform != null &&
                childPart.partTransform.IsChildOf(movingObj.transform))
            {
                return true;
            }

            return false;
        }

        internal static Rigidbody GetMovingRigidbody(Part part, BaseServo servo)
        {
            if (part != null && part.servoRb != null)
            {
                return part.servoRb;
            }

            if (servo != null && MovingPartRbField != null)
            {
                return MovingPartRbField.GetValue(servo) as Rigidbody;
            }

            return null;
        }

        internal static int CollectPreservedServoJointIds(Vessel vessel, HashSet<int> preservedJointIds)
        {
            if (vessel == null || vessel.parts == null || preservedJointIds == null)
            {
                return 0;
            }

            int count = 0;
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part == null || part.Modules == null)
                {
                    continue;
                }

                for (int m = 0; m < part.Modules.Count; m++)
                {
                    BaseServo servo = part.Modules[m] as BaseServo;
                    if (servo == null)
                    {
                        continue;
                    }

                    if (ServoJointField != null)
                    {
                        ConfigurableJoint servoJoint =
                            ServoJointField.GetValue(servo) as ConfigurableJoint;
                        if (servoJoint != null && preservedJointIds.Add(servoJoint.GetInstanceID()))
                        {
                            count++;
                        }
                    }

                    PartJoint pJoint = servo.pJoint;
                    if (pJoint != null && pJoint.joints != null)
                    {
                        for (int j = 0; j < pJoint.joints.Count; j++)
                        {
                            ConfigurableJoint cj = pJoint.joints[j];
                            if (cj != null && preservedJointIds.Add(cj.GetInstanceID()))
                            {
                                count++;
                            }
                        }
                    }

                    GameObject movingObj = MovingPartObjectField != null
                        ? MovingPartObjectField.GetValue(servo) as GameObject
                        : null;
                    if (movingObj != null)
                    {
                        Joint[] movingJoints = movingObj.GetComponents<Joint>();
                        for (int j = 0; j < movingJoints.Length; j++)
                        {
                            Joint mj = movingJoints[j];
                            if (mj != null && preservedJointIds.Add(mj.GetInstanceID()))
                            {
                                count++;
                            }
                        }
                    }
                }
            }

            return count;
        }

        internal static int CountLiveServoRigidbodies(Vessel vessel)
        {
            if (vessel == null || vessel.parts == null)
            {
                return 0;
            }

            HashSet<int> rbIds = new HashSet<int>();
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part != null && part.servoRb != null)
                {
                    rbIds.Add(part.servoRb.GetInstanceID());
                }
            }

            return rbIds.Count;
        }

        internal static void CollectServoRigidbodies(Vessel vessel, HashSet<int> seenIds, List<Rigidbody> bodies)
        {
            if (vessel == null || vessel.parts == null)
            {
                return;
            }

            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part != null && part.servoRb != null && seenIds.Add(part.servoRb.GetInstanceID()))
                {
                    bodies.Add(part.servoRb);
                }
            }
        }

        private static bool NodeMatchesList(string nodeName, string csvList)
        {
            if (String.IsNullOrEmpty(nodeName) || String.IsNullOrEmpty(csvList))
            {
                return false;
            }

            string[] tokens = csvList.Split(',');
            for (int i = 0; i < tokens.Length; i++)
            {
                if (String.Equals(tokens[i].Trim(), nodeName.Trim(), StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
