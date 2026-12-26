using System;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Read and written by serialized field name (the SDK is not referenced).
    internal static class Descriptor
    {
        internal static bool Is(Component component) => component && component.GetType().Name == "VRCAvatarDescriptor";

        internal static Component Of(GameObject avatar) => avatar ? avatar.GetComponents<Component>().FirstOrDefault(Is) : null;

        // Null when the avatar has none.
        internal static Object Menu(GameObject avatar) => Asset(avatar, "expressionsMenu");
        internal static Object Parameters(GameObject avatar) => Asset(avatar, "expressionParameters");

        private static Object Asset(GameObject avatar, string field)
        {
            var descriptor = Of(avatar);
            if (!descriptor) return null;
            using (var serialized = new SerializedObject(descriptor)) return serialized.FindProperty(field)?.objectReferenceValue;
        }

        internal static void SetMenu(GameObject avatar, Object menu)
        {
            using (var serialized = new SerializedObject(Of(avatar)))
            {
                serialized.FindProperty("expressionsMenu").objectReferenceValue = menu;
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        // Eyelid shapes are stored by number: when on this mesh, they move to host's, numbered as number says (-1 is none).
        internal static void MoveEyelids(GameObject avatar, SkinnedMeshRenderer renderer, SkinnedMeshRenderer host, Func<int, int> number) =>
            Move(avatar, renderer, host, "customEyeLookSettings.eyelidsSkinnedMesh", serialized =>
            {
                var numbers = serialized.FindProperty("customEyeLookSettings.eyelidsBlendshapes");
                for (int i = 0; numbers != null && i < numbers.arraySize; i++)
                    if (numbers.GetArrayElementAtIndex(i) is var element && element.intValue >= 0) element.intValue = number(element.intValue);
            });

        internal static void MoveEyelids(Edit edit, SkinnedMeshRenderer renderer, Func<int, int> number)
        {
            var root = edit.Avatar.Root;
            if (Of(root)) edit.Change(Of(root), () => MoveEyelids(root, renderer, renderer, number));
        }

        // Same for lip sync shapes, stored by name.
        internal static void MoveVisemes(GameObject avatar, SkinnedMeshRenderer renderer, SkinnedMeshRenderer host, Func<string, string> name) =>
            Move(avatar, renderer, host, "VisemeSkinnedMesh", serialized =>
            {
                var shapes = serialized.FindProperty("VisemeBlendShapes");
                for (int i = 0; shapes != null && i < shapes.arraySize; i++)
                    if (shapes.GetArrayElementAtIndex(i) is var element) element.stringValue = name(element.stringValue ?? "");
                if (serialized.FindProperty("MouthOpenBlendShapeName") is var mouth && mouth != null) mouth.stringValue = name(mouth.stringValue ?? "");
            });

        private static void Move(GameObject avatar, SkinnedMeshRenderer from, SkinnedMeshRenderer to, string field, Action<SerializedObject> shapes)
        {
            var descriptor = Of(avatar);
            if (!descriptor) return;
            using (var serialized = new SerializedObject(descriptor))
            {
                var mesh = serialized.FindProperty(field);
                if (mesh == null || mesh.objectReferenceValue != from) return;
                mesh.objectReferenceValue = to;
                shapes(serialized);
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
        }
    }
}
