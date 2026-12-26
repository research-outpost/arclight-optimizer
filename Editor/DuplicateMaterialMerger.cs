using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Points renderer slots (and swap curves in build-owned clips) at one material when two are identical in everything Unity serializes: shader,
    // properties, texture references, keywords, render queue, override tags, disabled passes, flags. Never edits a material or source asset. Left
    // alone, as keeper and duplicate, when:
    // - a material.* curve animates a renderer that uses it (or a swap curve on that renderer lists it),
    // - a plain mesh draws it (or can be swapped to it) and its shader may read the object's own frame: Unity batches small plain meshes sharing a
    //   material with vertices already in world space, losing that frame. Also keeps a pair apart that only one plain mesh draws; costs one small
    //   material,
    // - the avatar has override controllers or an unreadable material (animation or serialization not fully known).
    // What is not rewritten keeps its identical material, so skipping a reference never changes the look.
    internal static class DuplicateMaterialMerger
    {
        private static readonly HashSet<string> Skipped = new HashSet<string>(StringComparer.Ordinal)
            { "m_Name", "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset" };
        private static readonly HashSet<string> SortedStrings = new HashSet<string>(StringComparer.Ordinal)
            { "m_ValidKeywords", "m_InvalidKeywords", "m_ShaderKeywords", "m_DisabledShaderPasses", "m_StringTagMap" };

        internal static int Merge(GameObject root, IEnumerable<RuntimeAnimatorController> controllers,
            Func<Motion, bool> isSpecialMotion, Func<UnityEngine.Object, bool> isBuildOwned)
        {
            var list = controllers.Where(c => c).ToArray();
            if (list.Any(c => !(c is AnimatorController))) return 0;

            var clips = list.Cast<AnimatorController>().SelectMany(AnimationClipDeduplicator.AllClips)
                .Concat(root.GetComponentsInChildren<Animation>(true).SelectMany(a => AnimationUtility.GetAnimationClips(a.gameObject)))
                .Where(clip => clip).Distinct().ToArray();
            var renderers = root.GetComponentsInChildren<Renderer>(true).Where(r => (r is MeshRenderer || r is SkinnedMeshRenderer) && !Exclusions.Excluded(r)).ToArray();
            var excluded = AnimatedMaterials(root, clips, renderers);
            var plain = renderers.Where(r => r is MeshRenderer).ToArray();
            bool ReadsObject(Material m) => m && !RigidAccessoryConverter.ObjectSpaceSafe(m) &&
                !string.Equals(m.GetTag("DisableBatching", false, ""), "True", StringComparison.OrdinalIgnoreCase);
            excluded.UnionWith(plain.SelectMany(r => r.sharedMaterials).Where(ReadsObject));

            // Materials that also sit where nothing below rewrites them (trail, particle system, excluded object, clip not the build's) ship anyway:
            // they are the keepers; replacing one elsewhere saves nothing.
            var held = new HashSet<Material>(root.GetComponentsInChildren<Renderer>(true).Except(renderers).SelectMany(r => r.sharedMaterials).Where(m => m));
            var candidates = new List<Material>();
            var seen = new HashSet<Material>();
            void Add(UnityEngine.Object value)
            {
                if (value is Material m && m && !excluded.Contains(m) && seen.Add(m)) candidates.Add(m);
            }
            var ownedClips = clips.Where(clip => isBuildOwned(clip) && !isSpecialMotion(clip)).ToArray();
            // Arclight Exclude leaves its objects untouched, so swaps onto them keep their materials.
            var protectedRenderers = root.GetComponentsInChildren<Renderer>(true).Where(Exclusions.Excluded).ToArray();
            bool Rewritten(AnimationClip clip, EditorCurveBinding binding) =>
                ownedClips.Contains(clip) && !protectedRenderers.Any(r => PathMatches(root, r, binding.path ?? ""));
            var swaps = clips.SelectMany(clip => SwapBindings(clip).Select(binding => (Clip: clip, Binding: binding,
                Materials: AnimationUtility.GetObjectReferenceCurve(clip, binding).Select(key => key.value).OfType<Material>().Where(m => m).ToArray()))).ToArray();
            foreach (var swap in swaps)
            {
                if (plain.Any(r => PathMatches(root, r, swap.Binding.path ?? ""))) excluded.UnionWith(swap.Materials.Where(ReadsObject));
                if (!Rewritten(swap.Clip, swap.Binding)) held.UnionWith(swap.Materials);
            }
            // Renderer-held first, so a keeper is one the avatar already uses.
            foreach (var renderer in renderers) foreach (var material in renderer.sharedMaterials) Add(material);
            foreach (var swap in swaps.Where(s => Rewritten(s.Clip, s.Binding))) foreach (var material in swap.Materials) Add(material);

            var replace = Duplicates.Of(candidates.OrderByDescending(held.Contains), Signature);
            if (replace.Count == 0) return 0;

            foreach (var renderer in renderers)
            {
                var materials = renderer.sharedMaterials;
                bool changed = false;
                for (int i = 0; i < materials.Length; i++)
                {
                    if (!materials[i] || !replace.TryGetValue(materials[i], out var keeper)) continue;
                    materials[i] = keeper;
                    changed = true;
                }
                if (changed) renderer.sharedMaterials = materials;
            }
            foreach (var swap in swaps.Where(s => s.Materials.Any(replace.ContainsKey) && Rewritten(s.Clip, s.Binding)))
            {
                var keys = AnimationUtility.GetObjectReferenceCurve(swap.Clip, swap.Binding);
                for (int i = 0; i < keys.Length; i++)
                    if (keys[i].value is Material material && material && replace.TryGetValue(material, out var keeper)) keys[i].value = keeper;
                AnimationUtility.SetObjectReferenceCurve(swap.Clip, swap.Binding, keys);
            }
            return replace.Keys.Count(m => !held.Contains(m));
        }

        private static IEnumerable<EditorCurveBinding> SwapBindings(AnimationClip clip) =>
            AnimationUtility.GetObjectReferenceCurveBindings(clip)
                .Where(b => SlotCurve.Is(b.propertyName));

        // On renderers a material.* curve animates, plus those their swap curves list.
        private static HashSet<Material> AnimatedMaterials(GameObject root, AnimationClip[] clips, Renderer[] renderers)
        {
            var animatedPaths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var clip in clips)
                foreach (var binding in AnimationUtility.GetCurveBindings(clip))
                    if (binding.propertyName != null && binding.propertyName.StartsWith("material.", StringComparison.OrdinalIgnoreCase))
                        animatedPaths.Add(binding.path ?? "");
            var excluded = new HashSet<Material>();
            if (animatedPaths.Count == 0) return excluded;

            foreach (var renderer in renderers)
                if (animatedPaths.Any(path => PathMatches(root, renderer, path)))
                    excluded.UnionWith(renderer.sharedMaterials.Where(m => m));
            foreach (var clip in clips)
                foreach (var binding in SwapBindings(clip))
                    if (renderers.Any(r => PathMatches(root, r, binding.path ?? "") && animatedPaths.Any(path => PathMatches(root, r, path))))
                        foreach (var key in AnimationUtility.GetObjectReferenceCurve(clip, binding))
                            if (key.value is Material material) excluded.Add(material);
            return excluded;
        }

        // Curve paths are relative to the playing animator, which may sit below the avatar root, so any renderer whose path ends with the curve path
        // counts. Empty: the animator's own object.
        private static bool PathMatches(GameObject root, Renderer renderer, string curvePath)
        {
            if (curvePath.Length == 0)
                return renderer.GetComponent<Animator>() != null || renderer.GetComponent<Animation>() != null;
            string path = AnimationUtility.CalculateTransformPath(renderer.transform, root.transform);
            return path == curvePath || path.EndsWith("/" + curvePath, StringComparison.Ordinal);
        }

        // Null when any part of the material cannot be compared exactly.
        internal static byte[] Signature(Material material)
        {
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream))
                {
                    var iterator = new SerializedObject(material).GetIterator();
                    bool enter = true;
                    while (iterator.Next(enter))
                    {
                        enter = true;
                        if (iterator.depth == 0 && Skipped.Contains(iterator.name)) { enter = false; continue; }
                        if (iterator.depth == 0 && iterator.name == "m_SavedProperties") { WriteSavedProperties(writer, iterator); enter = false; continue; }
                        if (iterator.depth == 0 && SortedStrings.Contains(iterator.name)) { WriteSortedStrings(writer, iterator); enter = false; continue; }
                        if (iterator.propertyType == SerializedPropertyType.Generic) continue;
                        writer.Write(iterator.propertyPath);
                        WriteLeaf(writer, iterator);
                    }
                    writer.Flush();
                    return stream.ToArray();
                }
            }
            catch (NotSupportedException) { return null; }
        }

        // Keyed and sorted by property name, so serialization order cannot differ.
        private static void WriteSavedProperties(BinaryWriter writer, SerializedProperty saved)
        {
            foreach (string kind in new[] { "m_TexEnvs", "m_Ints", "m_Floats", "m_Colors" })
            {
                var array = saved.FindPropertyRelative(kind);
                writer.Write(kind);
                if (array == null) continue;
                var entries = new List<(string Key, byte[] Value)>();
                for (int i = 0; i < array.arraySize; i++)
                {
                    var element = array.GetArrayElementAtIndex(i);
                    using (var stream = new MemoryStream())
                    using (var inner = new BinaryWriter(stream))
                    {
                        WriteTree(inner, element.FindPropertyRelative("second"));
                        inner.Flush();
                        entries.Add((element.FindPropertyRelative("first").stringValue, stream.ToArray()));
                    }
                }
                foreach (var entry in entries.OrderBy(e => e.Key, StringComparer.Ordinal))
                {
                    writer.Write(entry.Key); writer.Write(entry.Value.Length); writer.Write(entry.Value);
                }
            }
        }

        private static void WriteSortedStrings(BinaryWriter writer, SerializedProperty property)
        {
            writer.Write(property.name);
            var values = new List<string>();
            if (property.propertyType == SerializedPropertyType.String) values.Add(property.stringValue);
            else
                for (int i = 0; i < property.arraySize; i++)
                {
                    var element = property.GetArrayElementAtIndex(i);
                    values.Add(element.propertyType == SerializedPropertyType.String
                        ? element.stringValue
                        : element.FindPropertyRelative("first").stringValue + "=" + element.FindPropertyRelative("second").stringValue);
                }
            values.Sort(StringComparer.Ordinal);
            writer.Write(values.Count);
            foreach (string value in values) writer.Write(value ?? "");
        }

        private static void WriteTree(BinaryWriter writer, SerializedProperty property)
        {
            if (property.propertyType != SerializedPropertyType.Generic) { WriteLeaf(writer, property); return; }
            var iterator = property.Copy();
            var end = property.GetEndProperty();
            bool enter = true;
            while (iterator.Next(enter) && !SerializedProperty.EqualContents(iterator, end))
            {
                enter = true;
                if (iterator.propertyType == SerializedPropertyType.Generic) continue;
                writer.Write(iterator.name);
                WriteLeaf(writer, iterator);
            }
        }

        // Full precision; an unknown type makes the whole material ineligible.
        private static void WriteLeaf(BinaryWriter writer, SerializedProperty p)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: case SerializedPropertyType.LayerMask: case SerializedPropertyType.Enum:
                case SerializedPropertyType.ArraySize: case SerializedPropertyType.Character:
                    writer.Write(p.longValue); break;
                case SerializedPropertyType.Boolean: writer.Write(p.boolValue); break;
                case SerializedPropertyType.Float: writer.Write(p.doubleValue); break;
                case SerializedPropertyType.String: writer.Write(p.stringValue ?? ""); break;
                case SerializedPropertyType.Color:
                    var color = p.colorValue; writer.Write(color.r); writer.Write(color.g); writer.Write(color.b); writer.Write(color.a); break;
                case SerializedPropertyType.ObjectReference:
                    // Same object, not merely an equal one. Instance IDs are stable for the build.
                    writer.Write(p.objectReferenceValue ? p.objectReferenceValue.GetInstanceID() : 0); break;
                case SerializedPropertyType.Vector2: var v2 = p.vector2Value; writer.Write(v2.x); writer.Write(v2.y); break;
                case SerializedPropertyType.Vector3: var v3 = p.vector3Value; writer.Write(v3.x); writer.Write(v3.y); writer.Write(v3.z); break;
                case SerializedPropertyType.Vector4:
                    var v4 = p.vector4Value; writer.Write(v4.x); writer.Write(v4.y); writer.Write(v4.z); writer.Write(v4.w); break;
                case SerializedPropertyType.Rect:
                    var r = p.rectValue; writer.Write(r.x); writer.Write(r.y); writer.Write(r.width); writer.Write(r.height); break;
                default:
                    throw new NotSupportedException("Material property type " + p.propertyType + " cannot be compared exactly.");
            }
        }
    }
}
