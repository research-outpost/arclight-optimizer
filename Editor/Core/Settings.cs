using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // The component's settings after the whole-build checks (switched on, PC only). Read once: the texture pass removes the component; the late stage
    // gets them through Hand and Take. A new setting: a field on the component, a field and a line in Of here, and the pass's On.
    [Serializable]
    internal sealed class Settings
    {
        // Component present, switched on, and this build may act on it; otherwise everything else is off too.
        public bool Enabled;
        // Always on for users; tests switch them off on the component.
        public bool Textures, MergeDuplicates, Meshes, Audio, Animations;
        public bool KeepMmdShapes, KeepOscParameters, UnifiedBounds, CompressAudio, AllowUnsupportedShaders, ThinDances;
        public WriteDefaults WriteDefaults;
        public float AudioQuality;
        // Longest side in pixels; 0 keeps every authored size.
        public int MenuIconCap;
        // PC only: the cap is a new route and Android device testing is unavailable; the others were only proven on PC.
        public int TextureSizeCap;
        public bool RemoveTransparentTriangles, RepackTextures, ShrinkTextures, CompactTextures, TrimMeshPrecision, NarrowOpaqueTextures;
        public int CompactWithin; // Levels of 255 Compact Textures may move a texel; 0: no such limit (see CompactStrength).
        // Another optimizer rewrites the meshes after NDMF: passes that need the final ones wait for the late stage.
        public bool MergedLater;
        // Textures the size cap and shrinker leave at authored size. Names the avatar's own; Follow adds a copy that takes one's place.
        [NonSerialized] public HashSet<Texture> KeepSize = new HashSet<Texture>();

        internal static Settings Of(AvatarTextureOptimizer component, bool mergedLater)
        {
            if (!component || !component.enabled) return new Settings();
            bool pc = GeneratedTargetValidator.IsStandalone, meshes = component.optimizeMeshes;
            return new Settings
            {
                Enabled = true, MergedLater = mergedLater,
                Textures = component.optimizeTextures, MergeDuplicates = component.mergeDuplicates, Meshes = meshes, Audio = component.optimizeAudio, Animations = component.optimizeAnimations,
                KeepMmdShapes = component.keepMmdShapes, KeepOscParameters = component.keepOscParameters, UnifiedBounds = component.unifiedBounds, AllowUnsupportedShaders = component.allowUnsupportedShaders,
                WriteDefaults = component.writeDefaults,
                CompressAudio = component.optimizeAudio && component.compressAudio, AudioQuality = component.audioQuality,
                ThinDances = component.optimizeAnimations && component.thinDances,
                MenuIconCap = (int)component.menuIconCap,
                TextureSizeCap = pc ? (int)component.textureSizeCap : 0,
                RemoveTransparentTriangles = pc && meshes && component.removeTransparentTriangles,
                RepackTextures = pc && meshes && component.repackTextures,
                TrimMeshPrecision = pc && meshes && component.trimMeshPrecision,
                ShrinkTextures = pc && component.shrinkSmoothTextures,
                CompactTextures = pc && component.compactTextures, CompactWithin = (int)component.compactStrength,
                NarrowOpaqueTextures = pc && component.narrowOpaqueTextures,
                KeepSize = new HashSet<Texture>(component.textureSizeCapExclude.Where(t => t)),
            };
        }

        // Chosen PC-only options, for a build that is not PC; null: nothing to say.
        internal static string SkippedOffPc(AvatarTextureOptimizer config)
        {
            var chosen = new[] { (config.textureSizeCap != 0, "Texture Size Cap"), (config.narrowOpaqueTextures, "Narrow Opaque Textures"), (config.shrinkSmoothTextures, "Shrink Smooth Textures"),
                (config.repackTextures, "Repack Textures"), (config.compactTextures, "Compact Textures"), (config.trimMeshPrecision, "Trim Mesh Precision"), (config.removeTransparentTriangles, "Remove Transparent Triangles") }
                .Where(o => o.Item1).Select(o => o.Item2).ToList();
            return chosen.Count == 0 ? null : "Skipped, because this is not a PC build: " + string.Join(", ", chosen) + ".";
        }

        // A texture that takes a listed one's place is listed too.
        internal void Follow(Texture original, Texture copy)
        {
            if (KeepSize.Contains(original)) KeepSize.Add(copy);
            ChannelFormats.ListAlso(original, copy);
        }

        // ---- From the NDMF build to the late stage, an SDK hook that runs after it ----

        // One avatar builds at a time. A domain reload wipes statics, so SessionState also keeps the settings, with the avatar's scene path (an
        // instance ID does not survive one). Without KeepSize: nothing after NDMF reads it.
        private const string Key = "Arclight.Optimizer.LateSettings";
        private static (int Avatar, Settings Settings) handed;

        // Late stage has meshes to clean, once the other optimizer has rewritten them.
        internal bool LateMeshes => Meshes && MergedLater;

        // Every build first forgets what an aborted one left behind.
        internal static void Forget() { handed = default; SessionState.EraseString(Key); }

        internal void Hand(GameObject avatar)
        {
            handed = (avatar.GetInstanceID(), this);
            SessionState.SetString(Key, JsonUtility.ToJson(this) + "\n" + ScenePath(avatar));
        }

        // This avatar's build settings, once; null when Arclight did not run on it.
        internal static Settings Take(GameObject avatar)
        {
            var settings = handed.Avatar == avatar.GetInstanceID() ? handed.Settings : null;
            var kept = SessionState.GetString(Key, "").Split(new[] { '\n' }, 2);
            if (settings == null && kept.Length == 2 && kept[1].Length > 0 && kept[1] == ScenePath(avatar)) settings = JsonUtility.FromJson<Settings>(kept[0]);
            if (settings != null) Forget();
            return settings;
        }

        // Unique among the avatars of the open scene and unchanged by a domain reload.
        internal static string ScenePath(GameObject avatar)
        {
            string path = avatar.name;
            for (var t = avatar.transform.parent; t; t = t.parent) path = t.name + "/" + path;
            return path;
        }
    }
}
