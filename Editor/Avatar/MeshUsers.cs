using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // What can hold a mesh besides the renderers that draw it. Every tie keeps the mesh, unless a pass names it as harmless to its change.
    [Flags]
    internal enum Tie
    {
        None = 0,
        Cloth = 1,          // Builds its constraints from the vertices and triangles.
        Particles = 2,      // Emits from vertices, edges or triangles, or from one submesh by number.
        VertexStreams = 4,  // Extra vertex streams override the mesh's attributes vertex by vertex.
        MeshSwap = 8,       // The other meshes expect the same slots, bones and shapes.
        PropertyBlock = 16, // Can hold values per slot and switch on what the material stores as off.
        ReadWriteOff = 32,  // Vertices and triangles cannot be read; bind poses can.
    }

    internal static class MeshUsers
    {
        // Null for renderers other than skinned and MeshRenderer.
        internal static Mesh Of(Renderer renderer) =>
            renderer is SkinnedMeshRenderer skinned ? skinned.sharedMesh
            : renderer is MeshRenderer && renderer.GetComponent<MeshFilter>() is MeshFilter filter && filter ? filter.sharedMesh : null;

        internal static IEnumerable<IGrouping<Mesh, Renderer>> All(GameObject root) =>
            root.GetComponentsInChildren<Renderer>(true).Select(r => (Renderer: r, Mesh: Of(r))).Where(p => p.Mesh).GroupBy(p => p.Mesh, p => p.Renderer);

        // For all of its users; null when a copy may replace it.
        internal static string WhyKept(IGrouping<Mesh, Renderer> users, AvatarAnalysis avatar, Func<Mesh, bool> mayReplace, Tie harmless)
        {
            var mesh = users.Key;
            bool Held(Tie tie, Func<Renderer, bool> holds) => (harmless & tie) == 0 && users.Any(holds);
            // A MeshFilter without a MeshRenderer, also beside a skinned one, is no user: it would keep naming the old mesh.
            bool User(Component c) => c is Renderer renderer ? users.Contains(renderer) : c is MeshFilter && users.Contains(c.GetComponent<MeshRenderer>());
            if (users.Any(r => Exclusions.Excluded(r))) return "an excluded object uses it";
            if (avatar.SwappedMeshes.Contains(mesh)) return "an animation swaps it in";
            if (!mayReplace(mesh)) return "it is not one of this build's own assets";
            if (avatar.ReferencesTo(mesh).Any(c => c && !User(c))) return "another component uses it";
            if ((harmless & Tie.ReadWriteOff) == 0 && !mesh.isReadable) return "its Read/Write is off";
            if (Held(Tie.Cloth, Simulated)) return ByCloth;
            if (Held(Tie.Particles, r => Emits(r, avatar))) return ByParticles;
            if (Held(Tie.VertexStreams, r => r is MeshRenderer m && m.additionalVertexStreams)) return "a renderer adds vertex streams to it";
            if (Held(Tie.MeshSwap, r => avatar.IsAnimated(r, p => p == "m_Mesh") || r is MeshRenderer && avatar.IsAnimated(r.GetComponent<MeshFilter>(), p => p == "m_Mesh")))
                return "an animation changes which mesh its renderer draws";
            if (Held(Tie.PropertyBlock, TextureUsageScanner.HasPropertyBlock)) return "a renderer has a property block";
            return null;
        }

        private const string ByCloth = "Cloth simulates it", ByParticles = "a particle system emits from it";
        private static bool Simulated(Renderer renderer) => renderer.GetComponent<Cloth>();
        private static bool Emits(Renderer renderer, AvatarAnalysis avatar) => avatar.ReferencesTo(renderer).Any(c => c is ParticleSystem);

        // Cloth and particle systems work in the root bone's space. Null when neither uses it.
        internal static string WhyRootKept(Renderer renderer, AvatarAnalysis avatar) => Simulated(renderer) ? ByCloth : Emits(renderer, avatar) ? ByParticles : null;

        // Change a skinned renderer's mesh, bones or shape weights through this. A bound Animator captures the weights it finds when a renderer is
        // switched on, and a later commit of the controllers writes those back: hence off, change, on.
        internal static void Rebind(SkinnedMeshRenderer renderer, Action change)
        {
            bool enabled = renderer.enabled;
            renderer.enabled = false;
            try { change(); }
            finally
            {
                renderer.enabled = true;
                renderer.enabled = enabled;
            }
        }
    }
}
