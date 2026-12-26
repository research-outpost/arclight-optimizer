# Arclight Optimizer

Makes VRChat avatars smaller and lighter when they are built. Your original files are never changed.

## Install

1. [Add Arclight to VCC or ALCOM](https://research-outpost.github.io/arclight-optimizer-vpm/).
2. Open your avatar project there and add **Arclight Optimizer**.

Needs Unity 2022.3 or 6 and VRChat SDK 3.10.6 or newer.

## Use

Add **Arclight Optimizer** to your avatar's root object, then build or upload as usual.

**Open last report** on the component shows what was saved and what was kept.

## What it does

- Clears and crops the parts of textures nobody sees, and stores textures in smaller formats.
- Removes objects, bones, triangles, blend shapes and parameters that nothing uses.
- Merges meshes, materials, toggles and duplicate files.
- Pauses PhysBones on hidden clothes.

## Options

By default, the avatar looks and sounds the same, apart from single pixels and tiny shifts in colour. These options save more, at a cost:

| Option | Saves | Cost |
| --- | --- | --- |
| Texture Size Cap* | Download, texture memory | Softer textures |
| Shrink Smooth Textures* | Texture memory | Colours can be slightly off up close |
| Compact Textures* | Download | Small colour changes, in a few spots clearly more. **Gentle** is almost exact and saves a bit over half as much |
| Narrow Opaque Textures* | Download, texture memory | Smooth gradients can show bands |
| Repack Textures* | Texture memory | Seams can show faintly from a distance |
| Trim Mesh Precision* | Download | Points move by up to 0.04 mm |
| Remove Transparent Triangles* | Triangles | Faint edges and some shadows go |
| Thin Dances | Download | Feet can shift by a millimetre or two |
| Compress Audio | Download | Some sound quality |
| Menu Icon Cap | Download | Softer menu icons |
| Unified Bounds | Meshes | Overlapping see-through parts can change order; the performance rank can drop |

\* PC only

Other settings:

- **MMD Support** (on): keeps the face moving in MMD dance worlds. Without it, the face stays still there.
- **Write Defaults**: repairs toggles that stick or snap back. Values meant to stay go back too. Does nothing if VRCFury builds the avatar.
- **Keep Parameters for OSC Apps**: keeps parameters that only an app outside VRChat reads.
- **Unsupported Shaders**: also optimizes textures on unknown shaders. A wrong guess can show seams.
- **Exclude Objects**: leaves these objects alone.

## Tools

Under **Tools → Arclight**:

- **Analyzer** finds setup mistakes. It changes your project only when you press a fix.
- **Proof** compares pictures of your avatar with and without Arclight.

## Supported shaders

- lilToon 1.8–1.10 and 2.x
- Poiyomi 9.x–11.x and Poiyomi Toon 8.1
- VRChat mobile shaders, Unity Standard and Unlit/Texture
- Sunao 1.6, ORL Toon 7.3 or newer, NonToon 0.1.3 and 0.3.0
- Mochie Standard 2.13 and 2.14, Mochie Uber 1.35
- UnlitWF 2.14 and 2.15, Silent's Filamented, Unity Toon Shader 0.16 (Unity 6)

Textures on other shaders stay as they are, unless you turn on Texture Size Cap or Compact Textures.

## Good to know

- Works with Modular Avatar, VRCFury and d4rk Avatar Optimizer. Does not work with Avatar Optimizer (AAO).
- Quest builds are not tested on a device.
- Merged clothes are lit as one, and props you drop in the world are lit like the avatar. **Exclude Objects** changes that.

## License

[MIT](LICENSE.md)
