using nadena.dev.ndmf;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer
{
    // Arclight neither changes nor removes anything of this object and all under it: renderers, meshes, materials, textures, bones, PhysBones,
    // contacts, particles, audio. For when an automatic decision is wrong for an object.
    [DisallowMultipleComponent]
    [AddComponentMenu("")] // Superseded by the Exclude Objects list on Arclight Optimizer; still honoured on existing avatars.
    public sealed class ArclightExclude : MonoBehaviour, INDMFEditorOnly
    {
    }
}
