using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // The option Write Defaults: gives the states of the FX animator one setting. Off by default: it can change how toggles behave.
    // Unity (AnimatorLayerMerger's class comment has the rest): with Write Defaults on, what a state leaves out shows the layer below, or its
    // starting value. But while any Override layer plays a state with it off, everything in that controller keeps its last value: a toggle resets or
    // sticks depending on what else plays.
    // Either choice makes what a state leaves out go back to its starting value. That also ends what stayed on purpose, like a lamp between two
    // buttons: its clips look just like those of a toggle that sticks, so nothing is guessed and the report names the layers. What a layer leaves
    // behind when a Layer Control turns it off goes back too.
    // - All On sets the flag everywhere: nothing is held, so what plays below FX shows through and a dance reaches the face. Only a blend shape
    //   VRChat would then show doubled (AnimatorLayerMerger.Doubled) has its starting value written. Where that would hide a dance or another
    //   animator, nothing changes.
    // - All Off clears it, except in layers with a Direct blend tree, which add up without Write Defaults, and in additive layers. The starting
    //   values of what a state leaves out go into the clips of the lowest layer: every layer above still wins, blends from it at part weight and
    //   during a transition, and shows it at weight 0. In the states themselves they would cover the layers below and be stored once per state. An
    //   avatar that has it off everywhere gets them as well.
    // Animator parameters are logic, not looks: one that a state with Write Defaults off leaves out is a memory. All Off keeps it; All On cannot.
    // Only FX: toggles live there. Elsewhere body poses are at stake: their default is a pose of its own, which would override hand tracking, and
    // locomotion and VRChat's own templates mix the two by design. An FX animator whose mask lets such poses through is left alone where a state
    // leaves one out.
    // All or nothing. The controller stays as it is, and the report says why, where a memory would go, a pose is at stake, or, with All Off, a value
    // that went back before no longer could: its start cannot be read, the lowest layer cannot take it, a playable below FX moves it too, or a layer
    // is synced (goes on writing what its states leave out). An additive layer adds to what is below it, every frame to its own last value where that
    // is held, so all it writes counts as such a value. The report names what stuck before and still has to.
    // Known difference: with All Off, the lowest layer blends out of a state without a clip where Unity would jump. It ends the same.
    internal static class WriteDefaultsEvener
    {
        internal static Pass Step(BuildContext ctx) => new Direct("WriteDefaults", e =>
        {
            var root = e.Avatar.Root;
            // VRCFury evens them out by its own setting, by now done. Switched off for this build, it does nothing.
            var rival = RivalState.Of(root);
            if (rival.VrcfuryBuilt || rival.AnimationIncomplete) { Nothing(e, "VRCFury is on this avatar and has its own setting for it (Fix Write Defaults)."); return false; }
            Result result = null;
            ControllerCommit.Around(ctx, open =>
            {
                var fx = open.Controllers.Where(c => c.Value != null && c.Key is Enum && c.Key.ToString() == "FX").Select(c => c.Value).FirstOrDefault();
                if (fx != null) result = Run(root, fx, ControllerCommit.PlayedInGame(root, open.Controllers.ToList()).Where(c => c.Controller != fx).ToList(), e.Settings.WriteDefaults == WriteDefaults.AllOn, e.Settings.KeepMmdShapes);
            });
            string value = e.Settings.WriteDefaults == WriteDefaults.AllOn ? "on" : "off";
            if (result == null) { Nothing(e, "This avatar has no FX animator."); return false; }
            if (result.Changed + result.Defaults == 0) Nothing(e, result.Why ?? "Every state that can have it " + value + " already does.");
            else
                e.Say((result.Changed > 0 ? "Turned Write Defaults " + value + " for " + OptimizationLog.Plural(result.Changed, "animator state") + " in " + OptimizationLog.Plural(result.Layers, "layer") + "." : "") +
                    (result.Defaults > 0 ? (result.Changed > 0 ? " " : "") + "The lowest layer now holds the starting value of " + OptimizationLog.Plural(result.Defaults, "animated property", "animated properties") + "." : ""));
            if (result.Back.Count > 0)
                e.Note("Some values used to stay as they were last set and now go back to how the avatar starts. Try the toggles of " + (result.Back.Count == 1 ? "this layer: " : "these layers: ") + Names(result.Back, 12) + ".");
            if (result.Still.Count > 0) e.Note("With Write Defaults off, some values still stay as they were last set: " + Names(result.Still, 6) + ".");
            if (result.CoversDance) e.Note("With Write Defaults off, the FX animator holds the face all the time, so it may not move in MMD dance worlds.");
            return result.Changed + result.Defaults > 0;
        }, on: settings => settings.WriteDefaults == WriteDefaults.AllOn || settings.WriteDefaults == WriteDefaults.AllOff);

        private static string Names(List<string> names, int shown) => string.Join(", ", names.Take(shown)) + (names.Count > shown ? " and " + (names.Count - shown) + " more" : "");

        private static void Nothing(Edit e, string why) => e.Note("The Write Defaults option changed nothing. " + why);

        internal sealed class Result
        {
            public int Changed, Layers, Defaults;
            public string Why;
            public List<string> Back = new List<string>(), Still = new List<string>(); // Layers whose values now go back; values that still do not, and why.
            public bool CoversDance;
        }

        private sealed class Info
        {
            public VirtualLayer Layer;
            public List<(VirtualState State, VirtualMotion Motion)> States;
            public HashSet<EditorCurveBinding> Written; // By Whole; only what is there to animate.
            public bool Full;                           // Plays at full weight all the time and replaces what is below.
            public bool Turned;                         // A Layer Control can change its weight.
            public bool Lowered;                        // One can lower it, from its own weight or from what another raised it to.
            public bool Direct;
            public HashSet<EditorCurveBinding> LeftOut(VirtualMotion motion, Func<string, bool> alwaysOne)
            {
                var left = new HashSet<EditorCurveBinding>(Written);
                left.ExceptWith(AnimatorLayerMerger.AlwaysWritten(motion, alwaysOne));
                return left;
            }
        }

        // Works everything out first, so nothing is half changed. others: what else plays on the avatar.
        internal static Result Run(GameObject root, VirtualAnimatorController fx, List<(object Key, Transform Owner, VirtualAnimatorController Controller)> others, bool on, bool mmd)
        {
            var result = new Result();
            var layers = fx.Layers.ToList();
            VirtualLayer SourceOf(VirtualLayer l) => l.SyncedLayerIndex < 0 ? l : layers.FirstOrDefault(s => s.VirtualLayerIndex == l.SyncedLayerIndex);
            if (layers.Any(l => SourceOf(l) == null)) return Stay("A synced layer copies one that is not there.");
            Result Stay(string why) { result.Why = why; result.Still.Clear(); return result; }

            // ---- What the layers do ----

            var alwaysOne = new Func<string, bool>(new DirectTrees(root, others.Select(o => o.Controller).Append(fx)).AlwaysOne);
            var controlled = Controlled(root, others.Select(o => o.Controller).Append(fx));
            var starts = new Starts(root, fx);
            var infos = layers.Select((l, i) =>
            {
                var states = AnimatorLayerMerger.States(SourceOf(l)).Select(s => (s, l.SyncedLayerIndex >= 0 && l.SyncedLayerMotionOverrides.TryGetValue(s, out var motion) ? motion : s.Motion)).ToList();
                var goals = controlled == null ? new List<float>() : controlled.Where(c => c.Layer == i || c.Layer == l.VirtualLayerIndex).Select(c => c.Goal).ToList();
                return new Info
                {
                    Layer = l, States = states,
                    Written = new HashSet<EditorCurveBinding>(states.SelectMany(s => Clips(s.Item2)).SelectMany(starts.Read)),
                    Full = l.BlendingMode == AnimatorLayerBlendingMode.Override && (i == 0 || l.DefaultWeight == 1 && !(mmd && i < AnimatorLayerMerger.MmdLayers)), // A dance world switches these off.
                    Turned = i > 0 && (controlled == null || goals.Count > 0),
                    Lowered = i > 0 && (controlled == null || goals.Any(g => g < Mathf.Max(l.DefaultWeight, goals.Max()))),
                    Direct = states.Any(s => s.Item2 != null && s.Item2.AllReachableNodes().OfType<VirtualBlendTree>().Any(t => t.BlendType == BlendTreeType.Direct)),
                };
            }).ToList();
            foreach (var info in infos) info.Full &= !info.Turned && (info.Layer.AvatarMask == null || info.Written.All(b => b.type != typeof(Transform))); // A mask can filter those.
            // What some layer writes whatever it plays is never left out.
            var always = new HashSet<EditorCurveBinding>(infos.Where(i => i.Full && i.States.Count > 0)
                .SelectMany(i => i.Written.Where(b => i.States.All(s => AnimatorLayerMerger.AlwaysWritten(s.Motion, alwaysOne).Contains(b)))));

            // ---- Which states change ----

            // Layers that share their states share the setting.
            foreach (var group in infos.GroupBy(i => SourceOf(i.Layer)).Where(g => g.Any(i => i.Direct))) foreach (var info in group) info.Direct = true;
            var staying = new HashSet<VirtualState>(infos.Where(i => !on && (i.Direct || i.Layer.BlendingMode != AnimatorLayerBlendingMode.Override)).SelectMany(i => i.States).Select(s => s.State));
            var changing = infos.Where(i => i.Layer.SyncedLayerIndex < 0).Select(i => i.States.Select(s => s.State).Where(s => s.WriteDefaultValues != on && !staying.Contains(s)).ToList()).Where(c => c.Count > 0).ToList();
            if (on && changing.Count == 0) return result;
            if (LeavesOutAPose(root, layers, infos.Where(i => i.States.Any(s => !staying.Contains(s.State) && (s.State.WriteDefaultValues != on || !on && s.Motion == null))), alwaysOne) is string poser) return Stay("The FX layer " + poser + " animates the body, and with another setting parts of it could fall into a default pose.");

            // Animator parameters that keep their value while Write Defaults is off. A Direct tree does not add those up from frame to frame.
            var kept = new HashSet<EditorCurveBinding>();
            foreach (var info in infos)
                foreach (var (_, motion) in info.States.Where(s => !s.State.WriteDefaultValues))
                {
                    // One whose weight a Layer Control lowers can leave behind everything it sets.
                    var memory = (info.Lowered ? info.Written : info.LeftOut(motion, alwaysOne)).Where(b => IsParameter(b) && !always.Contains(b)).ToList();
                    if (on && memory.Count > 0) return Stay("The FX layer " + info.Layer.Name + " needs Write Defaults off to remember the animator parameter " + memory[0].propertyName + ".");
                    kept.UnionWith(memory);
                }

            // ---- What has to be given back ----

            var give = new HashSet<EditorCurveBinding>();
            // What a playable below animates has to show through FX; a starting value would cover it.
            HashSet<EditorCurveBinding> Below() => new HashSet<EditorCurveBinding>(others.Where(o => o.Owner == root.transform).SelectMany(o => o.Controller.Layers.SelectMany(l => AnimatorLayerMerger.Bindings(l, o.Controller.Layers)))
                .Concat(OtherControllers.Of(root).SelectMany(c => c.animationClips).Where(c => c).Distinct().SelectMany(c => AnimationUtility.GetCurveBindings(c).Concat(AnimationUtility.GetObjectReferenceCurveBindings(c)).Select(AnimatorLayerMerger.Whole)))
                .Where(b => b.type != typeof(Animator)));
            if (on)
            {
                var doubled = AnimatorLayerMerger.Doubled(others.Where(o => o.Key is Enum).Select(o => (o.Key.ToString(), o.Controller)).Append(("FX", fx)).ToList(), alwaysOne, fxHolds: false);
                give.UnionWith(infos.SelectMany(i => i.Written).Where(b => AvatarAnalysis.ResolveSingle(root.transform, b.path) is Transform t && doubled(b, t.GetComponent<SkinnedMeshRenderer>())));
                give.ExceptWith(always);
                var below = give.Count > 0 ? Below() : null;
                foreach (var b in give)
                    if ((below.Contains(b) ? "another animator of this avatar moves it too" : mmd && AnimatorLayerMerger.MmdDanced(b) ? "then the face may not move in MMD dance worlds" : null) is string reason)
                        return Stay("With Write Defaults on, VRChat would show " + Name(b) + " at twice its starting value. The lowest FX layer could hold that value, but " + reason + ".");
            }
            else
            {
                // What went back by itself before, at least while nothing held it.
                var back = new HashSet<EditorCurveBinding>();
                foreach (var info in infos)
                    foreach (var (state, motion) in info.States)
                    {
                        var left = info.Full ? info.LeftOut(motion, alwaysOne) : info.Written;
                        (state.WriteDefaultValues || info.Layer.BlendingMode != AnimatorLayerBlendingMode.Override ? back : give).UnionWith(left);
                    }
                give.UnionWith(back);
                give.ExceptWith(always);
                back.ExceptWith(always);
                var below = Below();
                string WhyNot(EditorCurveBinding b) => kept.Contains(b) ? "another layer remembers it" : below.Contains(b) ? "another animator of this avatar moves it too" : !starts.Known(b) ? "Arclight could not read its starting value" : null;
                foreach (var stuck in back)
                    if (WhyNot(stuck) is string reason) return Stay("With Write Defaults off, " + Name(stuck) + " would stay as it was last set, because " + reason + ".");
                result.Still.AddRange(give.Where(b => !IsParameter(b) && WhyNot(b) != null).Select(b => Name(b) + " (" + WhyNot(b) + ")"));
                give.RemoveWhere(b => WhyNot(b) != null);
            }
            // Without Write Defaults a synced layer does not let go of what its states leave out, so the starting value below does not show.
            if (!on && give.Count > 0 && layers.Any(l => l.SyncedLayerIndex >= 0)) return Stay("The FX animator has a synced layer, which would keep values as they were last set.");
            if (give.Count > 0 && WhyNotHost(infos[0], give, alwaysOne, layers.Skip(1).Any(l => SourceOf(l) == layers[0])) is string why) return Stay(why);

            // ---- The change ----

            if (changing.Count == 0 && give.Count == 0) return result;
            // What stayed as last set, as far as the clips of its own layer tell.
            bool held = infos.Any(i => i.States.Any(s => !s.State.WriteDefaultValues));
            bool Returns(EditorCurveBinding b) => !IsParameter(b) && (on ? !always.Contains(b) : give.Contains(b));
            result.Back.AddRange(infos.Where(i => held && i.Turned && i.Written.Any(Returns) || i.States.Any(s => !s.State.WriteDefaultValues && i.LeftOut(s.Motion, alwaysOne).Any(Returns))).Select(i => i.Layer.Name).Distinct());
            foreach (var state in changing.SelectMany(c => c)) state.WriteDefaultValues = on;
            // Without a clip and without Write Defaults a layer goes on writing what its last state did; with an empty clip it lets go.
            if (!on)
                foreach (var state in infos.SelectMany(i => i.States).Select(s => s.State).Distinct().Where(s => !s.WriteDefaultValues && s.Motion == null && !staying.Contains(s)).ToList()) state.Motion = VirtualClip.Create(state.Name);
            if (give.Count > 0) Host(layers[0], give, starts, on);
            result.Changed = changing.Sum(c => c.Count);
            result.Layers = changing.Count;
            result.Defaults = give.Count;
            result.CoversDance = !on && mmd && infos.Any(i => i.Written.Any(AnimatorLayerMerger.MmdDanced));
            return result;
        }

        // VRChat takes body poses from FX only where the mask of its first layer lets them through; without a mask it uses one that does not.
        // Returns the layer, of those that change, in which a state leaves out a pose another of its states sets. Unity holds no pose for another
        // layer, so the rest are not at stake; one without a clip in a layer above only covers theirs with the default pose, until it is changed. A
        // state without a clip holds its own layer's with Write Defaults off, and All Off gives it one.
        private static string LeavesOutAPose(GameObject root, List<VirtualLayer> layers, IEnumerable<Info> infos, Func<string, bool> alwaysOne)
        {
            // NDMF shows only the paths of a mask, so it is asked for the asset it writes.
            bool Lets(VirtualLayer l) { var mask = l.AvatarMask.Prepare(null); return Enumerable.Range(0, (int)AvatarMaskBodyPart.LastBodyPart).Any(p => mask.GetHumanoidBodyPartActive((AvatarMaskBodyPart)p)); }
            if (layers.Count == 0 || layers[0].AvatarMask == null || !Lets(layers[0])) return null;
            foreach (var info in infos.Where(i => i.Layer.AvatarMask == null || Lets(i.Layer)))
            {
                var poses = new HashSet<EditorCurveBinding>(info.States.SelectMany(s => Clips(s.Motion)).SelectMany(c => AnimatorLayerMerger.AlwaysWritten(c, alwaysOne)).Where(b => IsParameter(b) && (b.propertyName.Length == 0 || AnimationUtility.GetEditorCurveValueType(root, b) != null))); // Else it is of a parameter that is gone.
                poses.ExceptWith(info.Written);
                if (info.States.Any(s => !AnimatorLayerMerger.AlwaysWritten(s.Motion, alwaysOne).IsSupersetOf(poses))) return info.Layer.Name;
            }
            return null;
        }

        private static bool IsParameter(EditorCurveBinding b) => b.type == typeof(Animator) && b.path.Length == 0;

        private static string Name(EditorCurveBinding b) => b.propertyName + (b.path.Length > 0 ? " of " + b.path : "");

        private static IEnumerable<VirtualClip> Clips(VirtualMotion motion) => motion == null ? Enumerable.Empty<VirtualClip>() : motion.AllReachableNodes().OfType<VirtualClip>();

        // The FX layers whose weight something can change, by position or by NDMF's index, and to what; null when that cannot be read.
        private static List<(int Layer, float Goal)> Controlled(GameObject root, IEnumerable<VirtualAnimatorController> controllers)
        {
            var named = new List<(int Layer, float Goal)>();
            foreach (var behaviour in controllers.SelectMany(AnimatorLayerMerger.AllBehaviours).Concat(OtherControllers.Of(root).Select(OtherControllers.Base).Where(c => c).SelectMany(OtherControllers.Behaviours))
                .Where(b => b.GetType().Name == "VRCAnimatorLayerControl"))
                using (var serialized = new SerializedObject(behaviour))
                {
                    if (!(serialized.FindProperty("layer") is SerializedProperty layer) || !(serialized.FindProperty("goalWeight") is SerializedProperty goal)) return null;
                    if ((AnimatorLayerMerger.Named(serialized) ?? "FX") == "FX") named.Add((layer.intValue, goal.floatValue));
                }
            return named;
        }

        // ---- The lowest layer ----

        // A new layer below it would move every layer up, and dance worlds and Layer Controls go by position.
        // copied: a synced layer plays its states too, and would cover the layers between with the starting values.
        private static string WhyNotHost(Info lowest, HashSet<EditorCurveBinding> give, Func<string, bool> alwaysOne, bool copied)
        {
            var layer = lowest.Layer;
            const string cannot = "The starting values belong in the lowest FX layer, and that one ";
            if (layer.StateMachine == null) return cannot + "has no states.";
            if (copied) return cannot + "is copied by a synced layer.";
            if (layer.BlendingMode != AnimatorLayerBlendingMode.Override) return cannot + "is additive.";
            if (layer.AvatarMask != null && give.Any(b => b.type == typeof(Transform))) return cannot + "has an avatar mask.";
            foreach (var (_, motion) in lowest.States.Where(s => s.Motion != null))
            {
                if (Clips(motion).Any(c => c.IsMarkerClip)) return cannot + "plays one of VRChat's own animations.";
                if (!(motion is VirtualBlendTree)) continue;
                if (motion.AllReachableNodes().OfType<VirtualBlendTree>().Any(t => t.BlendType == BlendTreeType.Direct || t.Children.Count == 0 || t.Children.Any(c => c.Motion == null)) ||
                    lowest.LeftOut(motion, alwaysOne).Overlaps(Clips(motion).SelectMany(c => c.GetFloatCurveBindings().Concat(c.GetObjectCurveBindings())).Select(AnimatorLayerMerger.Whole)))
                    return cannot + "plays a blend tree that cannot take them.";
            }
            return null;
        }

        private static void Host(VirtualLayer layer, HashSet<EditorCurveBinding> give, Starts starts, bool on)
        {
            var machine = layer.StateMachine;
            if (AnimatorLayerMerger.States(layer).Count == 0)
            {
                var state = machine.AddState("Starting values");
                state.WriteDefaultValues = on;
                machine.DefaultState = state;
            }
            var done = new Dictionary<VirtualMotion, VirtualMotion>(); // States that share a motion still do.
            VirtualMotion With(VirtualMotion motion)
            {
                if (done.TryGetValue(motion, out var made)) return made;
                if (motion is VirtualClip clip) return done[motion] = Filled(clip.Clone(), give, starts);
                var tree = (VirtualBlendTree)motion;
                var copy = VirtualBlendTree.Create(tree.Name);
                copy.BlendType = tree.BlendType; copy.BlendParameter = tree.BlendParameter; copy.BlendParameterY = tree.BlendParameterY;
                copy.UseAutomaticThresholds = tree.UseAutomaticThresholds; copy.MinThreshold = tree.MinThreshold; copy.MaxThreshold = tree.MaxThreshold;
                copy.NormalizedBlendValues = tree.NormalizedBlendValues;
                copy.Children = tree.Children.Select(c => new VirtualBlendTree.VirtualChildMotion
                {
                    Motion = With(c.Motion), CycleOffset = c.CycleOffset, DirectBlendParameter = c.DirectBlendParameter, Mirror = c.Mirror, Threshold = c.Threshold, Position = c.Position, TimeScale = c.TimeScale,
                }).ToImmutableList();
                return done[motion] = copy;
            }
            VirtualClip empty = null;
            foreach (var state in AnimatorLayerMerger.States(layer))
                state.Motion = state.Motion != null ? With(state.Motion) : empty ?? (empty = Filled(VirtualClip.Create("Starting values"), give, starts));
        }

        // The clip with the starting value of everything it leaves out. Its length stays: a transition can count it, and a clip without curves counts
        // as one second.
        private static VirtualClip Filled(VirtualClip clip, HashSet<EditorCurveBinding> give, Starts starts)
        {
            var keys = clip.GetFloatCurveBindings().Select(b => clip.GetFloatCurve(b)?.keys.LastOrDefault().time ?? 0).ToList();
            var swaps = clip.GetObjectCurveBindings().Select(b => clip.GetObjectCurve(b)?.LastOrDefault().time + 1 / clip.FrameRate ?? 0).ToList();
            float end = keys.Count + swaps.Count == 0 ? 1 : keys.Concat(swaps).Max(), last = Mathf.Max(0, end - 1 / clip.FrameRate);
            var own = new HashSet<EditorCurveBinding>(clip.GetFloatCurveBindings().Concat(clip.GetObjectCurveBindings()).Select(AnimatorLayerMerger.Whole));
            foreach (var property in give.Where(b => !own.Contains(b)))
                foreach (var (binding, value, swap) in starts.Of(property))
                    if (binding.isPPtrCurve)
                        clip.SetObjectCurve(binding, (last > 0 ? new[] { 0, last } : new[] { 0f }).Select(t => new ObjectReferenceKeyframe { time = t, value = swap }).ToArray());
                    else clip.SetFloatCurve(binding, end > 0 ? new AnimationCurve(new Keyframe(0, value, 0, 0), new Keyframe(end, value, 0, 0)) : new AnimationCurve(new Keyframe(0, value)));
            return clip;
        }

        // The starting value of what the FX animator animates: what the avatar has now, or a parameter's own default.
        private sealed class Starts
        {
            private readonly GameObject root;
            private readonly VirtualAnimatorController fx;
            // Whole to the curves that write it.
            private readonly Dictionary<EditorCurveBinding, HashSet<EditorCurveBinding>> curves = new Dictionary<EditorCurveBinding, HashSet<EditorCurveBinding>>();
            private readonly Dictionary<EditorCurveBinding, (bool Known, float Value, Object Swap)> values = new Dictionary<EditorCurveBinding, (bool, float, Object)>();
            private readonly Dictionary<VirtualClip, List<EditorCurveBinding>> read = new Dictionary<VirtualClip, List<EditorCurveBinding>>();

            internal Starts(GameObject root, VirtualAnimatorController fx) { this.root = root; this.fx = fx; }

            // What the clip writes, by Whole. Left out: muscles, which VRChat does not take from FX, and what the avatar does not have.
            internal IEnumerable<EditorCurveBinding> Read(VirtualClip clip)
            {
                if (read.TryGetValue(clip, out var known)) return known;
                var found = new HashSet<EditorCurveBinding>();
                foreach (var b in clip.IsMarkerClip ? Enumerable.Empty<EditorCurveBinding>() : clip.GetFloatCurveBindings().Concat(clip.GetObjectCurveBindings()).Where(b => typeof(Object).IsAssignableFrom(b.type)))
                {
                    if (b.type == typeof(Animator) && b.path.Length == 0 ? !fx.Parameters.ContainsKey(b.propertyName) : AnimationUtility.GetEditorCurveValueType(root, b) == null && !Turns(b)) continue;
                    var whole = AnimatorLayerMerger.Whole(b);
                    found.Add(whole);
                    if (!curves.TryGetValue(whole, out var set)) curves[whole] = set = new HashSet<EditorCurveBinding>();
                    set.Add(b);
                }
                return read[clip] = found.ToList();
            }

            private static bool Turns(EditorCurveBinding b) => b.type == typeof(Transform) && b.propertyName.StartsWith("localEuler", StringComparison.Ordinal);

            private (bool Known, float Value, Object Swap) Value(EditorCurveBinding b)
            {
                if (values.TryGetValue(b, out var value)) return value;
                if (b.isPPtrCurve) value.Known = AnimationUtility.GetObjectReferenceValue(root, b, out value.Swap);
                else if (b.type == typeof(Animator) && b.path.Length == 0)
                {
                    var p = fx.Parameters[b.propertyName];
                    value = (p.type == AnimatorControllerParameterType.Float, p.defaultFloat, null);
                }
                else if (Turns(b))
                {
                    var target = AvatarAnalysis.ResolveSingle(root.transform, b.path);
                    int axis = "xyz".IndexOf(b.propertyName[b.propertyName.Length - 1]);
                    if (target && axis >= 0) value = (true, target.localEulerAngles[axis], null);
                }
                else value.Known = AnimationUtility.GetFloatValue(root, b, out value.Value);
                return values[b] = value;
            }

            // A position, rotation or scale is written whole, by one kind of curve.
            private IEnumerable<EditorCurveBinding> Writing(EditorCurveBinding whole)
            {
                if (whole.type != typeof(Transform)) return curves[whole];
                var one = curves[whole].OrderBy(b => b.propertyName, StringComparer.Ordinal).First();
                string kind = one.propertyName.Substring(0, one.propertyName.LastIndexOf('.') + 1);
                return (kind.StartsWith("m_LocalRotation", StringComparison.Ordinal) ? "xyzw" : "xyz").Select(axis => EditorCurveBinding.FloatCurve(one.path, one.type, kind + axis));
            }

            internal bool Known(EditorCurveBinding whole) => Writing(whole).All(b => Value(b).Known);
            internal IEnumerable<(EditorCurveBinding Binding, float Value, Object Swap)> Of(EditorCurveBinding whole) => Writing(whole).Select(b => (b, Value(b).Value, Value(b).Swap));
        }
    }
}
