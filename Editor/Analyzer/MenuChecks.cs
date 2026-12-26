using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer
{
    // Step 3: menu structure, objects that start differently in game, synced-bit budget.
    internal static partial class AvatarAnalyzer
    {
        // VRChat's limit for synced expression parameters.
        internal const int SyncLimit = 256;

        private static readonly Dictionary<string, (Severity Severity, Func<int, string> Title, string Detail, string Fix)> MenuKinds = new Dictionary<string, (Severity, Func<int, string>, string, string)>
        {
            { "full", (Severity.Broken, n => N(n, "menu", "has", "have") + " more than " + MenuLimit + " controls", "VRChat only shows the first " + MenuLimit + " controls on a page, so the rest can't be reached",
                "Move the extra controls into a submenu, so each page has " + MenuLimit + " or fewer.") },
            { "empty", (Severity.Broken, n => N(n, "submenu button", "opens", "open") + " nothing", "No submenu is set on them, so pressing them does nothing", "Pick the submenu each button should open, or remove the button.") },
            { "loop", (Severity.WorthChecking, n => N(n, "submenu", "opens", "open") + " a menu above " + (n == 1 ? "it" : "them"), "They lead back to a menu that's already open, which is confusing to use and usually a mistake",
                "Point each one at the submenu you meant.") },
            { "nothing", (Severity.WorthChecking, n => N(n, "puppet control", "has", "have") + " no rotation or axis parameter", "A radial or axis puppet without a rotation or axis parameter does nothing when you move it", "Pick the parameter each puppet should change, or remove it.") },
        };

        private static void MenuStructure(Avatar avatar, List<Finding> findings)
        {
            foreach (var group in avatar.MenuIssues.GroupBy(i => i.Kind))
            {
                var kind = MenuKinds[group.Key];
                var places = group.Select(i => i.Path).Distinct().ToList();
                findings.Add(new Finding
                {
                    Severity = kind.Severity, Key = "menus|" + group.Key, Target = group.First().Menu,
                    Title = kind.Title(places.Count),
                    Detail = kind.Detail + ":\n" + string.Join("\n", places.Take(8).Select(p => "• " + p)) + (places.Count > 8 ? "\n• and " + (places.Count - 8) + " more" : ""),
                    Fix = kind.Fix,
                    Identity = string.Join("\n", places)
                });
            }
            int bits = avatar.SyncedBits;
            if (bits > SyncLimit)
                findings.Add(new Finding
                {
                    Severity = Severity.Broken, Key = "budget", Target = avatar.ExpressionAsset,
                    Title = "Too many synced parameters: " + bits + " of " + SyncLimit + " bits",
                    Detail = "VRChat won't upload an avatar over the limit. A Bool costs 1 bit; an Int or Float costs 8" + (avatar.Expressions.Any(e => e.Synced && e.Type != AnimatorControllerParameterType.Bool && e.Bits != 8) ? " unless you set fewer" : "") + ".",
                    Fix = "Untick Synced on parameters only you need to see (local-only effects), remove ones nothing uses, or combine groups of Bools into one Int."
                });
        }

        // Built-ins that are not 0 for the wearer when an avatar loads in standing.
        internal static readonly Dictionary<string, float> AtLoad = new Dictionary<string, float>(StringComparer.Ordinal)
        {
            { "IsLocal", 1 }, { "Grounded", 1 }, { "Upright", 1 }, { "TrackingType", 3 }, { "AvatarVersion", 3 }, { "ScaleFactor", 1 }, { "ScaleFactorInverse", 1 }, { "EyeHeightAsMeters", 1.6f },
        };

        // Objects whose on/off state at start differs between game and scene. VRChat starts every layer in its default state, each parameter at its
        // Expression Parameters default (else the animator's), so a layer whose start (Entry, then one transition at most) plays a clip setting an
        // object on or off decides how it first appears. Judged as authored, for state machines whose start plays a plain clip; the highest layer
        // writing an object wins.
        private static void StartStates(Avatar avatar, List<Finding> findings)
        {
            var fx = avatar.Playables.FirstOrDefault(p => p.Name == "FX");
            if (fx == null || fx.Runtime != fx.Controller) return; // An Animator Override Controller plays other clips than the states name.
            var values = new Dictionary<string, float>(StringComparer.Ordinal);
            foreach (var p in fx.Controller.parameters) // A text merge can leave a name twice.
                values[p.name] = p.type == AnimatorControllerParameterType.Float ? p.defaultFloat : p.type == AnimatorControllerParameterType.Int ? p.defaultInt : p.defaultBool ? 1f : 0f;
            foreach (var p in AtLoad) values[p.Key] = p.Value;
            foreach (var e in avatar.Expressions) values[e.Name] = e.Default;
            bool Fires(AnimatorTransitionBase t) => t && !t.mute && t.conditions.All(c => Holds(c, values));
            // First Entry transition that fires, else the default state; null: sub-state machine.
            AnimatorState Enter(AnimatorStateMachine machine)
            {
                var entry = machine.entryTransitions.FirstOrDefault(Fires);
                return entry ? entry.destinationState : machine.defaultState;
            }
            var starts = new Dictionary<GameObject, (bool On, string Layer)>();
            var layers = fx.Controller.layers;
            var played = layers.Select(l => l.syncedLayerIndex >= 0 && l.syncedLayerIndex < layers.Length
                ? ControllerWalk.States(layers[l.syncedLayerIndex].stateMachine).Select(s => (s.Item2.writeDefaultValues, Motion: l.GetOverrideMotion(s.Item2))).ToList()
                : ControllerWalk.States(l.stateMachine).Select(s => (s.Item2.writeDefaultValues, Motion: s.Item2.motion)).ToList()).ToList();
            var toggled = new Dictionary<AnimationClip, HashSet<GameObject>>();
            HashSet<GameObject> Toggled(AnimationClip clip)
            {
                if (!toggled.TryGetValue(clip, out var objects))
                    toggled[clip] = objects = new HashSet<GameObject>(AnimationUtility.GetCurveBindings(clip).Where(b => b.type == typeof(GameObject) && b.propertyName == "m_IsActive")
                        .SelectMany(b => AvatarAnalysis.Resolve(avatar.Root.transform, b.path)).Select(t => t.gameObject));
                return objects;
            }
            bool Animates(Motion motion, GameObject o) => motion is AnimationClip clip ? Toggled(clip).Contains(o) : motion is BlendTree tree && tree.children.Any(c => Animates(c.motion, o));
            // Start not known, and this layer wins over those below for every object it may set.
            void Unknown(IEnumerable<Motion> motions)
            {
                foreach (var o in starts.Keys.Where(o => motions.Any(m => Animates(m, o))).ToList()) starts.Remove(o);
            }
            for (int i = 0; i < layers.Length; i++)
            {
                if (i > 0 && layers[i].defaultWeight == 0) continue;
                var machine = layers[i].stateMachine;
                var state = layers[i].syncedLayerIndex >= 0 || !machine ? null : Enter(machine);
                if (!state) { Unknown(played[i].Select(s => s.Motion)); continue; }
                // One step on: an Any State or state transition that fires (an exit goes back through Entry). Unity ignores one with no conditions
                // and no exit time.
                var next = machine.anyStateTransitions.Concat(state.transitions)
                    .FirstOrDefault(t => Fires(t) && !Ignored(t) && (t.destinationState || t.isExit));
                if (next) state = next.isExit ? Enter(machine) : next.destinationState;
                if (!state) { Unknown(played[i].Select(s => s.Motion)); continue; }
                if (!(state.motion is AnimationClip clip)) { Unknown(new[] { state.motion }); continue; }
                foreach (var binding in AnimationUtility.GetCurveBindings(clip).Where(b => b.type == typeof(GameObject) && b.propertyName == "m_IsActive"))
                {
                    var target = binding.path.Length == 0 ? null : AvatarAnalysis.Resolve(avatar.Root.transform, binding.path).FirstOrDefault();
                    var curve = AnimationUtility.GetEditorCurve(clip, binding);
                    // Constant curves only: one that changes (a blink, a fade) does not say how the object sits.
                    if (!target || curve == null || curve.length == 0) continue;
                    if (curve.keys.All(k => k.value >= .5f == curve.keys[0].value >= .5f)) starts[target.gameObject] = (curve.keys[0].value >= .5f, layers[i].name);
                    else starts.Remove(target.gameObject);
                }
            }
            var different = starts.Where(s => s.Key.activeSelf != s.Value.On).OrderBy(s => s.Key.name, StringComparer.Ordinal).ToList();
            if (different.Count == 0) return;
            // With Write Defaults on, a state without its own curve for an object gives it the scene's on or off. A toggle that comes back on that
            // way would stay off for good once the scene says off: not offered to Match. Every clip of a tree must hold the curve, and a Direct tree
            // can weigh all its clips 0.
            bool Decides(Motion motion, GameObject o) => motion is AnimationClip clip ? Toggled(clip).Contains(o)
                : motion is BlendTree tree && tree.blendType != BlendTreeType.Direct && tree.children.Length > 0 && tree.children.All(c => Decides(c.motion, o));
            var needScene = different.Select(s => s.Key).Where(o => played.Any(states => states.Any(s => Animates(s.Motion, o)) && states.Any(s => s.writeDefaultValues && !Decides(s.Motion, o)))).ToList();
            var free = different.Where(s => !needScene.Contains(s.Key)).ToList();
            findings.Add(new Finding
            {
                Severity = Severity.WorthChecking, Key = "start|FX", Playable = "FX", Target = different[0].Key,
                Title = N(different.Count, "object", "starts", "start") + " differently in game than in your scene",
                Detail = "In game, each toggle starts from its parameter's default value, which doesn't match what you see in Unity:\n" +
                    string.Join("\n", different.Take(8).Select(s => "• " + s.Key.name + ": " + (s.Value.On ? "on" : "off") + " in game, " + (s.Value.On ? "off" : "on") + " in the scene (layer \"" + s.Value.Layer + "\")")) +
                    (different.Count > 8 ? "\n• and " + (different.Count - 8) + " more" : "") +
                    (avatar.Expressions.Any(e => e.Saved) ? "\nToggles set to Saved start from your last choice instead, so for those this only applies the first time." : ""),
                Fix = (free.Count > 0 ? "Decide which is right. To match the game, turn the object on or off in the scene. To match the scene, change the parameter's default in Expression Parameters."
                        : "Change the parameter's default in Expression Parameters.") +
                    (needScene.Count > 0 ? " Leave " + Join(needScene.Select(o => o.name).ToList(), 6) + " as " + (needScene.Count == 1 ? "it is" : "they are") +
                        " in the scene: with Write Defaults on, a state of the toggle that doesn't set the object uses the scene's on or off, so changing it there can break the toggle." : ""),
                Data = free.Count > 0 ? new Fixes.StartStates { Objects = free.Select(s => (s.Key, s.Value.On)).ToList() } : null,
                Identity = string.Join("\n", different.Select(s => AnimationUtility.CalculateTransformPath(s.Key.transform, avatar.Root.transform) + " " + s.Value.On))
            });
        }

        // Unity never takes it ("needs at least one condition or an Exit Time to be valid").
        internal static bool Ignored(AnimatorStateTransition transition) =>
            transition && !transition.mute && !transition.hasExitTime && transition.conditions.Length == 0;

        private static bool Holds(AnimatorCondition condition, Dictionary<string, float> values)
        {
            values.TryGetValue(condition.parameter, out float v); // Missing parameter reads 0 here; check 1 reports it.
            switch (condition.mode)
            {
                case AnimatorConditionMode.If: return v != 0;
                case AnimatorConditionMode.IfNot: return v == 0;
                case AnimatorConditionMode.Greater: return v > condition.threshold;
                case AnimatorConditionMode.Less: return v < condition.threshold;
                case AnimatorConditionMode.Equals: return v == condition.threshold;
                case AnimatorConditionMode.NotEqual: return v != condition.threshold;
                default: return false; // Triggers start unset.
            }
        }
    }
}
