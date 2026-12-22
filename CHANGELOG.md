# Changelog

What changed in each version, in plain words. Commits have the technical detail.

## 1.9.1 (2026-12-22)
- Compact Textures makes downloads clearly smaller than before. Fine patterns can shift a little more, so check skin and fabric up close again.
- Trim Mesh Precision also covers bone weights and vertex colours, so meshes download smaller.
- Repack Textures frees more texture memory, and no longer makes some avatars a larger download.
- The first build with Compact Textures on takes a little longer. Later builds are as fast as before.
- Not tested: inside VRChat, and Quest.

## 1.9.0 (2026-12-22)
- New option Shrink Smooth Textures (PC only, off by default): halves textures that look almost the same at half the size.
- New option Repack Textures (PC only, off by default): makes half-empty textures smaller by moving their used parts closer together.
- New option Remove Transparent Triangles (PC only, off by default): removes triangles whose texture is fully transparent.
- New window Tools > Arclight > Proof: compares pictures of your avatar built with and without Arclight.
- On PC, blend shapes that repeat each other's data store it once.
- Meshes changed by Arclight's eye installer or island hider are now fully optimized.
- Not tested: the new options inside VRChat, and Quest.

## 1.8.0 (2026-12-22)
- New option Trim Mesh Precision (PC only, off by default): meshes and blend shapes download smaller, with no vertex moved more than about 0.003 mm.
- New option Compact Textures (PC only, off by default): textures download smaller at the same size, format and texture memory. Colours shift by a few levels of 255 at most.
- Menu icons with their own PC or Android import settings no longer shrink to 32 px. Icons already affected are fixed on the next build.
- MMD Support now also keeps the first three FX layers in place, so MMD worlds don't switch off extra toggles.
- Menu icons that a material also uses, or that the menu has several copies of, are no longer uploaded twice.
- With Texture Size Cap on, a menu icon no longer shows a texture with its unused areas blanked out.
- Texture Size Cap and Menu Icon Cap still apply when a texture's size can't be estimated, and textures checked during such a failure are checked again later.
- Reports count the space saved by textures cleared from materials.
- If a step fails during a build, the report names it.
- Not tested by hand: MMD worlds and Quest.

## 1.7.8 (2026-11-27)
- First builds are faster, up to about twice as fast on locked Poiyomi and lilToon avatars. Later builds were already fast.
- Poiyomi 11 materials with outlines off, or without a curvature bake, get their textures optimized again.

## 1.7.7 (2026-11-17)
- Reports show how much space smaller menu icons save, and never show a negative saving for PNGs.
- When a texture is left at its size, the report says why.
- New Analyzer card for textures that are almost fully transparent.
- Decals and scrolling textures that can't be optimized now say why.

## 1.7.6 (2026-11-16)
- You can keep single textures out of the size cap and out of colour narrowing.
- The object exclude list is now called Exclude Objects.
- For developers: the code namespace is now `ResearchOutpost`. Scripts that use the old names need updating.

## 1.7.5 (2026-11-16)
- More Poiyomi 11 textures can be made smaller.
- Support for more Poiyomi Pro features, including SSAO and constellation.

## 1.7.4 (2026-11-16)
- Poiyomi 11 textures can be cropped.
- Six more Poiyomi settings are recognised.
- Parallax set to zero strength no longer holds a texture back.

## 1.7.3 (2026-11-16)
- Reports say "1 texture" instead of "1 textures".

## 1.7.2 (2026-11-16)
- Works with newer Poiyomi (10.0.26 and later) and Poiyomi Pro 9.3 and 11.
- Adds support for Mochie Uber, ORL, Sunao (including fur), Unity Toon, UnlitWF and Filamented shaders.

## 1.7.1 (2026-11-16)
- Merges blend shapes that always move together.
- Pauses hidden PhysBones, including ones on animated bones.
- Removes unused built-in parameters from each animator controller.
- Reports are written in plain language.

## 1.7.0 (2026-11-14)
- Caps texture size and menu icon size.
- Optional, off by default: stronger compression for opaque textures. It can show banding, so check your avatar up close.
- Cleans up unused light cookies and blend shape frames.
- Fixes to the order optimizations run in.
