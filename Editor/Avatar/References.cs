using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    internal static class References
    {
        // In saved order. The caller's writes are applied once it has seen all.
        internal static IEnumerable<SerializedProperty> In(Object holder)
        {
            using (var serialized = new SerializedObject(holder))
            {
                var field = serialized.GetIterator();
                while (field.Next(true))
                    if (field.propertyType == SerializedPropertyType.ObjectReference && field.objectReferenceValue) yield return field;
                if (serialized.hasModifiedProperties) serialized.ApplyModifiedPropertiesWithoutUndo();
            }
        }
    }
}
