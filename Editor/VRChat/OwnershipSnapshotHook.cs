using UnityEngine;
using VRC.SDKBase.Editor.BuildPipeline;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Asset snapshot before any other preprocess callback: VRCFury (-10000), Modular Avatar's and NDMF's hooks (-1025) and d4rk (-15 or -1025) start
    // later, so all assets they create count as build-owned without naming their folders. Uploads and Build & Test both go through here.
    internal sealed class OwnershipSnapshotHook : IVRCSDKPreprocessAvatarCallback
    {
        public int callbackOrder => -20000;

        public bool OnPreprocessAvatar(GameObject avatar)
        {
            // A manual bake leaves its settings behind; with NDMF switched off only this forgets them.
            Settings.Forget();
            var config = avatar ? avatar.GetComponent<AvatarTextureOptimizer>() : null;
            if (config && config.enabled) BuildOwnership.BeginSdkBuild(avatar);
            return true;
        }
    }
}
