using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // The avatar's clips and avatar masks, to read and write: NDMF's virtual copies during the build, saved assets once NDMF has finished.
    internal sealed class AnimationRewriter
    {
        private readonly Action<Action<IReadOnlyList<Clip>, IReadOnlyList<Mask>>> open;
        internal AnimationRewriter(Action<Action<IReadOnlyList<Clip>, IReadOnlyList<Mask>>> open) { this.open = open; }

        // Everything the avatar's animators play, except platform marker clips.
        internal static AnimationRewriter For(BuildContext context) => new AnimationRewriter(use => ControllerCommit.Around(context, animation =>
        {
            var played = ControllerCommit.Played(context.AvatarRootObject, animation.Controllers);
            use(played.SelectMany(p => p.Controller.AllReachableNodes().OfType<VirtualClip>().Select(clip => (p.Owner, Clip: clip)))
                    .Where(p => !p.Clip.IsMarkerClip).GroupBy(p => p.Clip, p => p.Owner).Select(g => new Clip { Owners = g.Distinct().ToArray(), Virtual = g.Key }).ToList(),
                played.SelectMany(p => p.Controller.Layers.Select(l => (p.Owner, Mask: l.AvatarMask)))
                    .Where(p => p.Mask != null).GroupBy(p => p.Mask, p => p.Owner).Select(g => new Mask { Owners = g.Distinct().ToArray(), Virtual = g.Key }).ToList());
        }));

        internal static AnimationRewriter For(IEnumerable<(Transform Owner, AnimationClip Clip)> clips, IEnumerable<(Transform Owner, AvatarMask Mask)> masks = null)
        {
            var savedClips = clips.GroupBy(c => c.Clip, c => c.Owner).Select(g => new Clip { Owners = g.Distinct().ToArray(), Saved = g.Key }).ToList();
            var savedMasks = (masks ?? Enumerable.Empty<(Transform Owner, AvatarMask Mask)>()).GroupBy(m => m.Mask, m => m.Owner).Select(g => new Mask { Owners = g.Distinct().ToArray(), Saved = g.Key }).ToList();
            return new AnimationRewriter(use => use(savedClips, savedMasks));
        }

        // Each is handed over once; the animators are written back afterwards, also when use throws.
        internal void Open(Action<IReadOnlyList<Clip>, IReadOnlyList<Mask>> use) => open(use);

        // Curve: an AnimationCurve, or ObjectReferenceKeyframe[] for an object binding; null: no such curve.
        internal sealed class Clip
        {
            internal Transform[] Owners; // The objects that play it: its paths start from each.
            internal Transform Owner => Owners.Length == 1 ? Owners[0] : null; // Null when several do: a path then names a different thing from each.
            internal VirtualClip Virtual;
            internal AnimationClip Saved;

            internal List<EditorCurveBinding> Bindings => (Virtual != null ? Virtual.GetFloatCurveBindings().Concat(Virtual.GetObjectCurveBindings())
                : AnimationUtility.GetCurveBindings(Saved).Concat(AnimationUtility.GetObjectReferenceCurveBindings(Saved))).ToList();

            internal object Get(EditorCurveBinding binding) =>
                binding.isPPtrCurve ? Virtual != null ? Virtual.GetObjectCurve(binding) : AnimationUtility.GetObjectReferenceCurve(Saved, binding)
                : (object)(Virtual != null ? Virtual.GetFloatCurve(binding) : AnimationUtility.GetEditorCurve(Saved, binding));

            internal void Set(EditorCurveBinding binding, object curve)
            {
                if (binding.isPPtrCurve)
                {
                    if (Virtual != null) Virtual.SetObjectCurve(binding, (ObjectReferenceKeyframe[])curve);
                    else AnimationUtility.SetObjectReferenceCurve(Saved, binding, (ObjectReferenceKeyframe[])curve);
                }
                else if (Virtual != null) Virtual.SetFloatCurve(binding, (AnimationCurve)curve);
                else AnimationUtility.SetEditorCurve(Saved, binding, (AnimationCurve)curve);
            }
        }

        internal sealed class Mask
        {
            internal Transform[] Owners; // The objects whose controllers use it: its paths start from each.
            internal VirtualAvatarMask Virtual;
            internal AvatarMask Saved;

            internal List<(string Path, float Weight)> Elements
            {
                get => Virtual != null ? Virtual.Elements.Select(e => (e.Key, e.Value)).ToList()
                    : Enumerable.Range(0, Saved.transformCount).Select(i => (Saved.GetTransformPath(i), Saved.GetTransformActive(i) ? 1f : 0f)).ToList();
                set
                {
                    if (Virtual != null)
                    {
                        var elements = ImmutableDictionary<string, float>.Empty.ToBuilder();
                        foreach (var element in value) elements[element.Path] = element.Weight;
                        Virtual.Elements = elements.ToImmutable();
                        return;
                    }
                    Saved.transformCount = value.Count;
                    for (int i = 0; i < value.Count; i++) { Saved.SetTransformPath(i, value[i].Path); Saved.SetTransformActive(i, value[i].Weight != 0); }
                }
            }
        }

        // A curve whose script file holds some other class now has that class as its type. It animates nothing, and NDMF throws on writing back a
        // type that is no Unity object (or none), so leave it.
        private static bool Writable(EditorCurveBinding binding) => typeof(UnityEngine.Object).IsAssignableFrom(binding.type);

        // For a pass that writes directly. Asks once per object that plays the clip.
        internal static void Move(IReadOnlyList<Clip> clips, Func<Transform, EditorCurveBinding, EditorCurveBinding?> map, Journal journal)
        {
            void Set(Clip clip, EditorCurveBinding binding, object curve)
            {
                object before = clip.Get(binding);
                journal.Do(() => clip.Set(binding, curve), () => clip.Set(binding, before));
            }
            foreach (var clip in clips)
            foreach (var owner in clip.Owners)
            {
                // Two phases: a curve moving onto a binding that itself moves is not overwritten.
                var moves = clip.Bindings.Where(Writable).Select(b => (From: b, To: map(owner, b))).Where(m => m.To != null).Select(m => (m.From, To: m.To.Value, Curve: clip.Get(m.From))).ToList();
                foreach (var move in moves) Set(clip, move.From, null);
                foreach (var move in moves) Set(clip, move.To, move.Curve);
            }
        }
    }
}
