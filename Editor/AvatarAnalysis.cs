using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Read-only model, shared by every pass that needs a safety proof: what can change on the build avatar at runtime and what refers to what. A
    // snapshot: rebuild after changing the hierarchy, components or controllers.
    // - Animation: every binding of every clip reachable from NDMF's controllers (VRChat playable layers, other Animators) and legacy Animation
    //   components, resolved to the objects it drives. Unity binds by path from the animator's object; a path matching nothing animates nothing, one
    //   matching several same-named siblings is treated as animating all. Platform marker clips stand for proxy motions.
    // - Implicit animation: VRChat drives visemes, eyelid blend shapes, eye and jaw bones without clips.
    // - References: every serialized object reference held by a component, to tell whether anything else uses an object.
    // - Transform motion: transforms whose local pose can change (animated, humanoid, PhysBone chains, constrained, eye and jaw bones).
    // Complete is false when any animation could not be read; passes must then treat everything as animated.
    internal sealed class AvatarAnalysis
    {
        internal sealed class Binding
        {
            public EditorCurveBinding Curve;
            public Object Target;           // The GameObject (for GameObject bindings) or component the curve drives.
            public Object[] Values;         // Object-curve keyframe values; null for float curves.
            public Transform Owner;         // The object the clip's paths start from.
            public bool Legacy;             // Clip Arclight cannot rewrite: a legacy Animation component's, or one of OtherControllers.
            public AnimationCurve FloatCurve; // Null for object curves.
            public int Clip;                // Clip id within this analysis (with Owner: one curve source).
            public bool Summed;             // Its value adds to others, or may: additive layer or playable, or a non-normalized Direct tree.
            public bool Fixed;              // Its clip must stay as is: legacy, played by several objects, or in the late stage not made by this build.
            public string ClipKey => Owner.GetInstanceID() + "/" + Clip;
            public string Property => Curve.propertyName ?? "";
        }

        public readonly GameObject Root;
        public bool Complete { get; private set; } = true;
        // What the user can do when not Complete.
        internal string Advice { get; private set; } = "The Console has the exception. If it keeps happening, please report it with the avatar's setup.";
        public readonly List<Binding> Bindings = new List<Binding>();
        // Every (owner, path) a curve uses, paths that name nothing included.
        internal readonly HashSet<(Transform Owner, string Path)> CurvePaths = new HashSet<(Transform Owner, string Path)>();
        // Every one an avatar mask names.
        internal readonly HashSet<(Transform Owner, string Path, object Mask)> MaskPaths = new HashSet<(Transform Owner, string Path, object Mask)>();
        private readonly Dictionary<Object, List<Binding>> byTarget = new Dictionary<Object, List<Binding>>();
        private readonly Dictionary<Object, HashSet<Component>> referencedBy = new Dictionary<Object, HashSet<Component>>();
        private readonly Dictionary<Component, List<Object>> referencesFrom = new Dictionary<Component, List<Object>>();
        private readonly Dictionary<SkinnedMeshRenderer, HashSet<string>> implicitBlendShapes = new Dictionary<SkinnedMeshRenderer, HashSet<string>>();
        // faceTrackingMeshes while enableFaceTracking is on. Face-tracking stacks (FermataFT) validate after the build that every blend shape an
        // animation binds there still exists: baking a bound shape fails their build even though the curve would be inert.
        private readonly HashSet<SkinnedMeshRenderer> faceTrackingRenderers = new HashSet<SkinnedMeshRenderer>();
        private readonly HashSet<string> faceTrackingNames = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<Transform> movingLocally = new HashSet<Transform>();
        private readonly HashSet<Transform> scaling = new HashSet<Transform>();
        private readonly HashSet<Transform> rescaled = new HashSet<Transform>(); // By a scale constraint.
        private readonly HashSet<Transform> otherMotion = new HashSet<Transform>();
        private readonly Dictionary<Transform, List<Component>> physBonesMoving = new Dictionary<Transform, List<Component>>();
        private readonly Dictionary<object, int> clipIds = new Dictionary<object, int>();
        // Every transform the path can name. Memoized: passes re-resolve the same paths. The stage reads a new analysis after every change.
        private readonly Dictionary<(Transform Owner, string Path), List<Transform>> resolved = new Dictionary<(Transform Owner, string Path), List<Transform>>();

        internal readonly PhysBones PhysBones;

        private AvatarAnalysis(GameObject root) { Root = root; PhysBones = new PhysBones(root.GetComponentsInChildren<Component>(true)) { OtherRoots = p => Swapped(p, "rootTransform") }; }

        // Bones a humanoid Animator maps: it moves them, and VRChat reads some itself.
        internal static IEnumerable<Transform> HumanBones(Animator animator) => !animator.isHuman ? Enumerable.Empty<Transform>() :
            Enumerable.Range(0, (int)HumanBodyBones.LastBone).Select(b => animator.GetBoneTransform((HumanBodyBones)b)).Where(t => t);
        internal HashSet<Transform> Humanoid => new HashSet<Transform>(Root.GetComponentsInChildren<Animator>(true).SelectMany(HumanBones));

        // Through NDMF's controller context (activated and deactivated here).
        internal static AvatarAnalysis Build(BuildContext context) => BuildTimings.Analysis(() => BuildUntimed(context));

        private static AvatarAnalysis BuildUntimed(BuildContext context)
        {
            var analysis = new AvatarAnalysis(context.AvatarRootObject);
            try
            {
                IPlatformAnimatorBindings platform = null;
                ControllerCommit.Around(context, animation => { analysis.AddControllers(animation.Controllers); platform = animation.PlatformBindings; });
                analysis.AddProxyShapes(platform); // Only now: while the context is active the avatar's own controllers are empty.
            }
            catch (Exception e) { Debug.LogException(e); analysis.Complete = false; }
            analysis.Finish();
            return analysis;
        }

        // For the late stage and tests; keyed as in NDMF (an Animator, or a VRChat playable layer type). stays: clips nothing may change.
        internal static AvatarAnalysis Build(GameObject root, IEnumerable<KeyValuePair<object, VirtualAnimatorController>> controllers, Func<VirtualClip, bool> stays = null)
        {
            var analysis = new AvatarAnalysis(root);
            analysis.AddControllers(controllers, stays);
            analysis.Finish();
            return analysis;
        }

        private void AddControllers(IEnumerable<KeyValuePair<object, VirtualAnimatorController>> entries, Func<VirtualClip, bool> stays = null)
        {
            var controllers = entries.ToList();
            var trees = new DirectTrees(Root, controllers.Select(c => c.Value));
            var played = ControllerCommit.Played(Root, controllers);
            doubled = AnimatorLayerMerger.Doubled(played.Where(p => p.Key is Enum).Select(p => (p.Key.ToString(), p.Controller)).ToList(), trees.AlwaysOne);
            // A clip several objects play: a path names a different thing from each.
            var shared = new HashSet<VirtualClip>(played.SelectMany(p => p.Controller.AllReachableNodes().OfType<VirtualClip>().Select(clip => (Clip: clip, p.Owner)))
                .Distinct().GroupBy(p => p.Clip).Where(g => g.Count() > 1).Select(g => g.Key));
            foreach (var (key, owner, controller) in played)
            {
                var summed = Summed(key, controller, trees);
                MaskPaths.UnionWith(controller.Layers.Where(l => l.AvatarMask != null).SelectMany(l => l.AvatarMask.Elements.Keys.Select(path => (owner, path, (object)l.AvatarMask))));
                // A synced layer keeps its own behaviours for the states it shares.
                foreach (var behaviour in controller.Layers.SelectMany(l => l.SyncedLayerBehaviourOverrides.Values.SelectMany(v => v))) AddPlayAudio(owner, behaviour);
                foreach (var node in controller.AllReachableNodes())
                {
                    if (node is VirtualState state) foreach (var behaviour in state.Behaviours) AddPlayAudio(owner, behaviour);
                    if (node is VirtualStateMachine machine) foreach (var behaviour in machine.Behaviours) AddPlayAudio(owner, behaviour);
                    if (!(node is VirtualClip clip) || clip.IsMarkerClip) continue;
                    bool keep = shared.Contains(clip) || stays != null && stays(clip);
                    foreach (var curve in clip.GetFloatCurveBindings()) Add(owner, curve, null, clip, clip.GetFloatCurve(curve), summed: summed.Contains((clip, curve)), stays: keep);
                    foreach (var curve in clip.GetObjectCurveBindings())
                        Add(owner, curve, clip.GetObjectCurve(curve)?.Select(k => k.value).ToArray() ?? Array.Empty<Object>(), clip, summed: summed.Contains((clip, curve)), stays: keep);
                }
            }
        }

        // VRChat's proxy clips are opaque in a virtual controller, but a few drive blend shapes of a root mesh named Body (moods of the default FX
        // layer, closed eyes). Only shapes the mesh has count.
        private void AddProxyShapes(IPlatformAnimatorBindings platform)
        {
            foreach (var (key, controller, _) in platform.GetInnateControllers(Root))
                foreach (var clip in controller.animationClips.Where(c => c && platform.IsSpecialMotion(c)).Distinct())
                    foreach (var curve in AnimationUtility.GetCurveBindings(clip).Where(c => c.propertyName.StartsWith("blendShape.", StringComparison.Ordinal)))
                        foreach (var target in Resolved(key is Animator animator ? animator.transform : Root.transform, curve.path))
                        {
                            string shape = curve.propertyName.Substring("blendShape.".Length);
                            if (target.GetComponent<SkinnedMeshRenderer>() is var mesh && mesh && mesh.sharedMesh && mesh.sharedMesh.GetBlendShapeIndex(shape) >= 0) AddImplicit(mesh, shape);
                        }
        }

        // Sources a VRC Animator Play Audio behaviour can start (SourcePath, relative to the Animator's object). An unreadable or unresolved path
        // makes every source startable.
        private readonly HashSet<Transform> playAudioTargets = new HashSet<Transform>();
        private bool playAudioUnknown;
        private readonly HashSet<Object> playAudioClips = new HashSet<Object>();

        private void AddPlayAudio(Transform owner, StateMachineBehaviour behaviour)
        {
            if (!behaviour || behaviour.GetType().Name != "VRCAnimatorPlayAudio") return;
            if (behaviour.GetType().GetField("Clips")?.GetValue(behaviour) is AudioClip[] clips) playAudioClips.UnionWith(clips.Where(c => c));
            if (behaviour.GetType().GetField("SourcePath")?.GetValue(behaviour) is string path && (path.Length == 0 ? owner : owner.Find(path)) is Transform target && target)
                playAudioTargets.Add(target);
            else playAudioUnknown = true;
        }

        // Whether anything besides Play On Awake can start this source.
        internal bool CanStartAudio(AudioSource source) => !Complete || playAudioUnknown || playAudioTargets.Contains(source.transform);
        // Objects Play Audio behaviours name by path; null when one could not be resolved.
        internal IReadOnlyCollection<Transform> PlayAudioTargets => playAudioUnknown ? null : playAudioTargets;

        // All of an additive layer and of VRChat's Additive playable, and what a Direct tree adds up.
        private static HashSet<(VirtualClip, EditorCurveBinding)> Summed(object key, VirtualAnimatorController controller, DirectTrees trees)
        {
            var curves = new HashSet<(VirtualClip, EditorCurveBinding)>();
            bool additivePlayable = AnimationSnapshot.IsAdditivePlayableLayer(key);
            foreach (var layer in controller.Layers)
                foreach (var node in layer.AllReachableNodes())
                {
                    if ((additivePlayable || layer.BlendingMode == UnityEditor.Animations.AnimatorLayerBlendingMode.Additive) && node is VirtualClip clip)
                        curves.UnionWith(clip.GetFloatCurveBindings().Concat(clip.GetObjectCurveBindings()).Select(c => (clip, c)));
                    if (node is VirtualBlendTree tree && DirectTrees.IsSum(tree)) curves.UnionWith(trees.Adding(tree));
                }
            return curves;
        }

        // For an avatar whose animation could not be read; every query answers conservatively.
        internal static AvatarAnalysis Incomplete(GameObject root)
        {
            var analysis = new AvatarAnalysis(root) { Complete = false };
            analysis.Finish();
            return analysis;
        }

        private void Finish()
        {
            try
            {
                foreach (var animation in Root.GetComponentsInChildren<Animation>(true))
                    foreach (var clip in AnimationUtility.GetAnimationClips(animation.gameObject)) AddClip(animation.transform, clip, true);
                foreach (var controller in OtherControllers.Of(Root))
                {
                    foreach (var clip in controller.animationClips.Distinct()) AddClip(Root.transform, clip, true, summed: true);
                    if (!(OtherControllers.Base(controller) is var layered && layered)) continue;
                    foreach (var mask in layered.layers.Select(l => l.avatarMask).Where(m => m).Distinct())
                        MaskPaths.UnionWith(Enumerable.Range(0, mask.transformCount).Select(i => (Root.transform, mask.GetTransformPath(i), (object)mask)));
                    foreach (var behaviour in OtherControllers.Behaviours(layered)) AddPlayAudio(Root.transform, behaviour);
                }
            }
            catch (Exception e) { Debug.LogException(e); Complete = false; }
            if (Bindings.FirstOrDefault(b => OtherControllers.Swaps(b.Curve, b.Values)) is Binding swap)
            {
                Debug.LogWarning("Arclight Optimizer: an animation changes the Animator Controller of " + swap.Target.name + ". Arclight can't see what the new one animates, so it skips the steps that need to know.", swap.Target);
                if (Complete) Advice = "The Console names the object whose Animator Controller an animation changes. If you don't need that animation, remove it and these optimizations run again.";
                Complete = false;
            }
            ScanReferences();
            ScanImplicit();
            ScanMotion();
        }

        // Paths start at owner; legacy: see Binding.
        private void AddClip(Transform owner, AnimationClip clip, bool legacy, bool summed = false)
        {
            if (!clip) return;
            foreach (var curve in AnimationUtility.GetCurveBindings(clip)) Add(owner, curve, null, clip, AnimationUtility.GetEditorCurve(clip, curve), legacy, summed);
            foreach (var curve in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                Add(owner, curve, AnimationUtility.GetObjectReferenceCurve(clip, curve)?.Select(k => k.value).ToArray() ?? Array.Empty<Object>(), clip, null, legacy, summed);
        }

        private void Add(Transform owner, EditorCurveBinding curve, Object[] values, object clip, AnimationCurve floatCurve = null, bool legacy = false, bool summed = false, bool stays = false)
        {
            if (!clipIds.TryGetValue(clip, out int id)) clipIds.Add(clip, id = clipIds.Count);
            CurvePaths.Add((owner, curve.path ?? ""));
            foreach (var transform in Resolved(owner, curve.path))
            {
                // A curve whose script is gone has no type, or whatever class the script file holds now.
                Object target = curve.type == typeof(GameObject) ? transform.gameObject
                    : curve.type == typeof(Transform) ? transform
                    : typeof(Component).IsAssignableFrom(curve.type) ? transform.GetComponent(curve.type) : null;
                if (!target) continue;
                var binding = new Binding { Curve = curve, Target = target, Values = values, Owner = owner, Legacy = legacy, FloatCurve = floatCurve, Clip = id, Summed = summed, Fixed = legacy || stays };
                Bindings.Add(binding);
                byTarget.At(target).Add(binding);
            }
        }

        // Same-named siblings all match. Not memoized: with an AvatarAnalysis prefer Resolved.
        internal static IEnumerable<Transform> Resolve(Transform owner, string path) => Resolve(owner, path, t => t.Cast<Transform>());

        // For any idea of an object's children. Unity binds by the whole path text, so an object with "/" in its name is found too; Transform.Find
        // misses it.
        internal static List<Transform> Resolve(Transform owner, string path, Func<Transform, IEnumerable<Transform>> children)
        {
            var found = new List<Transform>();
            void Down(Transform parent, int start)
            {
                foreach (var child in children(parent))
                {
                    string name = child.name;
                    if (string.CompareOrdinal(path, start, name, 0, name.Length) != 0) continue;
                    int end = start + name.Length;
                    if (end == path.Length) found.Add(child);
                    else if (path[end] == '/') Down(child, end + 1);
                }
            }
            if (string.IsNullOrEmpty(path)) found.Add(owner); else Down(owner, 0);
            return found;
        }

        // Whether a curve of this type drives something in game. VRChat adds components at load: a station gets a BoxCollider (fly systems size and
        // switch it off), a Unity constraint gets the VRChat one of its kind.
        internal static bool Drives(Transform target, Type type) => type == typeof(GameObject) || type == typeof(Transform) ||
            typeof(Component).IsAssignableFrom(type) && (target.GetComponent(type) ||
                (type == typeof(BoxCollider) || type == typeof(Collider)) && target.GetComponents<Component>().Any(c => c && c.GetType().Name == "VRCStation") ||
                target.GetComponents<UnityEngine.Animations.IConstraint>().Any(c => "VRC" + c.GetType().Name == type.Name));

        // Null when the path names none or several (Unity's animation reaches only one of same-named siblings).
        internal static Transform ResolveSingle(Transform owner, string path)
        {
            Transform only = null;
            foreach (var transform in Resolve(owner, path))
            {
                if (only != null) return null;
                only = transform;
            }
            return only;
        }

        // Memoized Resolve. The list is shared: callers must not mutate it.
        internal IEnumerable<Transform> Resolved(Transform owner, string path)
        {
            if (!resolved.TryGetValue((owner, path), out var list)) resolved[(owner, path)] = list = Resolve(owner, path).ToList();
            return list;
        }

        // Unity gives a path several objects share to the first alone, whether or not it has the component the curve names. That one must stay, or
        // the next would take over the animation.
        internal HashSet<Transform> FirstNamesakes() => new HashSet<Transform>(CurvePaths.Where(c => c.Owner)
            .Select(c => Resolved(c.Owner, c.Path)).Where(named => named.Skip(1).Any()).Select(named => named.First()));

        internal IEnumerable<Binding> BindingsOn(Object target, Func<string, bool> property = null) =>
            target && byTarget.TryGetValue(target, out var list) ? list.Where(b => property == null || property(b.Property)) : Enumerable.Empty<Binding>();

        internal bool IsAnimated(Object target, Func<string, bool> property = null) => !Complete || BindingsOn(target, property).Any();

        // Whether VRChat can show this shape at twice its starting value (see AnimatorLayerMerger.Doubled).
        private Func<EditorCurveBinding, SkinnedMeshRenderer, bool> doubled = (curve, renderer) => false;
        internal bool Doubles(Binding binding, SkinnedMeshRenderer renderer) => binding.Owner == Root.transform && doubled(binding.Curve, renderer);

        internal bool ActivenessAnimated(GameObject gameObject)
        {
            if (!Complete) return true;
            for (var t = gameObject.transform; t; t = t == Root.transform ? null : t.parent)
                if (IsAnimated(t.gameObject, p => p == "m_IsActive")) return true;
            return false;
        }

        // Ignores the avatar's own object: a manual bake of an avatar switched off in the scene works on a copy that is off too, where
        // activeInHierarchy is false everywhere.
        internal bool StartsActive(GameObject gameObject)
        {
            for (var t = gameObject.transform; t && t != Root.transform; t = t.parent)
                if (!t.gameObject.activeSelf) return false;
            return true;
        }

        // Is active, or an animation can make it so. Ignores the avatar's own object too.
        internal bool CanBeActive(GameObject gameObject)
        {
            for (var t = gameObject.transform; t && t != Root.transform; t = t.parent)
                if (!t.gameObject.activeSelf && !IsAnimated(t.gameObject, p => p == "m_IsActive")) return false;
            return true;
        }

        internal IEnumerable<string> AnimatedMaterialProperties(Renderer renderer) =>
            BindingsOn(renderer, p => p.StartsWith("material.", StringComparison.Ordinal)).Select(b => b.Property.Substring(9).Split('.')[0]).Distinct();

        internal IEnumerable<Material> SwappedMaterials(Renderer renderer) =>
            BindingsOn(renderer, p => p.StartsWith("m_Materials", StringComparison.Ordinal)).SelectMany(b => b.Values ?? Array.Empty<Object>()).OfType<Material>();

        internal IEnumerable<Material> ShownMaterials(Renderer renderer) => renderer.sharedMaterials.Concat(SwappedMaterials(renderer));

        internal IEnumerable<Object> AnimatedObjectValues => Bindings.Where(b => b.Values != null).SelectMany(b => b.Values).Where(v => v);

        // Meshes an animation puts on a renderer: a copy would not take their place there.
        private HashSet<Mesh> swappedMeshes;
        internal HashSet<Mesh> SwappedMeshes => swappedMeshes ?? (swappedMeshes = new HashSet<Mesh>(AnimatedObjectValues.OfType<Mesh>()));

        // What the animator names itself: object curve values and Play Audio clips. Uploaded whatever the components use instead.
        internal HashSet<Object> HeldByAnimator => new HashSet<Object>(AnimatedObjectValues.Concat(playAudioClips));

        private void ScanReferences()
        {
            var rivals = RivalState.Of(Root);
            foreach (var component in Root.GetComponentsInChildren<Component>(true))
            {
                if (!component || component is Transform || rivals.Spent(component.GetType())) continue;
                bool descriptor = Descriptor.Is(component);
                foreach (var field in References.In(component))
                {
                    var value = field.objectReferenceValue;
                    // The descriptor's only other object references are its network ID list. That numbers PhysBones and uses nothing; the SDK drops
                    // entries whose object is gone and keeps the other numbers.
                    if (value == component || descriptor && value is GameObject) continue;
                    referencedBy.At(value).Add(component);
                    referencesFrom.At(component).Add(value);
                }
            }
        }

        internal IReadOnlyList<Object> ReferencesFrom(Component component) =>
            component && referencesFrom.TryGetValue(component, out var list) ? (IReadOnlyList<Object>)list : Array.Empty<Object>();

        // Components with a serialized reference to target, other than target itself.
        internal IReadOnlyCollection<Component> ReferencesTo(Object target) =>
            target && referencedBy.TryGetValue(target, out var set) ? (IReadOnlyCollection<Component>)set : Array.Empty<Component>();

        // VRC Impostor Settings leave objects out of the impostor: this one, or some above it (VRChat does not say whether those count). Only what is
        // drawn on objects with equal answers may change places. newChild: ask for an object still to be put under this one.
        private HashSet<Object> leftOutOfImpostors;
        internal string LeftOutOfImpostor(Transform transform, bool newChild = false)
        {
            if (leftOutOfImpostors == null)
                leftOutOfImpostors = new HashSet<Object>(Root.GetComponentsInChildren<Component>(true).Where(c => c && c.GetType().Name == "VRCImpostorSettings")
                    .SelectMany(c => References.In(c).Where(f => f.propertyPath.StartsWith("transformsToIgnore.", StringComparison.Ordinal)).Select(f => f.objectReferenceValue)));
            if (!newChild && leftOutOfImpostors.Contains(transform)) return "itself";
            return string.Join(",", Chain(newChild ? transform : transform.parent).Where(leftOutOfImpostors.Contains).Select(t => t.GetInstanceID()));
        }

        // Animated by VRChat's avatar descriptor without clips. Read by serialized field name (no SDK reference); unreadable: the analysis is
        // incomplete.
        private void ScanImplicit()
        {
            foreach (var descriptor in Root.GetComponents<Component>().Where(Descriptor.Is)) ScanImplicit(descriptor);
        }

        private void ScanImplicit(Component descriptor)
        {
            try
            {
                using (var serialized = new SerializedObject(descriptor))
                {
                    var visemeMesh = serialized.FindProperty("VisemeSkinnedMesh")?.objectReferenceValue as SkinnedMeshRenderer;
                    var visemes = serialized.FindProperty("VisemeBlendShapes");
                    if (visemeMesh && visemes != null)
                        for (int i = 0; i < visemes.arraySize; i++) AddImplicit(visemeMesh, visemes.GetArrayElementAtIndex(i).stringValue);
                    string mouth = serialized.FindProperty("MouthOpenBlendShapeName")?.stringValue;
                    if (visemeMesh && !string.IsNullOrEmpty(mouth)) AddImplicit(visemeMesh, mouth);
                    var eyelids = serialized.FindProperty("customEyeLookSettings.eyelidsSkinnedMesh")?.objectReferenceValue as SkinnedMeshRenderer;
                    var eyelidShapes = serialized.FindProperty("customEyeLookSettings.eyelidsBlendshapes");
                    if (eyelids && eyelids.sharedMesh && eyelidShapes != null)
                        for (int i = 0; i < eyelidShapes.arraySize; i++)
                        {
                            int index = eyelidShapes.GetArrayElementAtIndex(i).intValue;
                            if (index >= 0 && index < eyelids.sharedMesh.blendShapeCount) AddImplicit(eyelids, eyelids.sharedMesh.GetBlendShapeName(index));
                        }
                    NativeFaceTracking(descriptor);
                    foreach (string bone in new[] { "customEyeLookSettings.leftEye", "customEyeLookSettings.rightEye", "lipSyncJawBone",
                                 "customEyeLookSettings.upperLeftEyelid", "customEyeLookSettings.upperRightEyelid", "customEyeLookSettings.lowerLeftEyelid", "customEyeLookSettings.lowerRightEyelid" })
                        if (serialized.FindProperty(bone)?.objectReferenceValue is Transform driven && driven) { movingLocally.Add(driven); otherMotion.Add(driven); }
                }
            }
            catch (Exception e) { Debug.LogException(e); Complete = false; }
        }

        // Native face tracking (SDK 3.10.6 beta on): VRChat drives blend shapes on the face tracking meshes without clips. Every name a blend shape
        // set or parameter behaviour targets counts on every configured mesh (the SDK applies it to each mesh that has it). By reflection: older SDKs
        // lack these fields. The SDK uses the first 16 meshes.
        private void NativeFaceTracking(Component descriptor)
        {
            object Field(object instance, string name) => instance?.GetType().GetField(name)?.GetValue(instance);
            if (!(Field(descriptor, "enableFaceTracking") is bool enabled) || !enabled) return;
            var meshes = (Field(descriptor, "faceTrackingMeshes") as IEnumerable<SkinnedMeshRenderer> ?? Enumerable.Empty<SkinnedMeshRenderer>())
                .Take(16).Where(r => r).ToList();
            foreach (var mesh in meshes) faceTrackingRenderers.Add(mesh);
            var names = faceTrackingNames;
            void Add(object value) { if (value is IEnumerable<string> list) names.UnionWith(list.Where(n => !string.IsNullOrEmpty(n))); }
            if (Field(descriptor, "faceTrackingBlendshapesSetList") is System.Collections.IEnumerable sets)
                foreach (var set in sets) { Add(Field(set, "faceTrackingBlendshapeNames")); Add(Field(set, "visemeBlendshapeNames")); }
            if (Field(descriptor, "faceTrackingParameterBehaviors") is System.Collections.IEnumerable behaviours)
                foreach (var behaviour in behaviours)
                {
                    string mode = Field(behaviour, "targetMode")?.ToString();
                    if (mode == "ApplyToBlendshape" || mode == "LimitBlendshapeMin" || mode == "LimitBlendshapeMax") Add(new[] { Field(behaviour, "targetBlendshapeName") as string });
                }
            foreach (var mesh in meshes)
            {
                if (!mesh.sharedMesh) continue;
                for (int i = 0; i < mesh.sharedMesh.blendShapeCount; i++)
                {
                    string shape = mesh.sharedMesh.GetBlendShapeName(i);
                    if (names.Contains(shape)) AddImplicit(mesh, shape);
                }
            }
        }

        private void AddImplicit(SkinnedMeshRenderer renderer, string shape)
        {
            if (string.IsNullOrEmpty(shape)) return;
            if (!implicitBlendShapes.TryGetValue(renderer, out var set)) implicitBlendShapes.Add(renderer, set = new HashSet<string>(StringComparer.Ordinal));
            set.Add(shape);
        }

        // Shapes VRChat drives without clips (visemes, eyelids).
        internal bool BlendShapeDrivenByPlatform(SkinnedMeshRenderer renderer, string shape) =>
            !Complete || implicitBlendShapes.TryGetValue(renderer, out var set) && set.Contains(shape);

        // Names, also those the mesh lacks.
        internal IEnumerable<string> PlatformShapes(SkinnedMeshRenderer renderer) =>
            implicitBlendShapes.TryGetValue(renderer, out var set) ? set : Enumerable.Empty<string>();

        internal bool BlendShapeAnimated(SkinnedMeshRenderer renderer, string shape) =>
            IsAnimated(renderer, p => p == "blendShape." + shape) ||
            implicitBlendShapes.TryGetValue(renderer, out var set) && set.Contains(shape);

        internal bool IsNativeFaceTrackingMesh(SkinnedMeshRenderer renderer) => renderer && faceTrackingRenderers.Contains(renderer);

        // Whether VRChat's face tracking would drive this shape, had the renderer one.
        internal bool FaceTrackingDrives(SkinnedMeshRenderer renderer, string shape) => IsNativeFaceTrackingMesh(renderer) && faceTrackingNames.Contains(shape);

        private void ScanMotion()
        {
            void Other(Transform t) { if (!t) return; movingLocally.Add(t); otherMotion.Add(t); }
            foreach (var binding in Bindings)
                if (binding.Target is Transform transform) Other(transform);
            foreach (var bone in Humanoid) Other(bone);
            foreach (var component in Root.GetComponentsInChildren<Component>(true))
            {
                if (!component) continue;
                // Physics moves a non-kinematic body and either end of a joint every frame; an animation can turn a kinematic body's physics on.
                if (component is Rigidbody body) { if (!body.isKinematic || IsAnimated(body, p => p == "m_IsKinematic")) Other(component.transform); continue; }
                if (component is Joint joint) { Other(component.transform); if (joint.connectedBody) Other(joint.connectedBody.transform); continue; }
                string type = component.GetType().Name;
                foreach (var target in Moved(component)) { Other(target); if (type == "VRCScaleConstraint") scaling.Add(target); if (Constraints.Scales(component)) rescaled.Add(target); }
                if (type == "VRCHeadChop")
                {
                    // Head Chop scales its target bones (for the local player): all it names move and scale.
                    foreach (var field in References.In(component))
                        if (field.objectReferenceValue is Transform target) { Other(target); scaling.Add(target); }
                }
            }
            foreach (var physBone in PhysBones.All)
                foreach (var moving in PhysBones.Moved(physBone))
                {
                    movingLocally.Add(moving);
                    physBonesMoving.At(moving).Add(physBone);
                }
        }

        // Transforms a clip can put in this field. A saved clip cannot hold a scene object, so it clears the field, which then means the component's
        // own object.
        private IEnumerable<Transform> Swapped(Component component, string field) => BindingsOn(component, p => p == field).Where(b => b.Values != null)
            .SelectMany(b => b.Values.OfType<Transform>().Where(t => t).Append(component.transform)).Distinct();

        internal IEnumerable<Transform> Targets(Component constraint) => Swapped(constraint, "TargetTransform").Prepend(Constraints.Target(constraint)).Distinct();

        // Written at runtime by a constraint, a VRC Raycast (result on the hit point) or a Final IK solver (every transform it refers to, and its
        // own).
        internal IEnumerable<Transform> Moved(Component component)
        {
            var type = component.GetType();
            if (Constraints.Is(component)) { foreach (var target in Targets(component)) yield return target; yield break; }
            bool ik = type.Namespace != null && type.Namespace.StartsWith("RootMotion", StringComparison.Ordinal);
            if (!ik && type.Name != "VRCRaycast") yield break;
            using (var serialized = new SerializedObject(component))
            {
                if (!ik) { if (serialized.FindProperty("resultTransform")?.objectReferenceValue is Transform result && result) yield return result; }
                else
                {
                    yield return component.transform;
                    var iterator = serialized.GetIterator();
                    while (iterator.Next(true))
                        if (iterator.propertyType == SerializedPropertyType.ObjectReference && iterator.objectReferenceValue is Transform target && target) yield return target;
                }
            }
        }

        // By something other than animation (VRC Head Chop or a VRC Scale Constraint).
        internal bool ScaleChanges(Transform transform) => !Complete || scaling.Contains(transform);

        // Whether its own local pose can change at runtime.
        internal bool MovesLocally(Transform transform) => !Complete || movingLocally.Contains(transform);

        internal bool MovesLocallyBesides(Transform transform, Component physBone)
        {
            if (!Complete || otherMotion.Contains(transform)) return true;
            return physBonesMoving.TryGetValue(transform, out var list) && list.Any(p => p != physBone);
        }

        // Whether a transform between them (common ancestor excluded) moves locally.
        internal bool MovesRelative(Transform a, Transform b) => !Complete || Between(a, b).Any(movingLocally.Contains);

        // Whether one can become mirrored while the other is not. A scale only near zero mirrors nothing. Summed values and scale constraints can
        // give any scale; Head Chop only shrinks.
        internal bool MirrorsRelative(Transform a, Transform b) => !Complete || Between(a, b).Any(t => rescaled.Contains(t) || Enumerable.Range(0, 3).Any(axis =>
        {
            float low = t.localScale[axis], high = low;
            foreach (var binding in BindingsOn(t, p => p == "m_LocalScale." + "xyz"[axis]))
            {
                if (binding.Summed || binding.FloatCurve == null || !ParticleUpperBound.Range(binding.FloatCurve, out float from, out float to)) return true;
                low = Mathf.Min(low, from); high = Mathf.Max(high, to);
            }
            float near = 2e-4f * Mathf.Max(1, Mathf.Max(-low, high)); // Range widens what it finds by half of this.
            return low < -near && high > near;
        }));

        private IEnumerable<Transform> Between(Transform a, Transform b)
        {
            var chainA = Chain(a); var chainB = Chain(b);
            var common = chainA.Intersect(chainB).FirstOrDefault();
            return chainA.TakeWhile(t => t != common).Concat(chainB.TakeWhile(t => t != common));
        }

        private List<Transform> Chain(Transform t)
        {
            var chain = new List<Transform>();
            for (; t; t = t.parent) chain.Add(t);
            return chain;
        }
    }

    // Memoized Resolve for one walk over clip bindings with a fixed hierarchy: one AnimationRewriter call (edits clips only) or one scan. Never keep
    // it across a pass that renames, reparents or destroys objects. The lists are shared: do not mutate.
    internal sealed class PathCache
    {
        private readonly Dictionary<(Transform Owner, string Path), List<Transform>> lists = new Dictionary<(Transform Owner, string Path), List<Transform>>();

        internal List<Transform> Resolve(Transform owner, string path)
        {
            if (!lists.TryGetValue((owner, path), out var list)) lists[(owner, path)] = list = AvatarAnalysis.Resolve(owner, path).ToList();
            return list;
        }

        internal Transform Single(Transform owner, string path)
        {
            var list = Resolve(owner, path);
            return list.Count == 1 ? list[0] : null;
        }
    }
}
