using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Fewer animator layers with the same animated values. A layer that is only one always-playing state becomes a child of a shared Direct blend
    // tree layer, weighted by an always-1 parameter; emptied layers are then removed. Qualifies only when the result cannot differ:
    // - weight 1 in Override mode, no avatar mask filtering any of its curves, no IK pass, not synced to or from another layer, no layer control
    //   behaviour anywhere names its index (so its weight never changes);
    // - not the base layer (always plays at weight 1 in Override mode), nor with MMD Support on one of the first three FX layers (see MmdLayers);
    // - a single default state, Write Defaults on, no transitions, behaviours, child state machines, time parameter or mirroring (a motion-time state
    //   whose time provably stays 0 first gets its frozen pose; FreezeMotionTime);
    // - every clip holds each float value constant, no object curves (so playback time and speed cannot matter); blend trees keep reading their own
    //   parameters;
    // - no layer between it and its merged layer animates any of its properties, so moving up changes no priority (a layer playing VRChat's own poses
    //   counts as animating every muscle); a layer that would have to pass one hosts another merged layer where it stands (several merged layers).
    // A toggle state machine folds the same way, as a 1D blend tree on its parameter, when it switches in the frame the parameter changes
    // (zero-duration transitions do; side-by-side tests play both frame by frame) and the parameter only ever holds whole values:
    // - the checks above, except several states and their transitions;
    // - every state plays one constant clip, all animating the same properties (so Write Defaults cannot matter; else see Filled);
    // - every transition goes straight to a state or to Exit (re-enters through the Entry transitions, first match wins, else the default state, in
    //   the same frame): no exit time, zero duration, no mute or solo, conditions on one Bool or Int parameter, or on two (an AND of both, folded as
    //   a 1D tree on the first whose children are 1D trees on the second);
    // - for every value (every pair with two parameters), every state reaches the same state with its first transition, and that state stays (one
    //   transition per frame, so the machine always settles in the frame the value changes);
    // - the parameter is an expression parameter of the same type that no component names (contacts and PhysBones write fractions), no behaviour
    //   names except parameter drivers that Set a whole value (Add, Random and Copy follow the animator type, which becomes Float), no blending
    //   transition tests with NotEqual (Retype splits it) and no state uses as a mirror parameter in its controller.
    // The parameter becomes Float in that controller (VRChat converts between animator types); its other conditions become the matching Greater/Less
    // tests. Emptied layers are removed only where no layer control's raw index would shift (RemoveOrEmpty); otherwise they stay as empty weight-0
    // layers.
    // Write Defaults: while an Override layer with weight plays a state with Write Defaults off and a motion, even an empty clip, nothing in its
    // controller goes back to a default: what no layer writes keeps its last value. So where a layer can do that (Holds), a state that leaves a
    // property out is not given the default, and where a state leaves one out (Relies), a layer that holds values all the time stays. A tree holds
    // nothing while it plays no clip: without children, or Direct with every weight at 0. One stays too where a playable below the controller's own
    // animates more than muscles, as a controller covers that while it holds values.
    // All that can hold values stay where a layer can play at part weight, also while a layer control fades it: it mixes with what the layers below
    // leave, which is its own last value while one of those holds it, so their places count. A layer a control switches off at once leaves its last
    // value only where one holds it; same for the layers a dance world switches off (see MmdLayers). An additive layer adds to what the layers below
    // leave, at any weight: where a layer below holds values and none below writes this one, it adds to its own last value every frame, so it counts
    // like one at part weight.
    // Not covered, as it changes nothing: the weight of a whole playable (VRCPlayableLayerControl): writing 50 over a default of 10 shows 30 at half
    // weight and 10 at none, whether another layer of the controller holds values or not.
    // The merged layer cannot hold values: a Direct tree without Write Defaults adds its values up every frame.
    // Synced layers: a synced layer and its source are never folded, emptied or removed; a synced layer counts as writing its source's properties and
    // its override motions' wherever it stands; the sweeps run over the other layers. NDMF keeps SyncedLayerIndex as a virtual layer index and maps
    // it to the new position at commit, so removing other layers keeps the pairing. A synced layer whose source cannot be found leaves its whole
    // controller alone.
    // Before folding, layers that can do nothing are removed (or emptied) the same way: no behaviours, no animated animator parameters or muscles,
    // not kept in place above, not named by a layer control, and either
    // - every curve names an object or component the avatar does not have, or
    // - weight 0, animating only what nothing sees written back, none of which another layer also animates. Unity writes the value stored at the
    //   start back to everything a weight-0 layer binds, every frame, whatever Write Defaults is. That matters for anything something besides
    //   animation writes (bones PhysBones or constraints move, blend shapes VRChat drives, audio a behaviour plays) and for material properties (see
    //   Unseen), so such layers stay.
    internal static class AnimatorLayerMerger
    {
        // MMD dance worlds switch off the first FX layers by position. With MMD Support on, this many stay in place and are never folded, hosted on,
        // emptied or removed: a layer moved there would be switched off too, a merged one with every toggle in it.
        internal const int MmdLayers = 3;

        // Always-1 weight parameter of this build's merged layers: "Arclight/AlwaysOne", plus a number when the avatar already names that anywhere
        // (parameter, blend tree, state, behaviour, animated Animator property, expression parameter), so nothing else can write it and no authored
        // tree can pass for a merged one (DirectTrees). Null until Run picks it.
        internal static string AlwaysOne { get; private set; }

        internal static void NewBuild() => AlwaysOne = null;

        private static string PickAlwaysOne(List<(Transform Owner, VirtualAnimatorController Controller)> owned)
        {
            var named = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (_, controller) in owned)
            {
                named.UnionWith(controller.Parameters.Keys);
                foreach (var node in controller.AllReachableNodes()) named.UnionWith(ParameterCleaner.Names(node));
                foreach (var behaviour in AllBehaviours(controller)) ParameterCleaner.Strings(behaviour, named);
            }
            foreach (var owner in owned.Select(o => o.Owner).Where(o => o).Select(o => o.root).Distinct())
            {
                OtherControllers.Names(owner.gameObject, named);
                foreach (var component in owner.GetComponentsInChildren<Component>(true).Where(c => c && !(c is Transform)))
                {
                    ParameterCleaner.Strings(component, named);
                    if (Descriptor.Is(component)) ParameterCleaner.Strings(Descriptor.Parameters(component.gameObject), named);
                }
            }
            string name = "Arclight/AlwaysOne";
            for (int n = 2; named.Contains(name); n++) name = "Arclight/AlwaysOne " + n;
            return name;
        }

        // Merged: layers that went into another (Hosts of them); MergedClips went into HostClips.
        internal sealed class Result { public int Merged, Hosts, Removed, Inert, Toggles, MergedClips, HostClips, FrozenTime; public readonly Dictionary<string, List<string>> WhyNot = new Dictionary<string, List<string>>(); }

        // - owner: where the controller's paths start (null skips the missing-object test).
        // - wholeValues: see WholeValues; null converts no toggles.
        // - playables: each playable layer's controller and its name (FX, Action...), so layer controls from other playables can be renumbered when a
        //   layer below them goes; null keeps the layers below them (emptied instead).
        // - unwritten: see Unwritten; null freezes no motion-time state.
        // - keepMmdLayers: keep the first FX layers in place (see MmdLayers); needs playables to know the FX controller.
        // - root: the avatar, whose OtherControllers count too.
        internal static Result Run(IEnumerable<(Transform Owner, VirtualAnimatorController Controller)> controllers,
            Func<string, AnimatorControllerParameterType, bool> wholeValues = null, bool removeInert = true,
            IReadOnlyDictionary<VirtualAnimatorController, string> playables = null, Func<string, bool> unwritten = null,
            bool keepMmdLayers = false, GameObject root = null)
        {
            var result = new Result();
            var owned = controllers.Where(c => c.Controller != null).ToList();
            var list = owned.Select(c => c.Controller).ToList();
            if (AlwaysOne == null) AlwaysOne = PickAlwaysOne(owned);
            // Layers whose weight a layer control behaviour (any controller) can change, and to what. Playable, Goal: null when unknown.
            var aims = new List<(string Playable, int Layer, float? Goal, bool Fades)>();
            bool Aim(SerializedObject control)
            {
                if (!(control.FindProperty("layer")?.intValue is int layer)) return false;
                aims.Add((Named(control), layer, control.FindProperty("goalWeight")?.floatValue, control.FindProperty("blendDuration")?.floatValue != 0));
                return true;
            }
            string PlayedAs(VirtualAnimatorController c) => c != null && playables != null && playables.TryGetValue(c, out string name) ? name : null;
            var controls = new List<StateMachineBehaviour>();
            // NDMF rewrites a layer control on its own playable to the layer's virtual index; one from another playable keeps the position. Either
            // form names the layer.
            IEnumerable<(string Playable, int Layer, float? Goal, bool Fades)> AimsAt(VirtualAnimatorController controller, VirtualLayer layer, int position) =>
                aims.Where(a => (a.Layer == position || a.Layer == layer.VirtualLayerIndex) && (a.Playable == null || PlayedAs(controller) == null || a.Playable == PlayedAs(controller)));
            // Parameters a behaviour may write a fraction to, or reads in an unknown way.
            var behaviourNamed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var behaviour in list.SelectMany(AllBehaviours))
            {
                if (behaviour.GetType().Name == "VRCAvatarParameterDriver")
                {
                    if (!DriverWrites(behaviour, behaviourNamed)) wholeValues = null;
                    continue;
                }
                ParameterCleaner.Strings(behaviour, behaviourNamed);
                // VRCPlayableLayerControl scales every layer of a playable alike; only per-layer control matters.
                if (behaviour.GetType().Name != "VRCAnimatorLayerControl") continue;
                using (var serialized = new SerializedObject(behaviour))
                {
                    if (!Aim(serialized)) return result; // Unknown layer control: leave every controller alone.
                    controls.Add(behaviour);
                }
            }

            // These controls can name a layer by position too.
            var others = root ? OtherControllers.Of(root) : new List<RuntimeAnimatorController>();
            bool raised = false;
            foreach (var behaviour in others.Select(OtherControllers.Base).Where(c => c).SelectMany(OtherControllers.Behaviours).Where(b => b.GetType().Name == "VRCAnimatorLayerControl"))
                using (var serialized = new SerializedObject(behaviour))
                {
                    if (!Aim(serialized)) return result;
                    raised = true;
                }

            if (unwritten != null) result.FrozenTime = FreezeMotionTime(list, behaviourNamed, unwritten);

            // Removing a layer shifts the positions above it. A control on the same playable holds NDMF's virtual index, rewritten at commit; one
            // from another playable a raw position nobody rewrites. So remove only above every raw position a control names, else empty (an empty
            // layer at weight 0 animates nothing).
            // rawControls: layer controls naming another playable than their own controller's. Null when any control's own playable is unknown, or
            // one is in a controller that cannot change.
            List<(StateMachineBehaviour Behaviour, string Playable)> rawControls = playables == null || raised ? null : new List<(StateMachineBehaviour, string)>();
            if (rawControls != null)
                foreach (var controller in list)
                {
                    var behaviours = AllBehaviours(controller).Where(b => b.GetType().Name == "VRCAnimatorLayerControl").ToList();
                    if (behaviours.Count == 0) continue;
                    if (!playables.TryGetValue(controller, out string own)) { rawControls = null; break; }
                    foreach (var behaviour in behaviours)
                        using (var serialized = new SerializedObject(behaviour))
                        {
                            string named = Named(serialized);
                            if (named == null) { rawControls = null; break; }
                            if (named != own) rawControls.Add((behaviour, named));
                        }
                    if (rawControls == null) break;
                }
            var virtualIndices = new HashSet<int>(list.SelectMany(c => c.Layers).Select(l => l.VirtualLayerIndex));
            int highestRaw = aims.Select(a => a.Layer).Where(v => !virtualIndices.Contains(v)).DefaultIfEmpty(-1).Max();
            int RemoveOrEmpty(VirtualAnimatorController controller, ICollection<VirtualLayer> layers)
            {
                var positions = controller.Layers.Select((l, i) => (l, i)).ToDictionary(p => p.l, p => p.i);
                // With every raw control known, those naming this controller's playable are renumbered instead, and every emptied layer can go.
                var targeting = playables != null && playables.TryGetValue(controller, out string own) && rawControls != null
                    ? rawControls.Where(r => r.Playable == own).ToList() : null;
                var removable = targeting != null ? layers.ToList() : layers.Where(l => positions[l] > highestRaw).ToList();
                if (targeting != null)
                    foreach (var (behaviour, _) in targeting)
                        using (var serialized = new SerializedObject(behaviour))
                        {
                            var index = serialized.FindProperty("layer");
                            int shift = removable.Count(l => positions[l] < index.intValue);
                            if (shift == 0) continue;
                            index.intValue -= shift;
                            serialized.ApplyModifiedPropertiesWithoutUndo();
                        }
                // Renumbered positions can coincide with other controls' old ones: read every control again.
                if (targeting != null && targeting.Count > 0)
                {
                    aims.Clear();
                    foreach (var control in controls)
                        using (var serialized = new SerializedObject(control)) Aim(serialized);
                }
                foreach (var layer in layers.Except(removable)) Empty(layer);
                if (removable.Count > 0) controller.RemoveLayers(removable.Contains);
                return removable.Count;
            }

            void Skip(VirtualLayer layer, string why)
            {
                result.WhyNot.At(why).Add(layer.Name);
            }
            var allBindings = owned.SelectMany(c => c.Controller.Layers.Select(l => (c.Owner, c.Controller, Layer: l, Bindings: Bindings(l, c.Controller.Layers)))).ToList();
            if (others.Count > 0)
                allBindings.Add((root.transform, null, null, new HashSet<EditorCurveBinding>(others.SelectMany(c => c.animationClips).Where(c => c).Distinct()
                    .SelectMany(c => AnimationUtility.GetCurveBindings(c).Concat(AnimationUtility.GetObjectReferenceCurveBindings(c))).Select(Whole))));
            var fixedWeights = new DirectTrees(root, list);
            var doubles = Doubled((playables ?? new Dictionary<VirtualAnimatorController, string>()).Select(p => (p.Value, p.Key)).ToList(), fixedWeights.AlwaysOne);
            // VRChat's playable stacking order. Sitting, T-pose and IK poses, and stations, can stand anywhere.
            var order = new[] { "Base", "Additive", "Gesture", "Action", "FX" };
            int Rank(VirtualAnimatorController c) => Array.IndexOf(order, PlayedAs(c));
            bool MayPlayBelow(VirtualAnimatorController other, VirtualAnimatorController than) => Rank(other) < 0 || Rank(than) < 0 || Rank(other) < Rank(than);
            foreach (var (owner, controller) in owned)
            {
                var layers = controller.Layers.ToList();
                // Synced layers and their sources stay as they are (class comment).
                var synced = new HashSet<VirtualLayer>();
                foreach (var l in layers.Where(l => l.SyncedLayerIndex >= 0))
                {
                    synced.Add(l);
                    var source = layers.FirstOrDefault(s => s.VirtualLayerIndex == l.SyncedLayerIndex);
                    if (source == null) { synced = null; break; }
                    synced.Add(source);
                }
                if (synced == null) continue;
                // Lowest position a layer can be folded or removed from.
                bool mmd = keepMmdLayers && playables != null && playables.TryGetValue(controller, out string playedAs) && playedAs == "FX";
                int firstFree = mmd ? MmdLayers : 1;
                bool Controlled(VirtualLayer l, int i) => AimsAt(controller, l, i).Any();
                bool Weighted(VirtualLayer l, bool always)
                {
                    int i = layers.IndexOf(l);
                    if (always && mmd && i < firstFree) return false; // A dance world switches these off.
                    return i == 0 || (always ? l.DefaultWeight == 1 && !Controlled(l, i) : l.DefaultWeight != 0 || Controlled(l, i));
                }
                bool mixes = false, falls = false;
                foreach (var (l, i) in layers.Select((l, i) => (l, i)).Skip(1)) // Base layer's weight does not count.
                {
                    var goals = AimsAt(controller, l, i).ToList();
                    bool moves = goals.Any(a => a.Goal != l.DefaultWeight);
                    mixes |= l.DefaultWeight > 0 && l.DefaultWeight < 1 || goals.Any(a => a.Goal == null || a.Goal > 0 && a.Goal < 1 || a.Fades && moves) ||
                        l.BlendingMode == AnimatorLayerBlendingMode.Additive && (l.DefaultWeight != 0 || moves);
                    falls |= moves && goals.Any(a => a.Goal == 0) || mmd && i < firstFree && l.DefaultWeight != 0;
                }
                bool holds = layers.Any(l => Holds(l, layers, false) && Weighted(l, false)), needed = holds && (mixes || falls || layers.Any(l => Weighted(l, false) && Relies(l, layers, fixedWeights.AlwaysOne)) ||
                    allBindings.Any(o => o.Owner == owner && o.Controller != controller && MayPlayBelow(o.Controller, controller) && o.Bindings.Any(b => b.type != typeof(Animator) && Exists(owner, b))));
                // Which of the layers that would go must stay for the values the avatar keeps.
                List<VirtualLayer> Holding(ICollection<VirtualLayer> going)
                {
                    bool Always(VirtualLayer l) => Holds(l, layers, true) && Weighted(l, true);
                    var sometimes = needed ? going.Where(l => Holds(l, layers, false) && Weighted(l, false)).ToList() : new List<VirtualLayer>();
                    if (mixes) return sometimes;
                    if (sometimes.Count == 0 || layers.Except(going).Any(Always)) return new List<VirtualLayer>();
                    var one = sometimes.FirstOrDefault(Always);
                    return one != null ? new List<VirtualLayer> { one } : sometimes;
                }
                var inert = layers.Where((l, i) => removeInert && i >= firstFree && !synced.Contains(l) && !Controlled(l, i) && Inert(l, owner, allBindings.Where(o => o.Layer != l).SelectMany(o => o.Bindings), owned.All(o => o.Owner == owner))).ToList();
                foreach (var layer in Holding(inert)) inert.Remove(layer);
                if (inert.Count > 0)
                {
                    result.Inert += inert.Count;
                    RemoveOrEmpty(controller, inert);
                    layers = controller.Layers.ToList();
                }

                // Parameters whose every use in this controller survives becoming Float.
                var retypable = new HashSet<string>(StringComparer.Ordinal);
                if (wholeValues != null)
                {
                    var blocked = new HashSet<string>(behaviourNamed, StringComparer.Ordinal);
                    foreach (var node in controller.AllReachableNodes())
                        if (node is VirtualTransitionBase transition)
                        {
                            foreach (var condition in transition.Conditions)
                            {
                                bool isInt = controller.Parameters.TryGetValue(condition.parameter, out var p) && p.type == AnimatorControllerParameterType.Int;
                                if (isInt && condition.threshold != Mathf.Round(condition.threshold) ||
                                    condition.mode == AnimatorConditionMode.NotEqual && (!isInt || transition is VirtualStateTransition blending && blending.Duration != 0))
                                    blocked.Add(condition.parameter);
                            }
                        }
                        // Mirror needs a Bool. Speed, cycle offset and time act only on Float: a stale reference to a Bool or Int parameter would
                        // wake up.
                        else blocked.UnionWith(ParameterCleaner.Names(node));
                    foreach (var p in controller.Parameters.Values)
                        if ((p.type == AnimatorControllerParameterType.Bool || p.type == AnimatorControllerParameterType.Int) &&
                            !blocked.Contains(p.name) && wholeValues(p.name, p.type))
                            retypable.Add(p.name);
                }

                // Walking down from the top, a qualifying layer joins the first group none of whose blocked properties it animates, else hosts a new
                // one where it stands. Blocked: every property animated from here up to the group's host, members included, so a member only passes
                // layers it shares no property with (the highest writer of every property stays the same), and one Direct tree never sums a property
                // twice.
                var groups = new List<(List<(VirtualLayer Layer, VirtualMotion Motion, string Parameter)> Members, HashSet<EditorCurveBinding> Blocked)>();
                for (int i = layers.Count - 1; i >= 0; i--)
                {
                    var layer = layers[i];
                    var bindings = Bindings(layer, layers);
                    if (synced.Contains(layer)) Skip(layer, "synced to or from another layer");
                    // The base layer always plays at weight 1 in Override mode; removing it would promote the next.
                    else if (i > 0 && !Controlled(layer, i))
                    {
                        var motion = Mergeable(layer);
                        string parameter = null;
                        // Whether something else than the default shows where this layer writes nothing: what a layer below writes, or the last
                        // value.
                        int at = i;
                        bool ShowsThrough(EditorCurveBinding b) => holds || mmd && MmdDanced(b) ||
                            allBindings.Any(o => (o.Controller == controller ? layers.IndexOf(o.Layer) < at : o.Owner == owner) && o.Bindings.Contains(b));
                        bool Doubles(EditorCurveBinding b) => PlayedAs(controller) != null && AvatarAnalysis.ResolveSingle(owner, b.path) is Transform t && doubles(b, t.GetComponent<SkinnedMeshRenderer>());
                        bool doubled = false;
                        if (motion == null && retypable.Count > 0)
                        {
                            motion = Toggle(layer, controller, retypable, owner, b => ShowsThrough(b) || Doubles(b), out parameter);
                            doubled = motion == null && Toggle(layer, controller, retypable, owner, ShowsThrough, out _) != null;
                        }
                        string why = doubled ? DoublingLost : motion == null ? WhyNotFolded(layer, retypable) : i < firstFree ? "MMD Support keeps the first three FX layers as they are" : null;
                        if (why != null) Skip(layer, why);
                        else
                        {
                            bool muscles = bindings.Any(b => b.type == typeof(Animator) && !controller.Parameters.ContainsKey(b.propertyName));
                            int g = groups.FindIndex(x => !bindings.Overlaps(x.Blocked) && !(muscles && x.Blocked.Contains(OwnPose)));
                            if (g < 0) { groups.Add((new List<(VirtualLayer, VirtualMotion, string)>(), new HashSet<EditorCurveBinding>())); g = groups.Count - 1; }
                            groups[g].Members.Add((layer, motion, parameter));
                        }
                    }
                    foreach (var group in groups) group.Blocked.UnionWith(bindings);
                }
                foreach (var layer in Holding(groups.Where(g => g.Members.Count > 1).SelectMany(g => g.Members).Select(m => m.Layer).ToList()))
                {
                    foreach (var group in groups) group.Members.RemoveAll(m => m.Layer == layer);
                    Skip(layer, "it keeps other toggles as they were last set" + (layers.SelectMany(States).Any(s => s.WriteDefaultValues) ? " (this avatar mixes Write Defaults on and off)" : ""));
                }
                foreach (var (members, _) in groups)
                {
                    if (members.Count < 2) continue;
                    var merge = Enumerable.Reverse(members).ToList(); // Lowest index first; the highest becomes the merged layer.
                    var tree = VirtualBlendTree.Create("Arclight merged layers");
                    tree.BlendType = BlendTreeType.Direct;
                    // Plain clips become one child: all constant, each animating its own properties, so at weight 1 one clip with all their curves
                    // writes the same with fewer children to evaluate. Clips with Animator curves (muscles, root motion, animator parameters) stay
                    // apart: their clip settings matter.
                    var motions = merge.Select(m => m.Motion).ToList();
                    var plain = motions.OfType<VirtualClip>().Where(c => !c.GetFloatCurveBindings().Any(b => b.type == typeof(Animator))).ToList();
                    if (plain.Count > 1)
                    {
                        var combined = VirtualClip.Create("Arclight merged clips");
                        foreach (var clip in plain)
                            foreach (var binding in Writable(clip))
                                combined.SetFloatCurve(binding, clip.GetFloatCurve(binding));
                        motions[motions.IndexOf(plain[0])] = combined;
                        motions.RemoveAll(m => plain.Contains(m));
                        result.MergedClips += plain.Count;
                        result.HostClips++;
                    }
                    tree.Children = motions.Select(m => new VirtualBlendTree.VirtualChildMotion { Motion = m, DirectBlendParameter = AlwaysOne, TimeScale = 1 })
                        .ToImmutableList();
                    var host = merge[merge.Count - 1].Layer;
                    Empty(host);
                    host.DefaultWeight = 1;
                    // A masked member only folds when its clips hold nothing a mask filters, so no mask is needed; a masked host keeping its own
                    // would filter the other members' bone curves.
                    host.AvatarMask = null;
                    var hostState = host.StateMachine.AddState("Arclight merged layers", tree);
                    hostState.WriteDefaultValues = true;
                    host.StateMachine.DefaultState = hostState;
                    host.Name = "Arclight merged layers";
                    foreach (string parameter in merge.Where(m => m.Parameter != null).SelectMany(m => m.Parameter.Split('\n')).Distinct().ToList())
                        if (controller.Parameters[parameter].type != AnimatorControllerParameterType.Float) Retype(controller, parameter);
                    result.Toggles += merge.Count(m => m.Parameter != null);
                    if (!controller.Parameters.ContainsKey(AlwaysOne))
                        controller.Parameters = controller.Parameters.Add(AlwaysOne,
                            new AnimatorControllerParameter { name = AlwaysOne, type = AnimatorControllerParameterType.Float, defaultFloat = 1 });
                    var emptied = merge.Take(merge.Count - 1).Select(m => m.Layer).ToList();
                    result.Merged += emptied.Count;
                    result.Hosts++;
                    result.Removed += RemoveOrEmpty(controller, emptied);
                }
            }
            return result;
        }

        // Motion-time states whose time parameter never changes play one frozen pose. The parameter must be a Float every controller declaring it
        // starts at 0, nothing outside the animators writes (unwritten), and nothing in any controller names except as a state's time parameter (no
        // condition, blend tree, speed/offset/mirror parameter, animator curve or behaviour).
        // Only the case proven without Unity's time mapping: normalized time 0 is clip time 0 for any looping and state speed, but still required:
        // speed 1, no cycle offset, no Loop Pose, and only float curves on objects (no Animator curves, object curves or events), each with a key at
        // time 0. The state gets a clip of exactly those first keys and no time parameter, and can fold like any constant state.
        // Left alone: other start values, looped or scaled time; a state whose length a transition counts (the new clip is shorter); one a synced
        // layer shares (the same parameter holds the synced layer's own clip).
        private static int FreezeMotionTime(List<VirtualAnimatorController> controllers, HashSet<string> behaviourNamed, Func<string, bool> unwritten)
        {
            var named = new HashSet<string>(behaviourNamed, StringComparer.Ordinal);
            // Every behaviour's strings, parameter drivers included (behaviourNamed holds only the fractions a driver writes).
            foreach (var behaviour in controllers.SelectMany(AllBehaviours)) ParameterCleaner.Strings(behaviour, named);
            var timed = new List<VirtualState>();
            foreach (var node in controllers.SelectMany(c => c.AllReachableNodes()))
                if (node is VirtualState state)
                {
                    named.UnionWith(new[] { state.SpeedParameter, state.CycleOffsetParameter, state.MirrorParameter }.Where(p => p != null));
                    if (state.TimeParameter != null) timed.Add(state);
                }
                else named.UnionWith(ParameterCleaner.Names(node));
            bool CountsLength(VirtualStateTransition t) => t.ExitTime != null || t.Duration != 0 && !t.HasFixedDuration;
            var kept = new HashSet<VirtualState>();
            foreach (var layers in controllers.Select(c => c.Layers.ToList()))
                foreach (var layer in layers)
                {
                    var nodes = layer.AllReachableNodes().ToList();
                    bool all = layers.Any(l => l.SyncedLayerIndex == layer.VirtualLayerIndex) || nodes.OfType<VirtualStateMachine>().Any(m => m.AnyStateTransitions.Any(CountsLength));
                    kept.UnionWith(nodes.OfType<VirtualState>().Where(s => all || s.Transitions.Any(CountsLength)));
                    kept.UnionWith(layer.SyncedLayerMotionOverrides.Keys);
                }
            int frozen = 0;
            foreach (var state in timed.Distinct().Where(s => !kept.Contains(s)))
            {
                string time = state.TimeParameter;
                var declared = controllers.Where(c => c.Parameters.ContainsKey(time)).Select(c => c.Parameters[time]).ToList();
                if (declared.Count == 0 || declared.Any(p => p.type != AnimatorControllerParameterType.Float || p.defaultFloat != 0) ||
                    named.Contains(time) || !unwritten(time)) continue;
                if (state.Speed != 1 || state.SpeedParameter != null || state.CycleOffset != 0 || state.CycleOffsetParameter != null || state.Mirror || state.MirrorParameter != null) continue;
                if (!(state.Motion is VirtualClip clip) || clip.IsMarkerClip || clip.Settings.loopBlend || clip.GetObjectCurveBindings().Any()) continue;
                if (clip.AdditiveReferencePoseClip != null || clip.AdditiveReferencePoseTime != 0) continue; // An additive layer adds the difference to that pose.
                var bindings = Writable(clip).ToList();
                if (bindings.Count == 0 || bindings.Any(b => b.type == typeof(Animator) || clip.GetFloatCurve(b)?.keys is var keys && (keys == null || keys.Length == 0 || keys[0].time != 0))) continue;
                var still = VirtualClip.Create(clip.Name);
                foreach (var binding in bindings) still.SetFloatCurve(binding, new AnimationCurve(new Keyframe(0, clip.GetFloatCurve(binding).keys[0].value)));
                state.Motion = still;
                state.TimeParameter = null;
                frozen++;
            }
            return frozen;
        }

        private static void Empty(VirtualLayer layer)
        {
            layer.StateMachine.AnyStateTransitions = layer.StateMachine.AnyStateTransitions.Clear();
            layer.StateMachine.EntryTransitions = layer.StateMachine.EntryTransitions.Clear();
            layer.StateMachine.StateMachineTransitions = layer.StateMachine.StateMachineTransitions.Clear();
            layer.StateMachine.StateMachines = layer.StateMachine.StateMachines.Clear();
            layer.StateMachine.States = layer.StateMachine.States.Clear();
            layer.StateMachine.DefaultState = null;
            layer.DefaultWeight = 0;
        }

        // Adds parameters the driver may leave holding a fraction (anything but Set to a whole value); false when unreadable.
        private static bool DriverWrites(StateMachineBehaviour driver, HashSet<string> into)
        {
            using (var serialized = new SerializedObject(driver))
            {
                var entries = serialized.FindProperty("parameters");
                if (entries == null || !entries.isArray) return false;
                for (int i = 0; i < entries.arraySize; i++)
                {
                    var entry = entries.GetArrayElementAtIndex(i);
                    var name = entry.FindPropertyRelative("name");
                    var type = entry.FindPropertyRelative("type");
                    var value = entry.FindPropertyRelative("value");
                    if (name == null || type == null || value == null) return false;
                    if (type.intValue != 0 || value.floatValue != Mathf.Round(value.floatValue)) into.Add(name.stringValue); // 0 is Set.
                }
            }
            return true;
        }

        // Expression parameters (name to animator type) no component on the avatar names.
        internal static Func<string, AnimatorControllerParameterType, bool> WholeValues(GameObject root)
        {
            if (!Externals(root, out var types, out var named, out var prefixes)) return null;
            return (name, type) => types.TryGetValue(name, out var declared) && declared == type && !named.Contains(name) &&
                !prefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal));
        }

        // Parameters nothing outside the animators writes: no expression parameter (menus, OSC and sync write those), no VRChat built-in, no output
        // of its face tracking, named by no component (see WrittenPrefix). Null when unknown.
        internal static Func<string, bool> Unwritten(GameObject root)
        {
            if (!Externals(root, out var types, out var named, out var prefixes)) return null;
            return name => !types.ContainsKey(name) && !ParameterCleaner.BuiltIn.Contains(name) && !named.Contains(name) &&
                !prefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal));
        }

        // types: expression parameters. named: names the components and face tracking use. prefixes: what the names of all other values components
        // write start with.
        private static bool Externals(GameObject root, out Dictionary<string, AnimatorControllerParameterType> types, out HashSet<string> named, out List<string> prefixes)
        {
            types = null; named = null; prefixes = null;
            var descriptor = Descriptor.Of(root);
            var parameters = Descriptor.Parameters(root);
            if (!parameters) return false;
            types = new Dictionary<string, AnimatorControllerParameterType>(StringComparer.Ordinal);
            using (var serialized = new SerializedObject(parameters))
            {
                var array = serialized.FindProperty("parameters");
                if (array == null) return false;
                for (int i = 0; i < array.arraySize; i++)
                {
                    var entry = array.GetArrayElementAtIndex(i);
                    string name = entry.FindPropertyRelative("name")?.stringValue;
                    int? valueType = entry.FindPropertyRelative("valueType")?.intValue;
                    if (string.IsNullOrEmpty(name) || valueType == null) continue;
                    if (types.ContainsKey(name)) { types[name] = AnimatorControllerParameterType.Trigger; continue; } // Declared twice: never matches.
                    types[name] = valueType == 0 ? AnimatorControllerParameterType.Int : valueType == 2 ? AnimatorControllerParameterType.Bool : AnimatorControllerParameterType.Float;
                }
            }
            named = ParameterCleaner.NativeForwardedParameters(descriptor);
            prefixes = new List<string>();
            foreach (var component in root.GetComponentsInChildren<Component>(true))
            {
                if (!component || component == descriptor || component is Transform) continue;
                string prefix = ParameterCleaner.WrittenPrefix(component);
                if (prefix != null) prefixes.Add(prefix);
                ParameterCleaner.Strings(component, named);
            }
            OtherControllers.Names(root, named);
            return true;
        }

        // The toggle state machine as a 1D blend tree when the layer qualifies (see above), else null.
        // owner: where the clips' paths start; with it, Write Defaults toggle states may animate different properties (see Filled).
        private static VirtualMotion Toggle(VirtualLayer layer, VirtualAnimatorController controller, HashSet<string> retypable, Transform owner,
            Func<EditorCurveBinding, bool> showsThrough, out string parameter)
        {
            parameter = null;
            var machine = layer.StateMachine;
            if (machine == null || Masks(layer) || layer.BlendingMode != AnimatorLayerBlendingMode.Override || layer.DefaultWeight != 1 || layer.IKPass) return null;
            if (machine.States.Count < 2 || machine.StateMachines.Count != 0 || machine.Behaviours.Count != 0 ||
                machine.StateMachineTransitions.Count != 0) return null;
            var states = machine.States.Select(s => s.State).ToList();
            bool writeDefaults = owner && states.All(s => s != null && s.WriteDefaultValues);
            if (states.Any(s => s == null || s.Behaviours.Count != 0 || s.TimeParameter != null || s.Mirror || s.MirrorParameter != null ||
                    !(s.Motion is VirtualClip clip && Constant(clip) || s.Motion == null && writeDefaults)) || !states.Contains(machine.DefaultState)) return null;
            var properties = new HashSet<EditorCurveBinding>(states.Where(s => s.Motion != null).SelectMany(s => ((VirtualClip)s.Motion).GetFloatCurveBindings()));
            var filled = Filled(states, properties, writeDefaults ? owner : null, showsThrough);
            if (filled == null) return null;

            var transitions = machine.AnyStateTransitions.Concat(states.SelectMany(s => s.Transitions)).ToList();
            if (transitions.Count == 0) return null;
            foreach (var t in transitions)
            {
                // Only a state's own transition can go to Exit.
                bool exit = t.IsExit && t.DestinationState == null && !machine.AnyStateTransitions.Contains(t);
                if (t.Mute || t.Solo || t.ExitTime != null || t.Duration != 0 || t.DestinationStateMachine != null ||
                    !exit && (t.IsExit || t.DestinationState == null || !states.Contains(t.DestinationState))) return null;
                // Unity ignores a transition with neither conditions nor exit time; Next would take it every frame.
                if (t.Conditions.Count == 0) return null;
            }
            // A layer with an entry transition without conditions stays (how Unity orders it is untested).
            if (machine.EntryTransitions.Any(t => t.Mute || t.Solo || t.IsExit || t.DestinationStateMachine != null || t.Conditions.Count == 0 ||
                    t.DestinationState == null || !states.Contains(t.DestinationState))) return null;
            // A toggle testing two (an outfit part and its colour) is an AND of both.
            var conditions = transitions.Cast<VirtualTransitionBase>().Concat(machine.EntryTransitions).SelectMany(t => t.Conditions).ToList();
            var names = conditions.Select(c => c.parameter).Distinct().ToList();
            if (names.Count < 1 || names.Count > 2) return null;
            var lasts = new int[names.Count];
            for (int p = 0; p < names.Count; p++)
            {
                if (!retypable.Contains(names[p]) || !controller.Parameters.TryGetValue(names[p], out var declared)) return null;
                bool isBool = declared.type == AnimatorControllerParameterType.Bool;
                if (conditions.Where(c => c.parameter == names[p]).Any(c => isBool
                        ? c.mode != AnimatorConditionMode.If && c.mode != AnimatorConditionMode.IfNot
                        : c.mode != AnimatorConditionMode.Equals && c.mode != AnimatorConditionMode.NotEqual && c.mode != AnimatorConditionMode.Greater && c.mode != AnimatorConditionMode.Less)) return null;
                lasts[p] = isBool ? 1 : 255;
            }

            // The state the machine settles in per combination of values; every state must reach it in one transition, and it must stay.
            int lastB = names.Count == 2 ? lasts[1] : 0;
            var settle = new VirtualState[lasts[0] + 1, lastB + 1];
            for (int a = 0; a <= lasts[0]; a++)
                for (int b = 0; b <= lastB; b++)
                {
                    int va = a, vb = b;
                    Func<string, int> value = n => n == names[0] ? va : vb;
                    var target = Next(machine, states[0], value);
                    if (target == null || states.Any(s => Next(machine, s, value) != target)) return null;
                    settle[a, b] = target;
                }

            // Outer tree on the first parameter; with two, each run of equal rows is a tree on the second (or the state's clip when the row is one
            // state). Only whole values occur, so a run needs a child at each end and nothing between runs is ever sampled.
            VirtualMotion Run(string name, int last, Func<int, VirtualMotion> motionAt, Func<int, int, bool> same, string treeName)
            {
                var tree = VirtualBlendTree.Create(treeName);
                tree.BlendType = BlendTreeType.Simple1D;
                tree.BlendParameter = name;
                tree.UseAutomaticThresholds = false;
                var children = ImmutableList.CreateBuilder<VirtualBlendTree.VirtualChildMotion>();
                for (int start = 0; start <= last;)
                {
                    int end = start;
                    while (end < last && same(end + 1, start)) end++;
                    var motion = motionAt(start);
                    children.Add(new VirtualBlendTree.VirtualChildMotion { Motion = motion, Threshold = start, TimeScale = 1 });
                    if (end > start) children.Add(new VirtualBlendTree.VirtualChildMotion { Motion = motion, Threshold = end, TimeScale = 1 });
                    start = end + 1;
                }
                tree.Children = children.ToImmutable();
                return tree;
            }
            bool SameRow(int x, int y) => Enumerable.Range(0, lastB + 1).All(b => settle[x, b] == settle[y, b]);
            VirtualMotion Row(int a) => Enumerable.Range(0, lastB + 1).All(b => settle[a, b] == settle[a, 0])
                ? filled[settle[a, 0]]
                : Run(names[1], lastB, b => filled[settle[a, b]], (x, y) => settle[a, x] == settle[a, y], layer.Name + " (" + names[1] + ")");
            parameter = string.Join("\n", names); // Every parameter the fold reads; each becomes Float.
            return names.Count == 1
                ? Run(names[0], lasts[0], a => filled[settle[a, 0]], (x, y) => settle[x, 0] == settle[y, 0], layer.Name)
                : Run(names[0], lasts[0], Row, SameRow, layer.Name);
        }

        // Each state's clip holding every property the layer animates; its own where states animate the same ones. Otherwise (owner given, Write
        // Defaults on in every state) a left-out property shows what a lower layer or playable writes (showsThrough: the layer cannot fold), else its
        // default, the value held when the Animator bound (same as a constant curve at it). Only activeness, enabled flags and blend shape weights,
        // read from the build avatar; anything else returns null.
        private static Dictionary<VirtualState, VirtualMotion> Filled(List<VirtualState> states, HashSet<EditorCurveBinding> properties, Transform owner, Func<EditorCurveBinding, bool> showsThrough)
        {
            var filled = new Dictionary<VirtualState, VirtualMotion>();
            foreach (var state in states)
            {
                var own = state.Motion == null ? new HashSet<EditorCurveBinding>() : new HashSet<EditorCurveBinding>(((VirtualClip)state.Motion).GetFloatCurveBindings());
                if (state.Motion != null && own.SetEquals(properties)) { filled[state] = state.Motion; continue; }
                if (!owner) return null;
                var clip = state.Motion == null ? VirtualClip.Create(state.Name) : ((VirtualClip)state.Motion).Clone();
                foreach (var binding in properties.Where(p => !own.Contains(p)))
                {
                    var value = showsThrough(binding) ? null : DefaultValue(owner, binding);
                    if (value == null) return null;
                    clip.SetFloatCurve(binding, new AnimationCurve(new Keyframe(0, value.Value)));
                }
                filled[state] = clip;
            }
            return filled;
        }

        // A face shape MMD dances animate, below the avatar's own animation.
        internal static bool MmdDanced(EditorCurveBinding binding) => binding.path == "Body" && (binding.propertyName ?? "").StartsWith("blendShape.", StringComparison.Ordinal) &&
            BlendShapeFreezer.MmdShapes.Contains(binding.propertyName.Substring("blendShape.".Length));

        private static float? DefaultValue(Transform owner, EditorCurveBinding binding)
        {
            var target = AvatarAnalysis.ResolveSingle(owner, binding.path);
            if (target == null) return null;
            string property = binding.propertyName ?? "";
            if (binding.type == typeof(GameObject)) return property == "m_IsActive" ? (target.gameObject.activeSelf ? 1 : 0) : (float?)null;
            if (!typeof(Component).IsAssignableFrom(binding.type) || !(target.GetComponent(binding.type) is Component component) || !component) return null;
            if (property == "m_Enabled")
                return component is Behaviour b ? (b.enabled ? 1 : 0) : component is Renderer r ? (r.enabled ? 1 : 0) : component is Collider c ? (c.enabled ? 1 : 0) : (float?)null;
            if (component is SkinnedMeshRenderer skinned && skinned.sharedMesh && property.StartsWith("blendShape.", StringComparison.Ordinal))
            {
                int index = skinned.sharedMesh.GetBlendShapeIndex(property.Substring("blendShape.".Length));
                return index < 0 ? (float?)null : skinned.GetBlendShapeWeight(index);
            }
            return null;
        }

        // State after one frame at this value: Any State transitions first, then the state's own, first match wins. Exit goes to the first Entry
        // transition that holds, else the default state; null when that is the state it left (Unity would restart it every frame; untested).
        private static VirtualState Next(VirtualStateMachine machine, VirtualState from, Func<string, int> value)
        {
            foreach (var t in machine.AnyStateTransitions)
                if ((t.CanTransitionToSelf || t.DestinationState != from) && t.Conditions.All(c => Holds(c, value(c.parameter)))) return t.DestinationState;
            foreach (var t in from.Transitions)
                if (t.Conditions.All(c => Holds(c, value(c.parameter))))
                {
                    if (!t.IsExit) return t.DestinationState;
                    var entered = machine.EntryTransitions.FirstOrDefault(e => e.Conditions.All(c => Holds(c, value(c.parameter))))?.DestinationState ?? machine.DefaultState;
                    return entered == from ? null : entered;
                }
            return from;
        }

        private static bool Holds(AnimatorCondition condition, int value)
        {
            switch (condition.mode)
            {
                case AnimatorConditionMode.If: return value != 0;
                case AnimatorConditionMode.IfNot: return value == 0;
                case AnimatorConditionMode.Equals: return value == condition.threshold;
                case AnimatorConditionMode.NotEqual: return value != condition.threshold;
                case AnimatorConditionMode.Greater: return value > condition.threshold;
                case AnimatorConditionMode.Less: return value < condition.threshold;
                default: return false;
            }
        }

        // Parameter becomes Float in this controller; conditions become the same tests on whole values.
        private static void Retype(VirtualAnimatorController controller, string name)
        {
            var old = controller.Parameters[name];
            controller.Parameters = controller.Parameters.SetItem(name, new AnimatorControllerParameter
            {
                name = name, type = AnimatorControllerParameterType.Float,
                defaultFloat = old.type == AnimatorControllerParameterType.Bool ? (old.defaultBool ? 1 : 0) : old.defaultInt,
            });
            // NotEqual has no Float form: the transition becomes one per gap between the values it refuses, in its place. At most one holds at a time
            // and none blends (blocked above), so together they switch as the one did.
            IEnumerable<T> Rewritten<T>(T transition) where T : VirtualTransitionBase
            {
                var conditions = ImmutableList.CreateBuilder<AnimatorCondition>();
                foreach (var c in transition.Conditions.Where(c => c.parameter != name || c.mode != AnimatorConditionMode.NotEqual))
                {
                    if (c.parameter != name) { conditions.Add(c); continue; }
                    switch (c.mode)
                    {
                        case AnimatorConditionMode.If: conditions.Add(new AnimatorCondition { parameter = name, mode = AnimatorConditionMode.Greater, threshold = .5f }); break;
                        case AnimatorConditionMode.IfNot: conditions.Add(new AnimatorCondition { parameter = name, mode = AnimatorConditionMode.Less, threshold = .5f }); break;
                        case AnimatorConditionMode.Equals:
                            conditions.Add(new AnimatorCondition { parameter = name, mode = AnimatorConditionMode.Greater, threshold = c.threshold - .5f });
                            conditions.Add(new AnimatorCondition { parameter = name, mode = AnimatorConditionMode.Less, threshold = c.threshold + .5f });
                            break;
                        default: conditions.Add(c); break; // Greater and Less on whole values test the same.
                    }
                }
                var refused = transition.Conditions.Where(c => c.parameter == name && c.mode == AnimatorConditionMode.NotEqual).Select(c => c.threshold).Distinct().OrderBy(t => t).ToList();
                for (int gap = 0; gap <= refused.Count; gap++)
                {
                    var part = gap == refused.Count ? transition : (T)transition.Clone();
                    var own = conditions.ToImmutable();
                    if (gap > 0) own = own.Add(new AnimatorCondition { parameter = name, mode = AnimatorConditionMode.Greater, threshold = refused[gap - 1] + .5f });
                    if (gap < refused.Count) own = own.Add(new AnimatorCondition { parameter = name, mode = AnimatorConditionMode.Less, threshold = refused[gap] - .5f });
                    part.Conditions = own;
                    yield return part;
                }
            }
            ImmutableList<T> All<T>(ImmutableList<T> list) where T : VirtualTransitionBase =>
                list.Any(t => t.Conditions.Any(c => c.parameter == name)) ? list.SelectMany(Rewritten).ToImmutableList() : list;
            foreach (var node in controller.AllReachableNodes().ToList())
                if (node is VirtualState state) state.Transitions = All(state.Transitions);
                else if (node is VirtualStateMachine machine)
                {
                    machine.AnyStateTransitions = All(machine.AnyStateTransitions);
                    machine.EntryTransitions = All(machine.EntryTransitions);
                    machine.StateMachineTransitions = machine.StateMachineTransitions.ToImmutableDictionary(p => p.Key, p => All(p.Value));
                }
        }

        // Whether the object the curve names exists with the component.
        private static bool Exists(Transform owner, EditorCurveBinding b) => !owner || AvatarAnalysis.Resolve(owner, b.path).Any(t => AvatarAnalysis.Drives(t, b.type));

        // Playable whose layer the control changes; null when unreadable.
        internal static string Named(SerializedObject control) => control.FindProperty("playable") is SerializedProperty playable && playable.propertyType == SerializedPropertyType.Enum &&
            playable.enumValueIndex >= 0 && playable.enumValueIndex < playable.enumNames.Length ? playable.enumNames[playable.enumValueIndex] : null;

        // Cannot change any value (see above).
        // shareOwner: every controller's paths start from the same object, so equal bindings mean the same property.
        private static bool Inert(VirtualLayer layer, Transform owner, IEnumerable<EditorCurveBinding> others, bool shareOwner)
        {
            if (layer.StateMachine == null || layer.SyncedLayerIndex >= 0) return false;
            var nodes = layer.StateMachine.AllReachableNodes().ToList();
            if (nodes.SelectMany(Behaviours).Any()) return false;
            var bindings = Bindings(layer);
            if (bindings.Any(b => b.type == typeof(Animator))) return false;
            if (owner && bindings.Count > 0 && !bindings.Any(b => Exists(owner, b))) return true;
            return shareOwner && layer.DefaultWeight == 0 && !bindings.Overlaps(others) && bindings.All(Unseen);
        }

        // Whether the avatar looks the same without a weight-0 layer that animates this. It writes the stored value back; only activeness and enabled
        // flags are sure to have it anyway, as nothing but animation changes those. A material property is written for all of a renderer's materials
        // with the first one's value, and even on one material HDR or Gamma properties then show another value than the material's.
        internal static bool Unseen(EditorCurveBinding binding) =>
            binding.type == typeof(GameObject) && binding.propertyName == "m_IsActive" || binding.type != typeof(Animator) && binding.propertyName == "m_Enabled";

        internal static bool Unseen(Motion motion) => motion is BlendTree tree ? tree.children.All(c => Unseen(c.motion)) :
            !(motion is AnimationClip clip) || AnimationUtility.GetCurveBindings(clip).Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip)).All(Unseen);

        // Late stage (committed controllers after d4rk/VRCFury): removes a never-raised weight-0 layer whose states all have Write Defaults off, no
        // behaviour and animate only what nothing sees written back (see Unseen; a menu cannot set a parameter a curve holds either, whatever the
        // layer's weight). Conservative: one Layer Control or synced layer (keeps behaviours of its own) in any controller the avatar carries, owned
        // or source asset, skips it all, so no layer a control names and no copy is renumbered.
        // mmdController: the FX controller with MMD Support on (its first layers stay, see MmdLayers), else null.
        internal static int RemoveInertWeightZeroCommitted(IEnumerable<AnimatorController> controllers, IEnumerable<AnimatorController> everyController = null,
            AnimatorController mmdController = null)
        {
            var list = controllers.Where(c => c && BuildOwnership.IsBuildOwned(c)).Distinct().ToList();
            if (list.Count == 0) return 0;
            IEnumerable<StateMachineBehaviour> Behaviours(AnimatorStateMachine machine) =>
                ControllerWalk.Machines(machine).SelectMany(m => m.behaviours).Concat(ControllerWalk.States(machine).SelectMany(s => s.Item2.behaviours));
            // Not only the edited ones: a Layer Control in a source-asset controller can raise a layer in an owned one, and removing a layer
            // renumbers everything after it.
            if ((everyController ?? list).Where(c => c).Distinct().SelectMany(c => c.layers)
                .Any(l => l.syncedLayerIndex >= 0 || Behaviours(l.stateMachine).Any(b => b && b.GetType().Name == "VRCAnimatorLayerControl"))) return 0;
            int removed = 0;
            foreach (var controller in list)
            {
                var layers = controller.layers;
                int here = 0;
                for (int i = layers.Length - 1; i >= (controller == mmdController ? MmdLayers : 1); i--)
                {
                    var layer = layers[i];
                    if (layer.defaultWeight != 0 || layer.stateMachine == null) continue;
                    if (layer.stateMachine.stateMachines.Length > 0) continue; // nested machines: leave it
                    if (Behaviours(layer.stateMachine).Any()) continue;
                    if (layer.stateMachine.states.Any(s => s.state == null || s.state.writeDefaultValues || !Unseen(s.state.motion))) continue;
                    controller.RemoveLayer(i);
                    removed++;
                    here++;
                }
                if (here > 0) { EditorUtility.SetDirty(controller); AssetDatabase.SaveAssetIfDirty(controller); }
            }
            return removed;
        }

        private static IEnumerable<StateMachineBehaviour> Behaviours(VirtualNode node) =>
            node is VirtualState state ? state.Behaviours : node is VirtualStateMachine machine ? machine.Behaviours : Enumerable.Empty<StateMachineBehaviour>();

        // Synced layers keep state behaviours of their own apart from the shared states.
        internal static IEnumerable<StateMachineBehaviour> AllBehaviours(VirtualAnimatorController controller) =>
            controller.AllReachableNodes().SelectMany(Behaviours).Concat(controller.Layers.SelectMany(l => l.SyncedLayerBehaviourOverrides.Values.SelectMany(v => v))).Where(b => b);

        // The layer's one motion when it qualifies (see above), else null.
        private static VirtualMotion Mergeable(VirtualLayer layer)
        {
            var machine = layer.StateMachine;
            if (machine == null || Masks(layer) || layer.BlendingMode != AnimatorLayerBlendingMode.Override || layer.DefaultWeight != 1 || layer.IKPass) return null;
            if (machine.States.Count != 1 || machine.StateMachines.Count != 0 || machine.Behaviours.Count != 0 ||
                machine.AnyStateTransitions.Count != 0 || machine.EntryTransitions.Count != 0 || machine.StateMachineTransitions.Count != 0) return null;
            var state = machine.States[0].State;
            // Write Defaults off is the same here: one state playing constant clips writes their values every frame either way, as the folded child
            // does. Only for a single clip (it changes how a blend tree mixes).
            if (state == null || machine.DefaultState != state || !state.WriteDefaultValues && !(state.Motion is VirtualClip) || state.Behaviours.Count != 0 ||
                state.Transitions.Count != 0 || state.TimeParameter != null || state.Mirror || state.MirrorParameter != null || state.Motion == null) return null;
            if (state.Motion.AllReachableNodes().OfType<VirtualClip>().Any(c => !Constant(c))) return null;
            if (state.Motion.AllReachableNodes().OfType<VirtualBlendTree>().Any(t => t.BlendType == BlendTreeType.Direct && t.NormalizedBlendValues)) return null;
            return state.Motion;
        }

        // An avatar mask filters only Transform and humanoid (Animator) curves.
        private static bool Masks(VirtualLayer layer) => layer.AvatarMask != null && Bindings(layer).Any(b => b.type == typeof(Transform) || b.type == typeof(Animator));

        // First broken rule, for the report (each is a condition of Mergeable or Toggle).
        private static string WhyNotFolded(VirtualLayer layer, HashSet<string> retypable)
        {
            var machine = layer.StateMachine;
            if (machine == null) return "no state machine";
            if (Masks(layer) || layer.BlendingMode != AnimatorLayerBlendingMode.Override || layer.DefaultWeight != 1 || layer.IKPass)
                return "an avatar mask, additive blending, a weight below 1 or an IK pass";
            var states = machine.States.Select(s => s.State).Where(s => s != null).ToList();
            if (machine.StateMachines.Count != 0 || machine.Behaviours.Count != 0 || states.Any(s => s.Behaviours.Count != 0))
                return "sub-state machines or state behaviours (parameter drivers, tracking control...)";
            var transitions = machine.AnyStateTransitions.Concat(states.SelectMany(s => s.Transitions)).ToList();
            if (transitions.Any(t => t.ExitTime != null || t.Duration != 0)) return "a transition with exit time or a blend duration";
            if (machine.StateMachineTransitions.Count != 0 || transitions.Any(t => t.DestinationStateMachine != null)) return "transitions into a sub-state machine";
            if (states.Any(s => s.Motion != null && s.Motion.AllReachableNodes().OfType<VirtualClip>().Any(c => !Constant(c))))
                return "a clip that changes over time (an animation, not a toggle)";
            var names = transitions.SelectMany(t => t.Conditions).Select(c => c.parameter).Distinct().ToList();
            if (names.Count > 2) return "transitions on more than two parameters";
            if (names.Any(n => !retypable.Contains(n))) return "a parameter that can hold fractions, that something else writes or reads, or that a blending transition tests with Not Equal";
            return "other conditions (Write Defaults, mirroring, time parameters, or states that take more than one transition)";
        }

        // Whether it keeps what no layer writes at its last value: in some state, or (always) whatever it plays (see Write Defaults above).
        private static bool Holds(VirtualLayer layer, List<VirtualLayer> layers, bool always)
        {
            if (layer.BlendingMode != AnimatorLayerBlendingMode.Override) return false;
            var states = States(layer.SyncedLayerIndex < 0 ? layer : layers.FirstOrDefault(l => l.VirtualLayerIndex == layer.SyncedLayerIndex));
            bool Plays(VirtualMotion motion) => motion is VirtualClip ||
                motion is VirtualBlendTree tree && tree.BlendType != BlendTreeType.Direct && tree.Children.Count > 0 && tree.Children.All(c => Plays(c.Motion));
            return always ? layer.SyncedLayerIndex < 0 && states.Count > 0 && states.All(s => !s.WriteDefaultValues && Plays(s.Motion)) :
                states.Any(s => !s.WriteDefaultValues && (s.Motion != null || layer.SyncedLayerMotionOverrides.ContainsKey(s)));
        }

        internal const string DoublingLost = "VRChat shows a blend shape it animates at twice its starting value, and merging would change that";

        // Whether a blend shape can show at twice its starting value while no layer writes it: Unity does that while a state with Write Defaults off
        // and a motion plays in the Additive playable, as in VRChat's own, and none in Gesture or FX. VRChat's own Gesture always plays one. Weights
        // of 0, below it or from the shape's last frame on look the same doubled.
        // fxHolds: false asks as if every state of FX had Write Defaults on.
        internal static Func<EditorCurveBinding, SkinnedMeshRenderer, bool> Doubled(List<(string Name, VirtualAnimatorController Controller)> playables, Func<string, bool> alwaysOne, bool fxHolds = true)
        {
            var layers = playables.ToDictionary(p => p.Name, p => p.Controller.Layers.ToList());
            var controlled = new HashSet<string>();
            foreach (var control in playables.SelectMany(p => AllBehaviours(p.Controller)).Where(b => b.GetType().Name == "VRCAnimatorLayerControl"))
                using (var serialized = new SerializedObject(control)) controlled.Add(Named(serialized) ?? "");
            // Layers that always play in full.
            IEnumerable<VirtualLayer> Full(string name) => !layers.TryGetValue(name, out var all) ? Enumerable.Empty<VirtualLayer>() :
                all.Where((l, i) => i == 0 || l.DefaultWeight == 1 && !controlled.Contains(name) && !controlled.Contains(""));
            if (!layers.TryGetValue("Additive", out var additive) || !additive.SelectMany(States).Any(s => !s.WriteDefaultValues && s.Motion != null) ||
                new[] { "Gesture", "FX" }.Any(name => (fxHolds || name != "FX") && Full(name).Any(l => Holds(l, layers[name], true)))) return (b, skin) => false;
            var written = new HashSet<EditorCurveBinding>(Full("FX").Where(l => l.BlendingMode == AnimatorLayerBlendingMode.Override && States(l).Count > 0)
                .SelectMany(l => States(l).Select(s => AlwaysWritten(s.Motion, alwaysOne)).Aggregate((a, b) => { a.IntersectWith(b); return a; })));
            return (b, skin) =>
            {
                if (!skin || !skin.sharedMesh || !(b.propertyName ?? "").StartsWith("blendShape.", StringComparison.Ordinal) || written.Contains(b)) return false;
                int shape = skin.sharedMesh.GetBlendShapeIndex(b.propertyName.Substring("blendShape.".Length));
                float weight = shape < 0 ? 0 : skin.GetBlendShapeWeight(shape);
                return weight > 0 && weight < skin.sharedMesh.GetBlendShapeFrameWeight(shape, skin.sharedMesh.GetBlendShapeFrameCount(shape) - 1);
            };
        }

        // Whether a state with Write Defaults on can leave out something the layer animates.
        private static bool Relies(VirtualLayer layer, List<VirtualLayer> layers, Func<string, bool> alwaysOne)
        {
            var bindings = Bindings(layer, layers);
            return bindings.Count > 0 && (layer.SyncedLayerIndex >= 0 || States(layer).Any(s => s.WriteDefaultValues && !bindings.IsSubsetOf(AlwaysWritten(s.Motion, alwaysOne))));
        }

        // What a motion writes at any parameter values. A Direct tree's child can stand at 0 unless its weight is always 1.
        internal static HashSet<EditorCurveBinding> AlwaysWritten(VirtualMotion motion, Func<string, bool> alwaysOne)
        {
            if (motion is VirtualClip clip) return new HashSet<EditorCurveBinding>(Bindings(clip));
            if (!(motion is VirtualBlendTree tree) || tree.Children.Count == 0) return new HashSet<EditorCurveBinding>();
            if (tree.BlendType == BlendTreeType.Direct)
                return new HashSet<EditorCurveBinding>(tree.Children.Where(c => DirectTrees.IsSum(tree) && alwaysOne(c.DirectBlendParameter)).SelectMany(c => AlwaysWritten(c.Motion, alwaysOne)));
            return tree.Children.Select(c => AlwaysWritten(c.Motion, alwaysOne)).Aggregate((a, b) => { a.IntersectWith(b); return a; });
        }

        internal static List<VirtualState> States(VirtualLayer layer) =>
            layer?.StateMachine == null ? new List<VirtualState>() : layer.StateMachine.AllReachableNodes().OfType<VirtualState>().ToList();

        private static bool Constant(VirtualClip clip)
        {
            if (clip.IsMarkerClip) return false;
            foreach (var binding in clip.GetFloatCurveBindings())
            {
                if (!CurveFacts.HoldsOneValue(clip.GetFloatCurve(binding)?.keys)) return false;
            }
            // Object curves (material and mesh swaps) inside a Direct blend tree are not covered by the side-by-side test.
            return !clip.GetObjectCurveBindings().Any();
        }

        // A synced layer plays its source's states, each with its own motion where it overrides one.
        internal static HashSet<EditorCurveBinding> Bindings(VirtualLayer layer, IEnumerable<VirtualLayer> siblings)
        {
            var set = Bindings(layer);
            if (layer.SyncedLayerIndex < 0) return set;
            var source = siblings.FirstOrDefault(s => s.VirtualLayerIndex == layer.SyncedLayerIndex);
            if (source != null) set.UnionWith(Bindings(source));
            foreach (var clip in layer.SyncedLayerMotionOverrides.Values.Where(m => m != null).SelectMany(m => m.AllReachableNodes()).OfType<VirtualClip>()) set.UnionWith(Bindings(clip));
            return set;
        }

        private static HashSet<EditorCurveBinding> Bindings(VirtualLayer layer)
        {
            var set = new HashSet<EditorCurveBinding>();
            if (layer.StateMachine == null) return set;
            foreach (var clip in layer.StateMachine.AllReachableNodes().OfType<VirtualClip>()) set.UnionWith(Bindings(clip));
            return set;
        }

        // Stands for the muscles of a pose VRChat plays itself: it does so for the SDK's proxy clips, which NDMF gives no curves.
        private static readonly EditorCurveBinding OwnPose = EditorCurveBinding.FloatCurve("", typeof(Animator), "");

        private static IEnumerable<EditorCurveBinding> Bindings(VirtualClip clip) =>
            clip.IsMarkerClip ? new[] { OwnPose } : clip.GetFloatCurveBindings().Select(Whole).Concat(clip.GetObjectCurveBindings());

        // What a new clip can take over. The curve of a script file that now holds another class animates nothing, and NDMF throws on writing it when
        // that class is no Unity object.
        private static IEnumerable<EditorCurveBinding> Writable(VirtualClip clip) =>
            clip.GetFloatCurveBindings().Where(b => typeof(UnityEngine.Object).IsAssignableFrom(b.type));

        // Unity animates a Transform's position, rotation (Euler or quaternion alike) and scale as one value each: a layer writing position x owns
        // the whole position, so x and y in two layers overlap.
        internal static EditorCurveBinding Whole(EditorCurveBinding binding)
        {
            if (binding.type != typeof(Transform)) return binding;
            string p = binding.propertyName ?? "";
            string whole = p.StartsWith("m_LocalPosition", StringComparison.Ordinal) ? "position" : p.StartsWith("m_LocalScale", StringComparison.Ordinal) ? "scale" :
                p.StartsWith("m_LocalRotation", StringComparison.Ordinal) || p.StartsWith("localEuler", StringComparison.Ordinal) ? "rotation" : p;
            return EditorCurveBinding.FloatCurve(binding.path, typeof(Transform), whole);
        }
    }

    internal static class CurveFacts
    {
        // Keeps the value level into or out of a key: zero, or stepped (Unity writes stepped keys as +Infinity).
        internal static bool Flat(float tangent) => tangent == 0 || float.IsPositiveInfinity(tangent);

        // Every key equal to the first (Equals) with flat or stepped tangents; a finite slope would bulge between keys.
        internal static bool HoldsOneValue(Keyframe[] keys) =>
            keys != null && keys.Length > 0 &&
            (keys.Length == 1 || keys.All(k => k.value.Equals(keys[0].value) && Flat(k.inTangent) && Flat(k.outTangent)));
    }
}
