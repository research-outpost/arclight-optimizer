using nadena.dev.ndmf;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer
{
    // Opt-in cap for build copies of the avatar's textures. Values are the pixel cap itself: the inspector's dropdown and the importer's
    // maxTextureSize are the same number. Off keeps every authored size.
    public enum TextureSizeCap
    {
        Off = 0,
        Size1024 = 1024,
        Size2048 = 2048,
        Size4096 = 4096
    }

    // Values are the pixel cap itself: the inspector's dropdown and the importer's maxTextureSize are the same number.
    public enum MenuIconCap
    {
        Off = 0,
        Size64 = 64,
        Size128 = 128,
        Size256 = 256
    }

    // How far Compact Textures may change a texel, in levels of 255 from Unity's import. Standard has no such limit: it goes by distance from the
    // source image.
    public enum CompactStrength
    {
        Standard = 0,
        Gentle = 1
    }

    // What the states of the FX animator do with what they leave out. The names are what the panel shows.
    public enum WriteDefaults
    {
        LeaveAsIs = 0,
        AllOn = 1,
        AllOff = 2
    }

    // One per avatar root. Class name and script GUID stay from the texture-only releases so existing avatars keep their component.
    [DisallowMultipleComponent]
    [AddComponentMenu("Arclight/Arclight Optimizer")]
    public sealed class AvatarTextureOptimizer : MonoBehaviour, INDMFEditorOnly
    {
        // Always on. Not serialized, so values saved by earlier versions (when they were toggles) are ignored; only tests switch them off, on the
        // object they build directly.
        [System.NonSerialized] public bool optimizeTextures = true;
        [System.NonSerialized] public bool mergeDuplicates = true;
        [System.NonSerialized] public bool optimizeMeshes = true;
        [System.NonSerialized] public bool optimizeAudio = true;
        [System.NonSerialized] public bool optimizeAnimations = true;
        // Imported Unity dimensions after active-platform sizing. Rectangles use their longer side.
        public static int GetPaddingPixels(int width, int height)
        {
            if (width <= 0) throw new System.ArgumentOutOfRangeException(nameof(width), "Texture dimensions must be positive.");
            if (height <= 0) throw new System.ArgumentOutOfRangeException(nameof(height), "Texture dimensions must be positive.");
            int resolution = System.Math.Max(width, height);
            if (resolution <= 128) return 4;
            if (resolution <= 512) return 8;
            if (resolution <= 1024) return 16;
            if (resolution <= 2048) return 24;
            return 32;
        }
        public const string OutputFolder = "Assets/Arclight/Optimizer/Cache";
        [Tooltip("Also optimizes textures on shaders Arclight does not know, by guessing how they are placed on the mesh. Cost: a wrong guess can show seams or missing parts, so look at the avatar before uploading. Shaders Arclight knows are never affected.")]
        public bool allowUnsupportedShaders;
        [Tooltip("Keeps your avatar's face moving in MMD dance worlds. For that, Arclight leaves the face shapes on the Body mesh and the first three FX layers alone. Turn it off to let Arclight optimize both. Cost of turning it off: the face no longer moves in MMD worlds, and some toggles may stop working there.")]
        public bool keepMmdShapes = true;
        [Tooltip("Keeps contact receivers and PhysBone parameters that nothing on the avatar uses. Those of common haptics and shock apps always stay. Turn it on if another app reads them over OSC; while it is off, that app gets nothing from them. Cost: a few more components on the avatar.")]
        public bool keepOscParameters;
        [Tooltip("For toggles that stick or snap back, often from mixed Write Defaults. Either choice evens out the FX animator: what a toggle leaves out goes back to how the avatar starts. If that would break something, it changes nothing and the report says why. If unsure, take All On. Cost: values meant to stay go back too; the report names the layers. With All Off, the face may not move in MMD dance worlds. Does nothing if VRCFury builds the avatar.")]
        public WriteDefaults writeDefaults;
        [Tooltip("Gives all skinned meshes one shared bounding box, so nothing vanishes up close and more meshes can merge. Cost: meshes just outside your view may still be drawn, and where see-through meshes overlap, a different one may be in front. The box can be larger than before, which can lower the performance rank. Excluded meshes, meshes with Cloth or with particles coming from them, and meshes on stretching, scaled or constrained bones keep their own box.")]
        public bool unifiedBounds;
        [Tooltip("Objects Arclight leaves alone, with everything under them. Nothing on them is changed or removed: no mesh, material, texture, bone, PhysBone, contact, particle or audio. Use it if Arclight ever gets an object wrong.")]
        public System.Collections.Generic.List<Transform> exclude = new System.Collections.Generic.List<Transform>();
        [Tooltip("PC only. Often the largest saving if your textures are large, in download and texture memory. Makes larger textures this size in the build. Cost: they look softer when displayed large. Off keeps every texture at its full size.")]
        public TextureSizeCap textureSizeCap;
        [Tooltip("Texture Size Cap and Shrink Smooth Textures leave these textures at their full size. Use it for a texture that looks too soft. Every other optimization still applies to it.")]
        public System.Collections.Generic.List<Texture2D> textureSizeCapExclude = new System.Collections.Generic.List<Texture2D>();
        [Tooltip("Makes larger icons of the expression menu this size in the build. VRChat draws them small, so it usually looks the same. Cost: they look slightly softer when the menu is displayed large. Off keeps every icon at its full size.")]
        public MenuIconCap menuIconCap;
        [Tooltip("PC only. Stores colour textures without transparency in half the space, when they are set to High Quality (BC7). Cost: very smooth gradients can show bands, so look closely before uploading. Normal maps and textures whose transparency is used are never changed.")]
        public bool narrowOpaqueTextures;
        [Tooltip("Narrow Opaque Textures leaves these textures in High Quality (BC7). Use it for a texture whose gradients show bands.")]
        public System.Collections.Generic.List<Texture2D> narrowOpaqueExclude = new System.Collections.Generic.List<Texture2D>();
        [Tooltip("PC only. Saves mostly texture memory (VRAM). Halves textures that look the same at half the size, like soft masks, and does it again while they still do (down to 128 px). Cost: up close, colours can be very slightly off. Normal maps are never changed.")]
        public bool shrinkSmoothTextures;
        [Tooltip("PC only, for lilToon, lilSSAO and Standard. Saves texture memory (VRAM); the download changes little. Moves the used parts of half-empty textures closer together, so those textures take at least a fifth less memory. Cost: seams can show faintly from a distance, and small masks are compressed again.")]
        public bool repackTextures;
        [Tooltip("PC only. Try this before Texture Size Cap. Makes textures download smaller by reusing parts that look almost the same. Their size in pixels and their texture memory stay the same. Cost: small colour changes, in a few spots clearly more. Check skin and hands close up before uploading. Normal maps are never changed.")]
        public bool compactTextures;
        [Tooltip("Standard saves the most, at the cost named above. Gentle keeps a bit more than half of that saving, and no colour in any texture shifts by more than 1 level of 255. One exception: a shadow cast by see-through parts can get a small patch that is slightly darker.")]
        public CompactStrength compactStrength;
        [Tooltip("PC only, for lilToon cutout and transparent materials. Removes triangles whose texture is fully transparent. Cost: faint edges they showed from a distance, and shadows they cast, go too.")]
        public bool removeTransparentTriangles;
        [Tooltip("PC only. Rounds the numbers in your meshes to steps too small to see, so they download smaller. Cost: tiny shifts. In our tests no point moved more than about 0.003 mm, or 0.04 mm in a pose.")]
        public bool trimMeshPrecision;
        [Tooltip("Makes dances, long AFK animations and the like download smaller, by removing keys the movement passes through anyway. Cost: a joint can turn by up to about 0.1 degrees, and planted feet can shift by a millimetre or two. Fingers and faces are never changed.")]
        public bool thinDances;
        [Tooltip("Compresses uncompressed audio in the build to roughly a fifth of its size; short clips shrink less. Cost: some sound quality, which you set with Audio Quality.")]
        public bool compressAudio;
        [Range(0f, 1f)]
        [Tooltip("0 is the smallest, 1 sounds the best. 0.7 is a good balance; at 1 most clips sound like the original.")]
        public float audioQuality = 0.7f;

        // Unity draws a component's enabled checkbox only when it has one of these messages.
        private void Start() { }
    }
}
