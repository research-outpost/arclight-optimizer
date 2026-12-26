using System;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // VRChat syncs PhysBone grabbing and posing by network ID. The SDK numbers network objects (PhysBones on an avatar) without an ID in order of
    // hierarchy path, in its AssignAvatarNetworkIDs callback (order -1024), after NDMF's Optimizing phase (-1025). Removing a PhysBone there would
    // shift every later ID: builds with and without Arclight would disagree, and PC and Quest builds could when they removed different PhysBones. So
    // the SDK's own routine runs once before anything is removed; IDs already set are kept.
    // Writes to the avatar descriptor, so it also covers objects under an Arclight Exclude component.
    internal static class NetworkIdPins
    {
        private static readonly Type Assign = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("AssignAvatarNetworkIDs", false)).FirstOrDefault(t => t != null);

        // The routine replaces the stored ID with a new one, on every build and platform anew. Without Arclight the upload would stop there.
        internal const string Refused = "You could: open VRChat SDK > Utilities > Network ID Import and Export Utility, choose this avatar and press Regenerate Scene IDs. " +
            "A PhysBone ID saved on this avatar is not valid, so grabbing a PhysBone may not match between PC and Quest.";

        // False when the SDK routine is missing or refuses a stored ID, which refused is told. It throws for that only after cleaning the list and
        // numbering everything, so later passes can still run.
        internal static bool Pin(GameObject avatar, Action<string> refused = null)
        {
            if (Assign == null) return false;
            var instance = Activator.CreateInstance(Assign);
            try { return Assign.GetMethod("OnPreprocessAvatar", BindingFlags.Public | BindingFlags.Instance)?.Invoke(instance, new object[] { avatar }) is bool ok && ok; }
            catch (TargetInvocationException e)
            {
                if (e.InnerException is ApplicationException) refused?.Invoke(Refused);
                return false;
            }
        }
    }
}
