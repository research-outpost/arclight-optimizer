using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // The avatar's controllers once NDMF has saved them, for the late stage. Assets by then, some possibly the creator's own: only what this build
    // made may change.
    internal sealed class SavedControllers
    {
        internal readonly GameObject Root;
        internal readonly RuntimeAnimatorController[] All;
        internal readonly AnimatorController[] Owned;
        // MMD worlds switch this controller's layers by number.
        internal readonly AnimatorController Fx;
        private readonly IPlatformAnimatorBindings platform;
        // Player: a playable layer, or an Animator, whose object its clips' paths start from.
        private readonly List<(object Player, RuntimeAnimatorController Controller)> played;

        internal SavedControllers(GameObject root, IPlatformAnimatorBindings platform)
        {
            Root = root;
            this.platform = platform;
            played = platform.GetInnateControllers(root).Where(e => e.Item2).Select(e => (e.Item1, e.Item2)).ToList();
            All = played.Select(p => p.Controller).ToArray();
            Owned = All.OfType<AnimatorController>().Where(BuildOwnership.IsBuildOwned).ToArray();
            Fx = played.Where(p => p.Player.ToString() == "FX").Select(p => p.Controller).OfType<AnimatorController>().FirstOrDefault();
        }

        // VRChat plays its own motions in place of its proxies: nothing may merge or edit them.
        internal bool IsPlatformMotion(Motion motion) => platform.IsSpecialMotion(motion);

        // Whether this build stored the asset: it may change, and new objects may be saved beside it.
        internal static bool BuildAsset(Object asset) => asset && AssetDatabase.Contains(asset) && BuildOwnership.IsBuildOwned(asset);

        // The avatar as it is at this moment.
        internal AvatarAnalysis Read()
        {
            var clones = new CloneContext(platform);
            var controllers = played.Select(p => new KeyValuePair<object, VirtualAnimatorController>(p.Player, clones.Clone(p.Controller))).ToList();
            var foreign = new HashSet<VirtualClip>(All.SelectMany(c => c.animationClips).Where(c => c && !BuildAsset(c)).Select(c => clones.Clone(c)));
            return AvatarAnalysis.Build(Root, controllers, foreign.Contains);
        }

        private List<(Transform Owner, AnimatorController Controller)> Owners() => played.Where(p => p.Controller is AnimatorController && BuildAsset(p.Controller))
            .Select(p => (p.Player is Animator animator && animator ? animator.transform : Root.transform, (AnimatorController)p.Controller)).ToList();

        private static List<(Transform Owner, AnimationClip Clip)> Clips(IEnumerable<(Transform Owner, AnimatorController Controller)> owners) =>
            owners.SelectMany(o => AnimationClipDeduplicator.AllClips(o.Controller).Where(BuildAsset).Select(c => (o.Owner, c))).Distinct().ToList();

        // Whether a clip with curves for this component type plays from the avatar and from another object too: it names different things from each,
        // so it cannot follow a change.
        internal bool PlayedTwice(Type type) => Clips(Owners()).GroupBy(c => c.Clip).Any(g => g.Count() > 1 && g.Any(c => c.Owner == Root.transform) &&
            AnimationUtility.GetCurveBindings(g.Key).Concat(AnimationUtility.GetObjectReferenceCurveBindings(g.Key)).Any(b => b.type == type));

        // Writes this build's own clips and masks as they are when opened. Binding.Fixed: curves that must stay.
        internal AnimationRewriter Curves() => new AnimationRewriter(use =>
        {
            var owners = Owners();
            var masks = owners.SelectMany(o => o.Controller.layers.Select(l => l.avatarMask).Where(BuildAsset).Select(m => (o.Owner, Mask: m))).Distinct().ToList();
            AnimationRewriter.For(Clips(owners), masks).Open(use);
        });
    }
}
