using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Removes animator parameters nothing else on the avatar mentions: no transition condition, blend tree, state speed/time/offset/mirror parameter,
    // state machine behaviour (read field by field), animation curve, expressions menu control or component field (contacts, PhysBones by prefix,
    // anything else). Also, per controller, declared VRChat built-ins it never reads itself (see Run).
    // Stay: outputs of the descriptor's native face tracking ForwardToAnimator behaviours (VRChat writes them at runtime); all expression parameters
    // (OSC apps can read and write them, and VRChat syncs PC and Android uploads by list position).
    // Fail closed, nothing changes: a controller or menu cannot be read, or the avatar carries an Udon-named or d4rk Fighting Actions component (both
    // read parameters through assets this scan cannot see).
    internal static class ParameterCleaner
    {
        // Names: parameters nothing reads. IdleBuiltIns: declarations of VRChat's own parameters that only other controllers read.
        internal sealed class Result { public int IdleBuiltIns; public List<string> Names = new List<string>(); }

        // Parameter readers this scan cannot see (see the class doc); fail closed. Udon: type name contains "Udon" (the SDK UdonBehaviour), or
        // derived from UdonSharpBehaviour, whose author-named types carry no "Udon" until the UdonSharp build converts them. d4rk Fighting Actions
        // declares/injects its parameters at the SDK stage, after NDMF; d4rk's live components are in the GLOBAL namespace, so match the type name,
        // never namespace alone.
        private static bool InvisibleReader(Component component)
        {
            var type = component.GetType();
            string full = type.FullName ?? string.Empty;
            if (full.IndexOf("Udon", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            for (var baseType = type.BaseType; baseType != null && baseType != typeof(Component); baseType = baseType.BaseType)
                if ((baseType.FullName ?? string.Empty).IndexOf("UdonSharp", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return RivalState.ReadsParametersOutsideTheScan(type);
        }

        internal static bool HasInvisibleReaders(GameObject root)
        {
            // Tools that have not built yet can still add a blend tree or controller with names not shown here. VRChat's own components (stations,
            // the descriptor) are read elsewhere. VRCFury has built or never will: while it still has to, the animation is incomplete and nobody
            // asks.
            bool BringsAnimation(Component c) => c is MonoBehaviour && c.GetType().FullName?.StartsWith("VRC.", StringComparison.Ordinal) != true && !RivalState.WiresAtUpload(c.GetType()) &&
                References.In(c).Any(field => field.objectReferenceValue is UnityEditor.Animations.BlendTree || field.objectReferenceValue is RuntimeAnimatorController);
            return root.GetComponentsInChildren<Component>(true).Any(c => c && !(c is Transform) && (InvisibleReader(c) || BringsAnimation(c)));
        }

        internal static Result Run(GameObject root, IEnumerable<VirtualAnimatorController> controllers, AvatarAnalysis analysis)
        {
            var result = new Result();
            if (!analysis.Complete) return result;
            var list = controllers.Where(c => c != null).ToList();
            var descriptor = Descriptor.Of(root);
            if (!descriptor) return result;

            var used = Readers(root, list, analysis);
            if (used == null) return result;
            foreach (var component in root.GetComponentsInChildren<Component>(true))
            {
                if (!component || component == descriptor || component is Transform) continue;
                // Sent to apps over OSC, so a declared one may be used without anything here reading it.
                if (WrittenPrefix(component) is string prefix) used.Add(prefix + "*"); // Matched by prefix below.
                Strings(component, used);
            }
            var prefixes = used.Where(u => u.EndsWith("_*", StringComparison.Ordinal)).Select(u => u.Substring(0, u.Length - 1)).ToList();
            bool Used(string name) => used.Contains(name) || prefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal));

            foreach (var controller in list)
            {
                var unused = controller.Parameters.Keys.Where(name => !Used(name)).ToList();
                if (unused.Count == 0) continue;
                controller.Parameters = controller.Parameters.RemoveRange(unused);
                result.Names.AddRange(unused);
            }

            // VRChat writes built-ins into every Animator that declares one, and parameters are per Animator: one this controller never reads
            // (condition, tree, behaviour field, curve in its own clips) is useless in it even when another controller reads the name. So only this
            // controller's declaration goes. Built-ins no controller reads went above.
            foreach (var controller in list)
            {
                var reads = GraphReads(new[] { controller });
                if (reads == null) continue;
                var idle = controller.Parameters.Keys.Where(name => BuiltIn.Contains(name) && !reads.Contains(name)).ToList();
                if (idle.Count == 0) continue;
                controller.Parameters = controller.Parameters.RemoveRange(idle);
                result.IdleBuiltIns += idle.Count;
            }

            result.Names = result.Names.Distinct().ToList();
            return result;
        }

        // Written into the Animator at runtime by VRChat's native face tracking (the descriptor's ForwardToAnimator behaviours). Nothing in
        // animators, menus or components mentions them (this cleaner skips the descriptor's own fields), yet they hold live values and FT add-ons
        // validate their presence: never dead. By reflection, so SDKs without face tracking work.
        internal static HashSet<string> NativeForwardedParameters(Component descriptor)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            object Field(object instance, string name) => instance?.GetType().GetField(name)?.GetValue(instance);
            if (!(Field(descriptor, "enableFaceTracking") is bool enabled) || !enabled) return names;
            if (Field(descriptor, "faceTrackingParameterBehaviors") is System.Collections.IEnumerable behaviours)
                foreach (var behaviour in behaviours)
                    if (Field(behaviour, "targetMode")?.ToString() == "ForwardToAnimator" &&
                        Field(behaviour, "outputParameterName") is string output && !string.IsNullOrEmpty(output))
                        names.Add(output);
            return names;
        }

        // Prefix of the values this component writes into the animator: a PhysBone's _Angle and _IsGrabbed, a contact receiver's _SenderType and
        // _ProximitySpeed, a raycast's _Hit and _Distance. Null when it writes none.
        internal static string WrittenPrefix(Component component)
        {
            string type = component.GetType().Name;
            if (type != "VRCPhysBone" && type != "VRCContactReceiver" && type != "VRCRaycast") return null;
            using (var serialized = new SerializedObject(component))
            {
                string name = (serialized.FindProperty("parameter") ?? serialized.FindProperty("Parameter"))?.stringValue;
                return string.IsNullOrEmpty(name) ? null : name + "_";
            }
        }

        // Every parameter name something besides the avatar's components can read: AnimatorReads, native face tracking, controllers of other
        // components. Null when unknowable (fail closed): Udon programs keep names in their program assets, and d4rk Fighting Actions declares
        // parameters and injects states at the SDK stage, after NDMF, so "unread" here proves nothing.
        internal static HashSet<string> Readers(GameObject root, IEnumerable<VirtualAnimatorController> controllers, AvatarAnalysis analysis)
        {
            if (HasInvisibleReaders(root)) return null;
            var used = AnimatorReads(root, controllers, analysis);
            if (used == null) return null;
            used.UnionWith(NativeForwardedParameters(Descriptor.Of(root)));
            OtherControllers.Names(root, used);
            return used;
        }

        // Names in the avatar's expression parameters: empty without such an asset, null when it cannot be read.
        internal static List<string> Declared(GameObject root)
        {
            var names = new List<string>();
            var expressions = Descriptor.Parameters(root);
            if (!expressions) return names;
            using (var serialized = new SerializedObject(expressions))
            {
                var parameters = serialized.FindProperty("parameters");
                if (parameters == null) return null;
                for (int i = 0; i < parameters.arraySize; i++) names.Add(parameters.GetArrayElementAtIndex(i).FindPropertyRelative("name").stringValue);
            }
            return names;
        }

        // Read by animators and menu: transition conditions, blend trees, state parameters, behaviour fields (synced layer overrides too), Animator
        // curves, menu controls. Not component fields. Null when a controller or the menu cannot be read.
        private static HashSet<string> AnimatorReads(GameObject root, IEnumerable<VirtualAnimatorController> controllers, AvatarAnalysis analysis)
        {
            if (!Descriptor.Of(root)) return null;
            var used = GraphReads(controllers);
            if (used == null) return null;
            foreach (var binding in analysis.Bindings.Where(b => b.Curve.type == typeof(Animator))) used.Add(binding.Property);

            var menu = Descriptor.Menu(root);
            if (menu && !MenuStrings(menu, used, new HashSet<Object>())) return null;
            return used;
        }

        // Read by the controllers themselves: transition conditions, blend trees, state parameters, Animator curves, behaviour fields (synced layer
        // overrides too). Null when a graph cannot be walked.
        private static HashSet<string> GraphReads(IEnumerable<VirtualAnimatorController> controllers)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (var controller in controllers.Where(c => c != null))
                {
                    foreach (var node in controller.AllReachableNodes()) used.UnionWith(Names(node));
                    foreach (var behaviour in AnimatorLayerMerger.AllBehaviours(controller)) Strings(behaviour, used);
                }
            }
            catch (Exception) { return null; }
            return used;
        }

        // What a transition, blend tree or state reads by itself, and what a clip animates. Without what behaviours name.
        internal static IEnumerable<string> Names(VirtualNode node)
        {
            var names = node is VirtualTransitionBase transition ? transition.Conditions.Select(c => c.parameter)
                : node is VirtualBlendTree tree ? tree.Children.Select(c => c.DirectBlendParameter).Append(tree.BlendParameter).Append(tree.BlendParameterY)
                : node is VirtualState state ? new[] { state.SpeedParameter, state.TimeParameter, state.CycleOffsetParameter, state.MirrorParameter }
                : node is VirtualClip clip ? clip.GetFloatCurveBindings().Where(b => b.type == typeof(Animator)).Select(b => b.propertyName)
                : Enumerable.Empty<string>();
            return names.Where(name => name != null);
        }

        // VRChat or OSC may read these whatever the animators do, so drivers writing them stay.
        internal static readonly HashSet<string> BuiltIn = new HashSet<string>(StringComparer.Ordinal)
        {
            "IsLocal", "PreviewMode", "Viseme", "Voice", "GestureLeft", "GestureRight", "GestureLeftWeight", "GestureRightWeight",
            "AngularY", "VelocityX", "VelocityY", "VelocityZ", "VelocityMagnitude", "Upright", "Grounded", "Seated", "AFK",
            "TrackingType", "VRMode", "MuteSelf", "InStation", "Earmuffs", "IsOnFriendsList", "AvatarVersion", "IsAnimatorEnabled",
            "ScaleModified", "ScaleFactor", "ScaleFactorInverse", "EyeHeightAsMeters", "EyeHeightAsPercent", "VRCEmote",
            "VRCFaceBlendH", "VRCFaceBlendV"
        };

        // Removes driver entries that Set, Add or Copy into a parameter nothing reads: no transition, blend tree, state parameter, other behaviour
        // field (a Copy source counts), animation curve, menu control or component field, and neither an expression parameter (OSC and sync can read
        // those) nor a VRChat built-in. Emptied drivers go, so a toggle layer that only carried one can fold. Random entries stay (they draw from the
        // shared random sequence). Drivers in synced layer overrides are read, not changed. Repeats until stable: a removed Copy entry no longer
        // reads its source.
        // forApps: outputs of contacts and PhysBones stay for apps outside VRChat (Keep Parameters for OSC Apps). What a known app reads stays
        // without it (OscApps).
        // Fail-closed like Run(): a parameter only an Udon program asset or a d4rk Fighting Actions state reads looks dead here but is not.
        internal static int RemoveDeadDrivers(GameObject root, IEnumerable<VirtualAnimatorController> controllers, AvatarAnalysis analysis, bool forApps)
        {
            if (!analysis.Complete) return 0;
            if (HasInvisibleReaders(root)) return 0;
            var list = controllers.Where(c => c != null).ToList();
            var descriptor = Descriptor.Of(root);
            if (!descriptor) return 0;
            var keep = new HashSet<string>(BuiltIn, StringComparer.Ordinal);
            var menu = Descriptor.Menu(root);
            var declared = Declared(root);
            if (declared == null) return 0;
            keep.UnionWith(declared);
            OtherControllers.Names(root, keep);
            int removed = 0;
            for (int round = 0; round < 8; round++)
            {
                var read = new HashSet<string>(keep, StringComparer.Ordinal);
                var owners = new List<(Func<ImmutableList<StateMachineBehaviour>> Get, Action<ImmutableList<StateMachineBehaviour>> Set)>();
                try
                {
                    foreach (var node in list.SelectMany(c => c.AllReachableNodes()))
                    {
                        read.UnionWith(Names(node));
                        if (node is VirtualState state) owners.Add((() => state.Behaviours, b => state.Behaviours = b));
                        else if (node is VirtualStateMachine machine) owners.Add((() => machine.Behaviours, b => machine.Behaviours = b));
                    }
                    foreach (var behaviour in owners.SelectMany(o => o.Get())) Reads(behaviour, read);
                }
                catch (Exception) { return removed; }
                foreach (var behaviour in list.SelectMany(c => c.Layers).SelectMany(l => l.SyncedLayerBehaviourOverrides.Values.SelectMany(v => v)))
                    Strings(behaviour, read);
                foreach (var binding in analysis.Bindings.Where(b => b.Curve.type == typeof(Animator))) read.Add(binding.Property);
                foreach (var component in root.GetComponentsInChildren<Component>(true))
                {
                    if (!component || component == descriptor || component is Transform) continue;
                    // Matched by prefix below. What a contact or PhysBone sends counts as read only when kept for apps.
                    if ((forApps || component.GetType().Name == "VRCRaycast") && WrittenPrefix(component) is string prefix) read.Add(prefix + "*");
                    Strings(component, read);
                }
                if (menu && !MenuStrings(menu, read, new HashSet<Object>())) return removed;
                var prefixes = read.Where(u => u != null && u.EndsWith("_*", StringComparison.Ordinal)).Select(u => u.Substring(0, u.Length - 1)).ToList();
                bool Read(string name) => read.Contains(name) || OscApps.Reads(name) || prefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal));

                int before = removed;
                foreach (var (get, set) in owners)
                {
                    var behaviours = get();
                    var kept = behaviours.Where(b => !(IsDriver(b) && Strip(b, Read, ref removed))).ToImmutableList();
                    if (kept.Count != behaviours.Count) set(kept);
                }
                if (removed == before) break;
            }
            return removed;
        }

        private static bool IsDriver(StateMachineBehaviour behaviour) => behaviour && behaviour.GetType().Name == "VRCAvatarParameterDriver";

        // True when nothing is left, so the driver itself can go.
        private static bool Strip(StateMachineBehaviour driver, Func<string, bool> read, ref int removed)
        {
            using (var serialized = new SerializedObject(driver))
            {
                var parameters = serialized.FindProperty("parameters");
                if (parameters == null) return false;
                for (int i = parameters.arraySize - 1; i >= 0; i--)
                {
                    var entry = parameters.GetArrayElementAtIndex(i);
                    var type = entry.FindPropertyRelative("type");
                    string name = entry.FindPropertyRelative("name")?.stringValue;
                    if (type == null || type.enumValueIndex == 2 || string.IsNullOrEmpty(name) || read(name)) continue; // 2: Random.
                    parameters.DeleteArrayElementAtIndex(i);
                    removed++;
                }
                serialized.ApplyModifiedPropertiesWithoutUndo();
                return parameters.arraySize == 0;
            }
        }

        // Every string field, except the parameters a driver writes (its entries' "name").
        private static void Reads(StateMachineBehaviour behaviour, HashSet<string> into)
        {
            bool Written(string path) => path.StartsWith("parameters.Array.data[", StringComparison.Ordinal) && path.EndsWith("].name", StringComparison.Ordinal);
            Strings(behaviour, into, IsDriver(behaviour) ? Written : (Func<string, bool>)null);
        }

        // leaveOut: by the field's path.
        internal static void Strings(Object target, HashSet<string> into, Func<string, bool> leaveOut = null)
        {
            if (!target) return;
            using (var serialized = new SerializedObject(target))
            {
                var iterator = serialized.GetIterator();
                while (iterator.Next(true))
                    if (iterator.propertyType == SerializedPropertyType.String && !string.IsNullOrEmpty(iterator.stringValue) && leaveOut?.Invoke(iterator.propertyPath) != true)
                        into.Add(iterator.stringValue);
            }
        }

        // Submenus too; false when a menu cannot be read.
        private static bool MenuStrings(Object menu, HashSet<string> into, HashSet<Object> seen)
        {
            if (!seen.Add(menu)) return true;
            using (var serialized = new SerializedObject(menu))
            {
                var controls = serialized.FindProperty("controls");
                if (controls == null) return false;
                Strings(menu, into);
                for (int i = 0; i < controls.arraySize; i++)
                {
                    var sub = controls.GetArrayElementAtIndex(i).FindPropertyRelative("subMenu")?.objectReferenceValue;
                    if (sub && !MenuStrings(sub, into, seen)) return false;
                }
            }
            return true;
        }
    }
}
