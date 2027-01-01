using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RuntimeWeldPrototype
{
    /// <summary>
    /// Wheel and landing-gear compatibility helpers. Every Part with a
    /// ModuleWheelBase remains an un-demoted physical leaf island root attached
    /// to its parent island's Rigidbody via a standard PartJoint. After welding
    /// or restoring stock physics, refresh KSPWheelController.tgtRb so suspension
    /// and motor reaction forces always target the live parent Rigidbody.
    /// </summary>
    internal static class WheelCompat
    {
        private static readonly FieldInfo WheelControllerField =
            AccessTools.Field(typeof(ModuleWheelBase), "wheel");
        private static readonly FieldInfo WheelTargetParentField =
            AccessTools.Field(typeof(ModuleWheelBase), "tgtParent");

        internal static bool IsWheelPart(Part part)
        {
            if (part == null || part.Modules == null)
            {
                return false;
            }

            for (int i = 0; i < part.Modules.Count; i++)
            {
                PartModule module = part.Modules[i];
                if (module == null)
                {
                    continue;
                }

                if (module is ModuleWheelBase || module.moduleName == "ModuleWheelBase")
                {
                    return true;
                }
            }

            return false;
        }

        internal static int RefreshWheelTargets(Vessel vessel)
        {
            if (vessel == null || vessel.parts == null)
            {
                return 0;
            }

            int refreshed = 0;
            for (int i = 0; i < vessel.parts.Count; i++)
            {
                Part part = vessel.parts[i];
                if (part == null || part.Modules == null)
                {
                    continue;
                }

                for (int m = 0; m < part.Modules.Count; m++)
                {
                    ModuleWheelBase wheelBase = part.Modules[m] as ModuleWheelBase;
                    if (wheelBase == null)
                    {
                        continue;
                    }

                    if (!wheelBase.ApplyForcesToParent || part.parent == null)
                    {
                        continue;
                    }

                    Rigidbody targetRb = part.parent.Rigidbody;
                    if (WheelControllerField != null)
                    {
                        KSPWheelController controller =
                            WheelControllerField.GetValue(wheelBase) as KSPWheelController;
                        if (controller != null && controller.tgtRb != targetRb)
                        {
                            controller.tgtRb = targetRb;
                            refreshed++;
                        }
                    }

                    if (WheelTargetParentField != null)
                    {
                        WheelTargetParentField.SetValue(wheelBase, part.parent);
                    }
                }
            }

            return refreshed;
        }
    }
}
