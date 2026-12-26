using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    internal static class RendererSettings
    {
        internal static bool SamplesProbes(Renderer r) => r.lightProbeUsage != LightProbeUsage.Off || r.reflectionProbeUsage != ReflectionProbeUsage.Off;

        // Reads now, returns the write to another renderer: the first may be destroyed in between.
        internal static Action<Renderer> Read(Renderer r)
        {
            var settings = (r.sharedMaterials, r.shadowCastingMode, r.receiveShadows, r.lightProbeUsage, r.reflectionProbeUsage, r.probeAnchor,
                r.lightProbeProxyVolumeOverride, r.motionVectorGenerationMode, r.allowOcclusionWhenDynamic, r.renderingLayerMask, r.sortingLayerID,
                r.sortingOrder, r.rendererPriority);
            return to => (to.sharedMaterials, to.shadowCastingMode, to.receiveShadows, to.lightProbeUsage, to.reflectionProbeUsage, to.probeAnchor,
                to.lightProbeProxyVolumeOverride, to.motionVectorGenerationMode, to.allowOcclusionWhenDynamic, to.renderingLayerMask, to.sortingLayerID,
                to.sortingOrder, to.rendererPriority) = settings;
        }

        // Must be equal before one renderer can draw for two; Name: as in the report. Motion vectors are left to the caller: a skinned renderer has a
        // second setting for them.
        internal static (string Name, string Value)[] Compared(Renderer r)
        {
            string Id(UnityEngine.Object o) => (o ? o.GetInstanceID() : 0).ToString();
            return new[]
            {
                ("layer", r.gameObject.layer.ToString()), ("tag", r.gameObject.tag),
                ("shadow casting", r.shadowCastingMode.ToString()), ("receive shadows setting", r.receiveShadows.ToString()),
                ("light probe setting", r.lightProbeUsage.ToString()), ("reflection probe setting", r.reflectionProbeUsage.ToString()),
                ("probe anchor", Id(r.probeAnchor)), ("light probe proxy volume", Id(r.lightProbeProxyVolumeOverride)),
                ("dynamic occlusion setting", r.allowOcclusionWhenDynamic.ToString()), ("rendering layer mask", r.renderingLayerMask.ToString()),
                ("sorting", r.sortingLayerID + "/" + r.sortingOrder + "/" + r.rendererPriority),
            };
        }
    }
}
