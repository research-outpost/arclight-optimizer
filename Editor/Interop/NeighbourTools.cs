using nadena.dev.ndmf.fluent;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Arclight's order against NDMF plugins that change meshes, materials or textures in the same phase, by QualifiedName; one not installed changes
    // nothing. NDMF stops every build when all plugins' rules form a loop: read a plugin's own rules before adding it here.
    internal static class NeighbourTools
    {
        // They read what Arclight changes. An atlas or baked layer made from a cut-out texture shows the wrong part, a shrunk texture mixes in texels
        // Arclight cleared, and a simplifier takes a merged mesh for the one it was put on.
        private static readonly string[] Before =
        {
            "net.rs64.tex-trans-tool", // TexTransTool
            "dev.limitex.avatar-compressor.texture", // Avatar Compressor
            "dev.avatartuner.build-texture-application", // AvatarTuner: puts whole textures on the materials.
            "com.github.kurotu.vrc-quest-tools", // VRCQuestTools
            "jp.lilxyzw.ndmfmeshsimplifier.NDMF.NDMFPlugin", // lilNDMFMeshSimplifier
            "Meshia.MeshSimplification.Ndmf.Editor.NdmfPlugin", // Meshia Mesh Simplification
            "com.aoyon.overall-ndmf-mesh-simplifier", // Overall NDMF Mesh Simplifier
            "MantisLODEditor.ndmf",
            "com.ryan6vrc.mesh-optimizer", // Mesh Optimizer: also compares textures and UVs.
            "com.kie.kie-mergeable-toggle", // Mergeable Toggle: finds its blend shapes and slots by name and number.
            "jp.lilxyzw.lilycalinventory", // lilycalInventory: copies and cleans the materials.
        };

        // Renames shaders, objects and shapes, by which Arclight knows what it may change.
        private const string After = "dev.avatar-tools.build-obfuscator"; // Avatar Build Obfuscator

        internal static Sequence Order(Sequence arclight)
        {
            foreach (string tool in Before) arclight.AfterPlugin(tool);
            return arclight.BeforePlugin(After);
        }
    }
}
