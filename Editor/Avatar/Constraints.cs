using System;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // VRChat constraints are read by serialized field name (the SDK is not referenced).
    internal static class Constraints
    {
        internal static bool Is(Component component) => component is IConstraint || component && IsVrc(component);

        private static bool IsVrc(Component component)
        {
            string type = component.GetType().Name;
            return type.StartsWith("VRC", StringComparison.Ordinal) && type.EndsWith("Constraint", StringComparison.Ordinal);
        }

        // VRChat constraint: its Target Transform, else its own.
        internal static Transform Target(Component constraint)
        {
            if (constraint is IConstraint) return constraint.transform;
            using (var serialized = new SerializedObject(constraint))
                return serialized.FindProperty("TargetTransform")?.objectReferenceValue is Transform target && target ? target : constraint.transform;
        }

        // Only a scale constraint writes its target's scale; a parent constraint does not ("does not affect scale" in Unity's manual; ScaleMode is
        // None in VRChat's VRCParentConstraintBase, read in SDK 3.11.0-beta.3).
        internal static bool Scales(Component component) => Is(component) && component.GetType().Name.EndsWith("ScaleConstraint", StringComparison.Ordinal);

        // Own weight and any source's above zero. Unknown layouts count as unweighted: what a constraint without a weighted source does is not
        // proven.
        internal static bool Weighted(Component constraint)
        {
            if (constraint is IConstraint unity)
                return unity.weight > 0 && Enumerable.Range(0, unity.sourceCount).Any(i => unity.GetSource(i).weight > 0 && unity.GetSource(i).sourceTransform);
            using (var serialized = new SerializedObject(constraint))
            {
                if (!(serialized.FindProperty("GlobalWeight") is SerializedProperty global) || global.floatValue <= 0) return false;
                var it = serialized.GetIterator();
                while (it.Next(true))
                    if (it.propertyPath.StartsWith("Sources", StringComparison.Ordinal) && it.name == "Weight" && it.propertyType == SerializedPropertyType.Float && it.floatValue > 0)
                        return true;
            }
            return false;
        }
    }
}
