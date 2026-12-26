using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Texture memory only the user can remove, as facts with sizes; changes nothing. Sizes: the built avatar's imported textures for the active
    // platform.
    internal static class CostHints
    {
        private static readonly MethodInfo StorageSize = typeof(UnityEditor.Editor).Assembly.GetType("UnityEditor.TextureUtil")?
            .GetMethod("GetStorageMemorySizeLong", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

        // Unity's internal method can change between versions; the public profiler size is the fallback.
        internal static long Bytes(Texture texture)
        {
            try { if (StorageSize != null) return System.Convert.ToInt64(StorageSize.Invoke(null, new object[] { texture })); }
            catch (System.Exception) { }
            return UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(texture);
        }

        // analysis: null when the avatar's animation is not known yet.
        internal static List<string> Collect(GameObject root, AvatarAnalysis analysis)
        {
            var hints = new List<string>();
            var materials = root.GetComponentsInChildren<Renderer>(true).Where(r => !Exclusions.Excluded(r))
                .SelectMany(r => analysis == null ? r.sharedMaterials : analysis.ShownMaterials(r)).Where(m => m).Distinct().ToList();
            // From the saved entries: a material with a missing shader declares no properties, but its textures still ship.
            IEnumerable<Texture> TexturesOf(Material m)
            {
                var found = new List<Texture>();
                using (var serialized = new SerializedObject(m))
                {
                    var saved = serialized.FindProperty("m_SavedProperties.m_TexEnvs");
                    for (int i = 0; saved != null && i < saved.arraySize; i++)
                        if (saved.GetArrayElementAtIndex(i).FindPropertyRelative("second.m_Texture").objectReferenceValue is Texture t && t) found.Add(t);
                }
                return found.Distinct();
            }

            // Missing shader: pink in game, yet its textures still ship.
            foreach (var material in materials.Where(m => !m.shader || m.shader.name == "Hidden/InternalErrorShader"))
            {
                var textures = TexturesOf(material).ToList();
                // StaleTextureCleaner clears these textures, so usually only the pink warning is left.
                hints.Add("Material " + material.name + " has no shader installed, so it renders pink in game" + (textures.Count == 0 ? "" : "; its " + OptimizationLog.Plural(textures.Count, "texture still takes", "textures still take") +
                    " " + EditorUtility.FormatBytes(textures.Sum(Bytes))) + ". Install its shader or remove the material.");
            }

            return hints;
        }
    }
}
