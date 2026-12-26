using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Rendering;
using UnityEngine;
using VRC.SDKBase.Editor.BuildPipeline;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Unity leaves out shader_feature variants no material uses, except the ones with those keywords off: compiled into every bundle, also when each
    // material of the shader has the keywords on. Nothing on an avatar can switch a material's keyword off in VRChat, so no renderer ever asks for
    // them.
    // A variant goes only when, for every material of the shader, the same variant with that material's keywords on stays: whatever light, fog,
    // shadow, stereo or global keywords the world adds, that one matches the request in every keyword the dropped one does, and in one more.
    internal sealed class UnusedVariants : IPreprocessShaders, IVRCSDKPostprocessAvatarCallback
    {
        // Set only from the late stage of an avatar Arclight built until its bundle is there. The SDK does that in one go, so what an aborted build
        // leaves behind is gone at the editor's next tick, before anything else can be built.
        private static string avatar;
        private static readonly HashSet<string> Prefabs = new HashSet<string>();
        private static Dictionary<Shader, List<HashSet<string>>> used;
        private static int dropped, seen;

        internal static void Begin(string name)
        {
            End();
            avatar = name.Replace("(Clone)", "");
            EditorApplication.delayCall += End;
        }

        internal static void End()
        {
            EditorApplication.delayCall -= End;
            if (dropped > 0) Debug.Log("Arclight Optimizer: left out " + dropped + " of " + seen + " compiled shader versions that " + avatar + " never uses.");
            avatar = null; used = null; dropped = seen = 0;
            Prefabs.Clear();
        }

        // The SDK saves the finished avatar as a prefab and bundles that: its materials are the final ones, after every other tool.
        private sealed class Saved : AssetPostprocessor
        {
            private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
            {
                if (avatar != null) Prefabs.UnionWith(imported.Where(p => p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)));
            }
        }

        // After every other tool's own filter: a variant that has to stay for a dropped one must not go afterwards. VRCFury's, which is last,
        // only drops repeats of the same keywords.
        public int callbackOrder => int.MaxValue - 1;

        public void OnPostprocessAvatar() => End();

        public void OnProcessShader(Shader shader, ShaderSnippetData snippet, IList<ShaderCompilerData> data)
        {
            if (avatar == null) return;
            seen += data.Count;
            if (Prefabs.Count == 0 || data.Count < 2) return;
            try
            {
                used ??= Materials(Prefabs.Select(AssetDatabase.LoadMainAssetAtPath).Where(p => p).ToArray());
                if (!used.TryGetValue(shader, out var materials)) return;
                var unused = Unused(data, materials);
                for (int i = unused.Count - 1; i >= 0; i--) data.RemoveAt(unused[i]);
                dropped += unused.Count;
            }
            catch (Exception e) { Debug.LogException(e); used = new Dictionary<Shader, List<HashSet<string>>>(); } // Everything stays.
        }

        // The keywords each material switches on, per shader. A shader that another borrows passes from (UsePass, Fallback) is left out: it also
        // draws for that shader's materials.
        internal static Dictionary<Shader, List<HashSet<string>>> Materials(Object[] roots)
        {
            var all = EditorUtility.CollectDependencies(roots);
            var result = all.OfType<Material>().Where(m => m.shader).GroupBy(m => m.shader).ToDictionary(g => g.Key, g => g.Select(Keywords).ToList());
            foreach (var shader in all.OfType<Shader>())
                foreach (var other in EditorUtility.CollectDependencies(new Object[] { shader }).OfType<Shader>())
                    if (other != shader) result.Remove(other);
            return result;
        }

        // Without those Unity itself switches while it draws: light, shadows, lightmaps, fog, stereo, instancing. Their type does not tell: Unity's
        // own list also has the Standard shader's names, which lilToon and others use for material keywords.
        private static HashSet<string> Keywords(Material material) =>
            new HashSet<string>(material.enabledKeywords.Select(k => k.name).Where(k => !Engine.IsMatch(k)));

        private static readonly Regex Engine = new Regex("^(DIRECTIONAL|POINT|SPOT)(_COOKIE)?$|^(SHADOWS|LIGHTMAP|DYNAMICLIGHTMAP|DIRLIGHTMAP|LIGHTPROBE|VERTEXLIGHT|FOG|UNITY|STEREO|LOD_FADE|SOFTPARTICLES|EDITOR)_|INSTANCING_ON$");

        private static List<int> Unused(IList<ShaderCompilerData> data, List<HashSet<string>> materials)
        {
            var variants = data.Select(d => new HashSet<string>(d.shaderKeywordSet.GetShaderKeywords().Select(k => k.name))).ToList();
            // A keyword this stage of the pass has no variant for makes no difference to it.
            var known = new HashSet<string>(variants.SelectMany(v => v));
            var needs = materials.Select(m => m.Where(known.Contains).ToList()).ToList();
            (ShaderCompilerData, string) Key(int i, IEnumerable<string> keywords)
            {
                var settings = data[i];
                settings.shaderKeywordSet = default;
                return (settings, string.Join(" ", keywords.OrderBy(k => k, StringComparer.Ordinal)));
            }
            var there = new HashSet<(ShaderCompilerData, string)>(variants.Select((v, i) => Key(i, v)));
            return Enumerable.Range(0, data.Count).Where(i => needs.All(on => !on.All(variants[i].Contains) && there.Contains(Key(i, variants[i].Union(on))))).ToList();
        }
    }
}
