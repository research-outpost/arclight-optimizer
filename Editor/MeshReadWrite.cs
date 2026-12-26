using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Meshes this build made are created readable, so the upload would keep a second, CPU-side copy that nothing on an avatar reads (skinning, blend
    // shapes and drawing use the GPU copy). Read/Write goes off after every NDMF optimizer, on upload builds only, and never when d4rk Avatar
    // Optimizer may run afterwards: reading vertices, normals, UVs or indices fails on a non-readable mesh (an upload failed this way on 1.1.13), but
    // only while the editor updates its player loop, where the SDK's build button can put the build: a manual bake or test never shows it.
    // Left readable: source assets (never edited), meshes Cloth simulates or a particle system emits from or draws (CPU copy read at runtime),
    // anything under Arclight Exclude, and what Unity would round. With the flag off, Vertex Compression (on by default) stores UVs as half floats, a
    // texel off on a 4096 texture, and those of plain meshes with normals and tangents. Measured in bundles of Unity 6000.0:
    // - a mesh a MeshRenderer draws, also a hidden one, beyond the dynamic batching size limit (289 vertices exact, 324 rounded);
    // - a mesh without blend shapes on a skinned renderer, with or without bone weights (UVs only). With blend shapes it stays exact.
    internal static class MeshReadWrite
    {
        internal static Pass Step(GameObject root, ICollection<Mesh> sourceMeshes) => new Direct(nameof(MeshReadWrite), e =>
        {
            int unreadable = Run(root, sourceMeshes);
            if (unreadable > 0) e.Note("Turned off Read/Write on " + OptimizationLog.Plural(unreadable, "mesh", "meshes") + " this build made, so the avatar does not keep a second copy of " + (unreadable == 1 ? "it" : "them") + " in memory.");
            return false;
        }, Needs.Nothing, s => s.Enabled && sourceMeshes != null); // Null: Record failed, so any mesh could be the scene's own.

        // Meshes at build start that are not asset files: scene-stored (ProBuilder, scene tools), shared by the build clone with the user's scene.
        // Source objects: never change their flag.
        internal static HashSet<Mesh> Record(GameObject root) => new HashSet<Mesh>(
            root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Select(r => r.sharedMesh)
                .Concat(root.GetComponentsInChildren<MeshFilter>(true).Select(f => f.sharedMesh))
                .Where(m => m && AssetDatabase.GetAssetPath(m).Length == 0));

        // afterD4rk: called from the post-d4rk hook on d4rk's final meshes; only meshes eligible accepts (build-owned) are touched.
        internal static int Run(GameObject root, ICollection<Mesh> sourceMeshes = null, bool afterD4rk = false, System.Func<Mesh, bool> eligible = null)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return 0;
            if (!afterD4rk && RivalState.Of(root).StructureChanges) return 0; // The later merge reads these meshes.
            var kept = new HashSet<Mesh>();
            var particleRenderers = new HashSet<Renderer>();
            foreach (var system in root.GetComponentsInChildren<ParticleSystem>(true))
            {
                var shape = system.shape;
                if (shape.mesh) kept.Add(shape.mesh);
                if (shape.meshRenderer) particleRenderers.Add(shape.meshRenderer);
                if (shape.skinnedMeshRenderer) particleRenderers.Add(shape.skinnedMeshRenderer);
                var renderer = system.GetComponent<ParticleSystemRenderer>();
                if (renderer)
                {
                    var meshes = new Mesh[renderer.meshCount];
                    renderer.GetMeshes(meshes);
                    kept.UnionWith(meshes.Where(m => m));
                }
            }
            var renderers = root.GetComponentsInChildren<Renderer>(true);
            // A mesh any protected user holds stays readable for every user.
            kept.UnionWith(renderers.Where(r => particleRenderers.Contains(r) || r.GetComponent<Cloth>() || Exclusions.Excluded(r)).Select(MeshUsers.Of).Where(m => m));
            // A MeshCollider can cook its mesh at runtime (negative scale, non-default cooking options), which needs it readable.
            kept.UnionWith(root.GetComponentsInChildren<MeshCollider>(true).Select(c => c.sharedMesh).Where(m => m));
            // Unity would store these with fewer bits (see above); a skinned user does not spare a mesh also drawn plain.
            kept.UnionWith(renderers.Where(r => r is MeshRenderer).Select(MeshUsers.Of).Where(m => m));
            kept.UnionWith(renderers.OfType<SkinnedMeshRenderer>().Select(MeshUsers.Of).Where(m => m && m.blendShapeCount == 0));
            int count = 0;
            foreach (var mesh in renderers.Select(MeshUsers.Of).Where(m => m).Distinct())
            {
                if (!mesh.isReadable || !(eligible != null ? eligible(mesh) : BuildOwned(mesh)) || kept.Contains(mesh) || sourceMeshes != null && sourceMeshes.Contains(mesh)) continue;
                using (var serialized = new SerializedObject(mesh))
                {
                    var readable = serialized.FindProperty("m_IsReadable");
                    if (readable == null) continue;
                    readable.boolValue = false;
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                }
                count++;
            }
            return count;
        }

        // In memory, in NDMF's generated assets, or in a late optimizer's container.
        private static bool BuildOwned(Mesh mesh) => BuildOwnership.IsBuildOwned(mesh);
    }
}
