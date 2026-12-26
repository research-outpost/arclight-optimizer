using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Inferred from a distinctive lilToon property inventory, not certified from source. Needs no VRCFury API, package version, generated filename
    // hash or exact source match.
    internal sealed class SpsLilToonAdapter : ITextureSamplingAdapter
    {
        private const string Id = "sps-liltoon-inventory-v1";
        private readonly LilToonAdapter lilToon = new LilToonAdapter();

        // SPS also patches other shaders (Poiyomi has its own adapter), and Matching counts as "recognized" for passes that trust render state and
        // declared slots. SPS changes only vertex positions, so the shader's sampling model still holds.
        public bool Matches(Material material) => material.shader && IsSps(material.shader) && HasLilToonInventory(material);

        internal static bool IsSps(Shader shader) => shader.name.StartsWith("Hidden/SPSPatched/", StringComparison.Ordinal) ||
            shader.name.StartsWith("Hidden/Locked/SPSPatched/", StringComparison.Ordinal);

        internal static bool HasLilToonInventory(Material material)
        {
            foreach (string property in new[] { "_lilToonVersion", "_MainTex", "_MainTex_ScrollRotate",
                "_UseMain2ndTex", "_Main2ndTex_UVMode", "_EmissionMap_UVMode", "_RimShadeMask", "_ShiftBackfaceUV" })
                if (!material.HasProperty(property)) return false;
            return true;
        }

        // SPS renames the copy, so only properties tell a custom shader: one that no lilToon shader, lilSSAO or SPS declares. ltspass_proponly
        // declares all of lilToon's but the first transparent pass's, which lts_trans_o has (every release from 1.8.0 to 2.4.1).
        private static string CustomProperty(Shader shader, Shader basis)
        {
            var all = AssetDatabase.LoadAssetAtPath<Shader>(LilToonSourceGuard.Root + "/Shader/ltspass_proponly.shader");
            return Enumerable.Range(0, shader.GetPropertyCount()).Select(shader.GetPropertyName).FirstOrDefault(name =>
                !name.StartsWith("_SPS_", StringComparison.Ordinal) && !name.StartsWith("_SSAO", StringComparison.Ordinal) &&
                basis.FindPropertyIndex(name) < 0 && (!all || all.FindPropertyIndex(name) < 0));
        }

        public SamplingDescription Describe(Material material, string property)
        {
            if (property.StartsWith("_SPS_", StringComparison.Ordinal))
            {
                var baked = ShaderAdapterRegistry.Unsupported(Id,
                    "SPS internal deformation/baked data is not an ordinary mesh-UV colour texture; original retained.");
                // The bake is read by vertex index and only moves vertices: no tiling/offset reaches it.
                baked.ReadsNoOtherTransform = true;
                return baked;
            }
            if (!HasLilToonInventory(material))
                return ShaderAdapterRegistry.Unsupported(Id,
                    "SPS shader does not expose the expected lilToon property inventory. Its underlying shader sampling is not supported.");
            // Conservative superset: alpha coverage includes main and outline transforms even when the variant has no outline pass.
            var basis = AssetDatabase.LoadAssetAtPath<Shader>(LilToonSourceGuard.Root + "/Shader/lts_trans_o.shader");
            if (!basis)
                return ShaderAdapterRegistry.Unsupported(Id, "A lilToon installation is required for the SPS lilToon sampling model.");
            string custom = ShaderAdapterRegistry.PinnedSourceFailure("sps-liltoon " + material.shader.GetInstanceID(), "", () => CustomProperty(material.shader, basis) ?? "",
                "A custom lilToon shader patched for SPS: its own code can read textures in other places; original retained.");
            if (custom != null) return ShaderAdapterRegistry.Unsupported(Id, custom);
            var result = lilToon.DescribeWithSourceShader(material, property, basis);
            result.AdapterId = Id + "/" + result.AdapterId;
            if (result.Supported)
                result.Reason = "SPS lilToon property inventory recognized; assumes standard lilToon static UV conventions. " +
                    result.Reason;
            return result;
        }
    }
}