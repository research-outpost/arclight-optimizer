using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Deliberately bounded and conservative: the values texture scanning needs, plus the virtual index, kept alive for the later substitution pass.
    internal sealed class AnimationSnapshot
    {
        // Runaway guards, per analysis pass. Clips count even when irrelevant: the limit leaves room for face-tracking and VRCFury avatars with
        // thousands of blendshape clips.
        internal const int MaxClips = 16384;
        internal const int MaxBindings = 16384;
        internal const int MaxKeyframes = 131072;
        internal const int MaxCandidatesPerRenderer = 128;
        internal const int MaxBindingsPerRenderer = 1024;
        internal const string IgnoredBindingWarning =
            "Animation bindings to missing objects or particle/trail/line renderers were ignored; they cannot change optimized mesh textures.";

        internal readonly Dictionary<string, AnimationRendererState> Renderers =
            new Dictionary<string, AnimationRendererState>(StringComparer.Ordinal);
        internal readonly List<VirtualObjectBinding> ObjectBindings = new List<VirtualObjectBinding>();
        // What a clip puts on a particle, trail or line renderer.
        internal readonly HashSet<UnityEngine.Object> OnOtherRenderers = new HashSet<UnityEngine.Object>();
        internal readonly List<string> Warnings = new List<string>();
        internal readonly bool HasVirtualContext;
        internal readonly AnimationIndex VirtualIndex;
        internal bool Uninspectable;
        internal bool HasObjectCurves;
        internal bool HasMaterialAnimation;
        internal int ClipCount;
        internal int BindingCount;
        internal int KeyframeCount;
        // Clips can share a display name; without an id their bindings on one path+property would collapse to one entry (mirrors
        // AvatarAnalysis.clipIds). The serialized and virtual passes use separate snapshots, so a clip in both counts twice: fails safe by retaining
        // more, never less.
        private readonly Dictionary<object, int> clipIds = new Dictionary<object, int>();
        // Mesh renderers the scanner models; Path is root-relative.
        private List<(string Path, Renderer Renderer)> scannedRenderers =
            new List<(string Path, Renderer Renderer)>();

        internal bool CanRewriteObjectCurves => HasVirtualContext && !Uninspectable && VirtualIndex != null;

        internal AnimationSnapshot(bool hasVirtualContext, AnimationIndex virtualIndex)
        {
            HasVirtualContext = hasVirtualContext;
            VirtualIndex = virtualIndex;
        }

        internal int ClipId(object clip)
        {
            if (!clipIds.TryGetValue(clip, out int id)) clipIds.Add(clip, id = clipIds.Count);
            return id;
        }

        internal AnimationRendererState Get(string path, Renderer renderer)
        {
            if (!Renderers.TryGetValue(path, out var state))
            {
                state = new AnimationRendererState(renderer);
                Renderers.Add(path, state);
            }
            else if (!state.Renderer) state.Renderer = renderer;
            return state;
        }

        // Every texture then keeps its original, so each of these is a stop.
        internal void Fail(string why, Exception e = null)
        {
            Uninspectable = true;
            AddWarning(ReportStops.Prefix + why + ", so no texture was cleaned." + (e == null ? "" : " (Details: " + ReportStops.Reason(e) + ")"));
        }

        private void FailSwap(string prefix, EditorCurveBinding binding) =>
            Fail("An animation changes the Animator Controller of " + (CombinePath(prefix, binding.path) is var path && path != "" ? path : "the avatar") + ". Arclight can't see what the new one animates");

        internal void AddWarning(string warning)
        {
            if (!string.IsNullOrEmpty(warning) && !Warnings.Contains(warning)) Warnings.Add(warning);
        }

        // Serialized half of a scan; the virtual scan of the same avatar follows and judges which curves of the Animators' and the descriptor's
        // controllers can add up. Left open here.
        internal static AnimationSnapshot Inventory(GameObject root) => Analyze(root, null, null, inventory: true);

        internal static AnimationSnapshot Analyze(GameObject root, VirtualControllerContext context,
            List<string> warnings, AnimationSnapshot serializedSnapshot = null, bool inventory = false)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            var snapshot = new AnimationSnapshot(context != null,
                context == null ? null : new AnimationIndex(context.GetAllControllers()));
            try
            {
                snapshot.scannedRenderers = root.GetComponentsInChildren<Renderer>(true)
                    .Where(IsScannedRenderer)
                    .Select(r => (AnimationUtility.CalculateTransformPath(r.transform, root.transform), r))
                    .ToList();
                if (serializedSnapshot != null) snapshot.Merge(serializedSnapshot);
                if (context != null) AnalyzeVirtual(root, context, snapshot, serializedSnapshot != null);
                else AnalyzeSerialized(root, snapshot, inventory);
            }
            catch (Exception e)
            {
                snapshot.Fail("Arclight could not read the avatar's animations", e);
            }

            foreach (var warning in snapshot.Warnings)
                if (warnings != null && !warnings.Contains(warning)) warnings.Add(warning);
            return snapshot;
        }

        private void Merge(AnimationSnapshot source)
        {
            Uninspectable |= source.Uninspectable;
            HasObjectCurves |= source.HasObjectCurves;
            HasMaterialAnimation |= source.HasMaterialAnimation;
            OnOtherRenderers.UnionWith(source.OnOtherRenderers);
            foreach (var warning in source.Warnings) AddWarning(warning);
            foreach (var pair in source.Renderers)
            {
                var original = pair.Value;
                var state = Get(pair.Key, original.Renderer);
                state.HasTextureSwap |= original.HasTextureSwap;
                state.FloatProperties.UnionWith(original.FloatProperties);
                foreach (var range in original.FloatRanges) state.AddFloatRange(range.Key, range.Value);
                state.HasMeshBinding |= original.HasMeshBinding;
                state.RequiresObjectRewrite |= original.RequiresObjectRewrite;
                state.UnsupportedObjectCurve |= original.UnsupportedObjectCurve;
                foreach (var entry in original.SlotMaterials)
                    state.SlotMaterials[entry.Key] = new HashSet<Material>(entry.Value);
                foreach (var entry in original.TextureValues)
                    state.TextureValues[entry.Key] = new HashSet<Texture>(entry.Value);
                foreach (var binding in original.BindingKeys) CountBinding(state, binding);
            }
        }

        private static void AnalyzeVirtual(GameObject root, VirtualControllerContext context,
            AnimationSnapshot snapshot, bool hasSerializedInventory)
        {
            // Marker clips are opaque; platform bindings expose the source motions, so inspect known special motions before walking their virtual
            // markers.
            try
            {
                foreach (var entry in context.PlatformBindings.GetInnateControllers(root))
                {
                    string prefix = ControllerPrefix(root, entry.Item1);
                    foreach (var clip in entry.Item2.animationClips)
                    {
                        if (!clip || !context.PlatformBindings.IsSpecialMotion(clip)) continue;
                        snapshot.ClipCount++;
                        // No layer/blend context for special platform motions here: ranges are unbounded.
                        AnalyzeSerializedClip(root, prefix, clip, snapshot, unbounded: true, loose: false);
                    }
                }
            }
            catch (Exception e)
            {
                snapshot.Fail("Arclight could not read the avatar's playable layers", e);
            }

            var unbounded = UnboundedVirtualCurves(root, context);
            var visited = new Dictionary<VirtualClip, HashSet<string>>();
            foreach (var entry in context.Controllers)
            {
                if (entry.Value == null) continue;
                // VRCFury and Avatar Pose System delete their prefab's Animator after merging its controller elsewhere. NDMF keeps the entry, but it
                // never plays, and without its Animator the paths would be misread as relative to the avatar root.
                if (entry.Key is UnityEngine.Object owner && !owner) continue;
                string prefix = ControllerPrefix(root, entry.Key);
                foreach (var node in entry.Value.AllReachableNodes())
                {
                    var clip = node as VirtualClip;
                    if (clip == null) continue;
                    if (!visited.TryGetValue(clip, out var prefixes))
                    {
                        prefixes = new HashSet<string>(StringComparer.Ordinal);
                        visited.Add(clip, prefixes);
                    }
                    if (!prefixes.Add(prefix)) continue;
                    snapshot.ClipCount++;
                    if (snapshot.ClipCount > MaxClips)
                    {
                        snapshot.Fail("The avatar has too many animation clips for Arclight to follow");
                        return;
                    }
                    // A preceding non-virtual pass inventories committed clips, markers included. Never infer marker identity from a name. Immutable
                    // clips keep their original object references; their serialized coverage is still included.
                    if (clip.IsMarkerClip)
                    {
                        if (!hasSerializedInventory)
                            snapshot.Fail("Arclight could not read an animation clip that another tool made");
                        continue;
                    }
                    AnalyzeVirtualClip(root, prefix, clip, snapshot, unbounded);
                    if (snapshot.Uninspectable && snapshot.BindingCount > MaxBindings) return;
                }
            }
        }

        // Keyframes bound a value only when the animator interpolates between clips. Additive layers (VRChat's Additive playable too) add values,
        // Direct or 2D blend trees can sum or extrapolate them: such curves are unbounded.
        private static HashSet<(VirtualClip, EditorCurveBinding)> UnboundedVirtualCurves(GameObject root, VirtualControllerContext context)
        {
            var curves = new HashSet<(VirtualClip, EditorCurveBinding)>();
            void All(VirtualClip clip) => curves.UnionWith(clip.GetFloatCurveBindings().Select(c => (clip, c)));
            var trees = new DirectTrees(root, context.Controllers.Select(c => c.Value));
            foreach (var entry in context.Controllers)
            {
                if (entry.Value == null) continue;
                bool additivePlayable = IsAdditivePlayableLayer(entry.Key);
                foreach (var layer in entry.Value.Layers)
                {
                    bool additive = additivePlayable || layer.BlendingMode == AnimatorLayerBlendingMode.Additive;
                    foreach (var node in layer.AllReachableNodes())
                    {
                        if (additive && node is VirtualClip clip) All(clip);
                        if (!(node is VirtualBlendTree tree) || tree.BlendType == BlendTreeType.Simple1D) continue;
                        if (DirectTrees.IsSum(tree)) curves.UnionWith(trees.Adding(tree));
                        else foreach (var nested in tree.AllReachableNodes().OfType<VirtualClip>()) All(nested);
                    }
                }
            }
            return curves;
        }

        // VRChat keys playable layers by VRCAvatarDescriptor.AnimLayerType; no SDK reference, so match by type and value name.
        internal static bool IsAdditivePlayableLayer(object key) =>
            key != null && key.GetType().Name == "AnimLayerType" && key.ToString() == "Additive";

        private static void AnalyzeVirtualClip(GameObject root, string prefix, VirtualClip clip,
            AnimationSnapshot snapshot, HashSet<(VirtualClip, EditorCurveBinding)> unbounded)
        {
            string clipKey = clip.Name + "#" + snapshot.ClipId(clip); // id: keeps same-named clips apart
            foreach (var binding in clip.GetFloatCurveBindings())
            {
                if (!IsRelevantFloat(binding)) continue;
                if (!NextBinding(snapshot)) return;

                var curve = clip.GetFloatCurve(binding);
                AnalyzeFloatBinding(root, prefix, binding, curve == null ? null : curve.keys, snapshot, unbounded.Contains((clip, binding)), loose: false);
            }
            foreach (var binding in clip.GetObjectCurveBindings())
            {
                if (OtherControllers.Swaps(binding, clip.GetObjectCurve(binding)?.Select(k => k.value))) snapshot.FailSwap(prefix, binding);
                if (!IsRelevantObject(binding)) continue;
                if (!NextBinding(snapshot)) return;

                if (AnalyzeObjectBinding(root, prefix, binding, clip.GetObjectCurve(binding), clipKey, snapshot, loose: false))
                    snapshot.ObjectBindings.Add(new VirtualObjectBinding(clip, binding));
            }
        }

        private static void AnalyzeSerialized(GameObject root, AnimationSnapshot snapshot, bool inventory)
        {
            var clips = new Dictionary<AnimationClip, HashSet<string>>();
            var unbounded = new HashSet<AnimationClip>();
            var loose = new HashSet<AnimationClip>();
            foreach (var component in root.GetComponentsInChildren<Component>(true))
            {
                if (!component) continue; // Missing scripts: the VRChat SDK blocks such uploads.
                if (IsStrippedBeforeUpload(component)) continue;
                // These play clips from a known object; any other component's use is unknown.
                bool controllers = component is Animator || Descriptor.Is(component), player = controllers || component is Animation;
                try
                {
                    string prefix = component is Animator || component is Animation
                        ? AnimationUtility.CalculateTransformPath(component.transform, root.transform)
                        : "";
                    using (var serialized = new SerializedObject(component))
                    {
                        var property = serialized.GetIterator();
                        while (property.Next(true))
                        {
                            if (property.propertyType != SerializedPropertyType.ObjectReference) continue;
                            var reference = property.objectReferenceValue;
                            var controller = reference as RuntimeAnimatorController;
                            if (controller != null)
                            {
                                foreach (var clip in controller.animationClips)
                                    AddClip(clips, clip, prefix);
                                if (!player) loose.UnionWith(controller.animationClips);
                                if (!controllers || !inventory) CollectUnboundedClips(controller, IsAdditivePlayableSlot(serialized, property), unbounded);
                            }
                            else
                            {
                                var motion = reference as Motion;
                                if (motion != null)
                                {
                                    AddMotion(clips, motion, prefix, new HashSet<Motion>(), unbounded, false, player ? null : loose);
                                    // A custom component may store clips relative to its own object: include both roots.
                                    if (!player && component.transform != root.transform)
                                        AddMotion(clips, motion, AnimationUtility.CalculateTransformPath(component.transform, root.transform),
                                            new HashSet<Motion>(), unbounded, false, loose);
                                }
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    snapshot.Fail("Arclight could not read one of the avatar's animators", e);
                }
            }

            foreach (var pair in clips)
            {
                snapshot.ClipCount++;
                if (snapshot.ClipCount > AnimationSnapshot.MaxClips)
                {
                    snapshot.Fail("The avatar has too many animation clips for Arclight to follow");
                    return;
                }
                foreach (string prefix in pair.Value)
                    AnalyzeSerializedClip(root, prefix, pair.Key, snapshot, unbounded.Contains(pair.Key), loose.Contains(pair.Key));
            }
        }

        // The VRChat SDK strips editor-only components and EditorOnly-tagged objects before upload (VRCFury defers this to the end of the build), so
        // animation they reference never plays. VRCFury keeps its component holding the source controller after merging a copy with rewritten paths;
        // reading that source from the avatar root would block every texture. NDMF-managed controllers are still read through the virtual context.
        internal static bool IsStrippedBeforeUpload(Component component)
        {
            if (component.GetType().GetInterfaces().Any(i => i.FullName == "VRC.SDKBase.IEditorOnly")) return true;
            for (var transform = component.transform; transform; transform = transform.parent)
                if (transform.CompareTag("EditorOnly")) return true;
            return false;
        }

        // Serialized counterpart of UnboundedVirtualCurves, by whole clips. Controllers whose layers cannot be walked (nested override chains, other
        // types) mark all their clips unbounded.
        private static void CollectUnboundedClips(RuntimeAnimatorController controller, bool additivePlayable,
            HashSet<AnimationClip> unbounded)
        {
            var overrides = new Dictionary<AnimationClip, AnimationClip>();
            var structure = controller as AnimatorController;
            if (controller is AnimatorOverrideController overrideController)
            {
                structure = overrideController.runtimeAnimatorController as AnimatorController;
                var pairs = new List<KeyValuePair<AnimationClip, AnimationClip>>();
                overrideController.GetOverrides(pairs);
                foreach (var pair in pairs)
                    if (pair.Key && pair.Value) overrides[pair.Key] = pair.Value;
            }
            if (!structure)
            {
                foreach (var clip in controller.animationClips) if (clip) unbounded.Add(clip);
                return;
            }
            var layers = structure.layers;
            foreach (var layer in layers)
            {
                bool additive = additivePlayable || layer.blendingMode == AnimatorLayerBlendingMode.Additive;
                // A layer whose syncedLayerIndex names a different layer is the synced half: its per-state overrides replace the source motions.
                // Negative or its own index: it is the source and plays its own motions.
                int sourceIndex = System.Array.IndexOf(layers, layer);
                bool synced = layer.syncedLayerIndex >= 0 && layer.syncedLayerIndex < layers.Length && layer.syncedLayerIndex != sourceIndex;
                var machine = synced ? layers[layer.syncedLayerIndex].stateMachine : layer.stateMachine;
                foreach (var (_, state) in ControllerWalk.States(machine))
                    MarkMotion(synced ? layer.GetOverrideMotion(state) : state.motion, additive, overrides, unbounded,
                        new HashSet<Motion>());
            }
        }

        private static void MarkMotion(Motion motion, bool unboundedContext, Dictionary<AnimationClip, AnimationClip> overrides,
            HashSet<AnimationClip> unbounded, HashSet<Motion> visited)
        {
            if (!motion || !visited.Add(motion)) return;
            if (motion is AnimationClip clip)
            {
                if (unboundedContext) unbounded.Add(overrides.TryGetValue(clip, out var replacement) ? replacement : clip);
            }
            else if (motion is BlendTree tree)
            {
                bool nested = unboundedContext || tree.blendType != BlendTreeType.Simple1D;
                foreach (var child in tree.children) MarkMotion(child.motion, nested, overrides, unbounded, visited);
            }
        }

        // A controller in VRChat's Additive playable layer is applied additively as a whole.
        private static bool IsAdditivePlayableSlot(SerializedObject serialized, SerializedProperty property)
        {
            int dot = property.propertyPath.LastIndexOf('.');
            if (dot < 0) return false;
            var type = serialized.FindProperty(property.propertyPath.Substring(0, dot) + ".type");
            return type != null && type.propertyType == SerializedPropertyType.Enum &&
                type.enumValueIndex >= 0 && type.enumValueIndex < type.enumNames.Length &&
                type.enumNames[type.enumValueIndex] == "Additive";
        }

        private static void AnalyzeSerializedClip(GameObject root, string prefix, AnimationClip clip,
            AnimationSnapshot snapshot, bool unbounded, bool loose)
        {
            string clipKey = clip.name + "#" + snapshot.ClipId(clip); // id: keeps same-named clips apart
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                if (!IsRelevantFloat(binding)) continue;
                if (!NextBinding(snapshot)) return;

                AnalyzeFloatBinding(root, prefix, binding,
                    AnimationUtility.GetEditorCurve(clip, binding)?.keys, snapshot, unbounded, loose);
            }
            foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
            {
                if (OtherControllers.Swaps(binding, AnimationUtility.GetObjectReferenceCurve(clip, binding)?.Select(k => k.value))) snapshot.FailSwap(prefix, binding);
                if (!IsRelevantObject(binding)) continue;
                if (!NextBinding(snapshot)) return;

                AnalyzeObjectBinding(root, prefix, binding,
                    AnimationUtility.GetObjectReferenceCurve(clip, binding), clipKey, snapshot, loose);
            }
        }

        private static void AddClip(Dictionary<AnimationClip, HashSet<string>> clips, AnimationClip clip, string prefix)
        {
            if (!clip) return;
            if (clips.Count >= MaxClips && !clips.ContainsKey(clip))
                throw new InvalidOperationException("Animation clip inventory exceeded its safety limit.");
            if (!clips.TryGetValue(clip, out var prefixes))
            {
                prefixes = new HashSet<string>(StringComparer.Ordinal);
                clips.Add(clip, prefixes);
            }
            prefixes.Add(prefix ?? "");
        }

        private static void AddMotion(Dictionary<AnimationClip, HashSet<string>> clips, Motion motion,
            string prefix, HashSet<Motion> visited, HashSet<AnimationClip> unbounded, bool unboundedContext, HashSet<AnimationClip> loose)
        {
            if (!motion || !visited.Add(motion)) return;
            if (visited.Count > MaxClips) throw new InvalidOperationException("Animation motion graph exceeded its safety limit.");
            if (motion is AnimationClip clip)
            {
                AddClip(clips, clip, prefix);
                loose?.Add(clip);
                if (unboundedContext) unbounded.Add(clip);
            }
            else if (motion is BlendTree tree)
            {
                bool nested = unboundedContext || tree.blendType != BlendTreeType.Simple1D;
                foreach (var child in tree.children) AddMotion(clips, child.motion, prefix, visited, unbounded, nested, loose);
            }
            else throw new InvalidOperationException("Unrecognized animation motion type: " + motion.GetType().Name);
        }

        private static string ControllerPrefix(GameObject root, object key)
        {
            // Animator controllers are relative to their Animator's object. NDMF IVirtualizeAnimatorController/IVirtualizeMotion paths got their base
            // path before reaching VirtualControllerContext.Controllers.
            var animator = key as Animator;
            return animator && animator.transform
                ? AnimationUtility.CalculateTransformPath(animator.transform, root.transform)
                : "";
        }

        private static string CombinePath(string prefix, string path)
        {
            if (string.IsNullOrEmpty(prefix)) return path ?? "";
            if (string.IsNullOrEmpty(path)) return prefix;
            return prefix + "/" + path;
        }

        private static bool IsRelevantFloat(EditorCurveBinding binding)
        {
            string property = binding.propertyName ?? "";
            return property.StartsWith("material.", StringComparison.OrdinalIgnoreCase) ||
                   property.IndexOf("m_Mesh", StringComparison.Ordinal) >= 0;
        }

        private static bool IsRelevantObject(EditorCurveBinding binding)
        {
            string property = binding.propertyName ?? "";
            return SlotCurve.Is(property) || property.StartsWith("material.", StringComparison.OrdinalIgnoreCase) ||
                   property.IndexOf("m_Mesh", StringComparison.Ordinal) >= 0;
        }

        private static bool IsMeshBinding(EditorCurveBinding binding) =>
            (binding.propertyName ?? "").IndexOf("m_Mesh", StringComparison.Ordinal) >= 0;

        private static bool IsRendererType(Type type) => type != null && typeof(Renderer).IsAssignableFrom(type);

        // Only these are scanned and substituted; others keep their originals.
        private static bool IsScannedRenderer(Renderer renderer) =>
            renderer is MeshRenderer || renderer is SkinnedMeshRenderer;

        private static bool BindingCanTarget(EditorCurveBinding binding, Renderer renderer)
        {
            if (IsRendererType(binding.type)) return binding.type.IsInstanceOfType(renderer);
            return IsMeshBinding(binding) && binding.type == typeof(MeshFilter) && renderer is MeshRenderer;
        }

        // Unresolved binding of a clip on some other component: it could reach a scanned renderer if played from another object, so any matching path
        // suffix is ambiguous.
        private bool CouldTargetScannedRenderer(EditorCurveBinding binding)
        {
            string relative = binding.path ?? "";
            return scannedRenderers.Any(entry => BindingCanTarget(binding, entry.Renderer) &&
                (relative.Length == 0 || entry.Path == relative ||
                 entry.Path.EndsWith("/" + relative, StringComparison.Ordinal)));
        }

        private static Renderer ResolveRenderer(GameObject root, string path, EditorCurveBinding binding)
        {
            var type = IsRendererType(binding.type) ? binding.type : IsMeshBinding(binding) && binding.type == typeof(MeshFilter) ? typeof(MeshRenderer) : null;
            // Same-named siblings share the path, and with it the state.
            return type == null ? null : AvatarAnalysis.Resolve(root.transform, path).Select(t => t.GetComponent(type) as Renderer).FirstOrDefault(r => r);
        }

        private static AnimationRendererState GetState(GameObject root, string prefix,
            EditorCurveBinding binding, AnimationSnapshot snapshot, bool loose)
        {
            string path = CombinePath(prefix, binding.path);
            var renderer = ResolveRenderer(root, path, binding);
            if (renderer && IsScannedRenderer(renderer)) return snapshot.Get(path, renderer);
            if (loose && !renderer && snapshot.CouldTargetScannedRenderer(binding))
            {
                snapshot.Fail("Arclight could not tell which mesh an animation changes (" + path + ", " + binding.propertyName + ")");
                return null;
            }
            // A binding to a missing object or component does nothing at runtime. Particle, trail and line renderers are never substituted: their
            // curves must keep original references.
            snapshot.AddWarning(IgnoredBindingWarning);
            return null;
        }

        private static void AnalyzeFloatBinding(GameObject root, string prefix, EditorCurveBinding binding,
            Keyframe[] keys, AnimationSnapshot snapshot, bool unbounded, bool loose)
        {
            if (!CountKeys(snapshot, keys?.Length ?? 0)) return;
            var state = GetState(root, prefix, binding, snapshot, loose);
            if (state == null) return;
            string property = binding.propertyName ?? "";
            if (IsMeshBinding(binding)) { state.HasMeshBinding = true; return; }
            if (!property.StartsWith("material.", StringComparison.OrdinalIgnoreCase)) return;
            state.FloatProperties.Add(MaterialPropertyName(property));
            state.AddFloatRange(property.Substring("material.".Length), FloatRange.OfCurve(keys, unbounded));
            snapshot.HasMaterialAnimation = true;
        }

        private static bool AnalyzeObjectBinding(GameObject root, string prefix, EditorCurveBinding binding,
            ObjectReferenceKeyframe[] keys, string clipKey, AnimationSnapshot snapshot, bool loose)
        {
            if (!CountKeys(snapshot, keys?.Length ?? 0)) return false;
            var state = GetState(root, prefix, binding, snapshot, loose);
            if (state == null)
            {
                if (ResolveRenderer(root, CombinePath(prefix, binding.path), binding))
                    snapshot.OnOtherRenderers.UnionWith((keys ?? Array.Empty<ObjectReferenceKeyframe>()).Select(k => k.value).Where(v => v));
                return false;
            }
            string property = binding.propertyName ?? "";
            CountBinding(state, clipKey + "|" + CombinePath(prefix, binding.path) + "|" + property);
            if (IsMeshBinding(binding)) { state.HasMeshBinding = true; return false; }
            snapshot.HasObjectCurves = true;
            snapshot.HasMaterialAnimation = true;
            if (SlotCurve.Is(property))
            {
                state.RequiresObjectRewrite = true;
                int slot = SlotCurve.Slot(property) ?? -1;
                if (slot < 0 || slot >= MaxCandidatesPerRenderer)
                {
                    snapshot.Fail("An animation swaps a material slot Arclight can't follow (" + CombinePath(prefix, binding.path) + ", " + property + ")");
                    return false;
                }
                var materials = state.SlotMaterials.At(slot);
                foreach (var key in keys ?? Array.Empty<ObjectReferenceKeyframe>())
                {
                    if (key.value is Material material) materials.Add(material);
                    else if (key.value != null) state.UnsupportedObjectCurve = true;
                }
                if (materials.Count > AnimationSnapshot.MaxCandidatesPerRenderer)
                    state.UnsupportedObjectCurve = true;
                return true;
            }
            if (!property.StartsWith("material.", StringComparison.OrdinalIgnoreCase)) return false;
            string textureProperty = property.Substring("material.".Length);
            // Unity has emitted both material._Tex and material._Tex.m_Texture.
            if (textureProperty.EndsWith(".m_Texture", StringComparison.Ordinal))
                textureProperty = textureProperty.Substring(0, textureProperty.Length - ".m_Texture".Length);
            state.HasTextureSwap = true;
            state.RequiresObjectRewrite = true;
            var textures = state.TextureValues.At(textureProperty);
            foreach (var key in keys ?? Array.Empty<ObjectReferenceKeyframe>())
            {
                if (key.value == null) { textures.Add(null); continue; }
                var texture = key.value as Texture;
                if (!texture) state.UnsupportedObjectCurve = true;
                else textures.Add(texture);
            }
            if (textures.Count > AnimationSnapshot.MaxCandidatesPerRenderer)
                state.UnsupportedObjectCurve = true;
            return true;
        }

        // "material._MainTex_ST.x" -> "_MainTex_ST"; "material._Color.r" -> "_Color";
        // "material._Cutoff" -> "_Cutoff". Shader property names never contain '.'.
        internal static string MaterialPropertyName(string bindingProperty)
        {
            string name = bindingProperty.Substring("material.".Length);
            int dot = name.LastIndexOf('.');
            if (dot > 0 && name.Length - dot == 2 && "xyzwrgba".IndexOf(name[dot + 1]) >= 0)
                name = name.Substring(0, dot);
            return name;
        }

        private static bool NextBinding(AnimationSnapshot snapshot)
        {
            if (++snapshot.BindingCount <= AnimationSnapshot.MaxBindings) return true;
            snapshot.Fail("The avatar has too many animation curves for Arclight to follow");
            return false;
        }

        private static bool CountKeys(AnimationSnapshot snapshot, int count)
        {
            snapshot.KeyframeCount += count;
            if (snapshot.KeyframeCount <= AnimationSnapshot.MaxKeyframes) return true;
            snapshot.Fail("The avatar has too many animation keys for Arclight to follow");
            return false;
        }

        // Beyond the bound the renderer is retained. Float curves only widen ranges, so they do not count.
        private static void CountBinding(AnimationRendererState state, string binding)
        {
            if (state.BindingKeys.Contains(binding)) return;
            if (state.BindingKeys.Count >= AnimationSnapshot.MaxBindingsPerRenderer) state.UnsupportedObjectCurve = true;
            else state.BindingKeys.Add(binding);
        }
    }

    internal sealed class AnimationRendererState
    {
        internal Renderer Renderer;
        internal readonly Dictionary<int, HashSet<Material>> SlotMaterials = new Dictionary<int, HashSet<Material>>();
        internal readonly Dictionary<string, HashSet<Texture>> TextureValues =
            new Dictionary<string, HashSet<Texture>>(StringComparer.Ordinal);
        // Distinct object curves (clip#id|path|property), bounded by MaxBindingsPerRenderer.
        internal readonly HashSet<string> BindingKeys = new HashSet<string>(StringComparer.Ordinal);
        // Material properties changed by float curves, e.g. "_MainTex_ST" or "_Color".
        internal readonly HashSet<string> FloatProperties = new HashSet<string>(StringComparer.Ordinal);
        // Keyed like the binding without "material.", e.g. "_MainTex_ST.z", "_Color.r" or "_Cutoff".
        internal readonly Dictionary<string, FloatRange> FloatRanges = new Dictionary<string, FloatRange>(StringComparer.Ordinal);

        internal void AddFloatRange(string component, FloatRange range)
        {
            var existing = FloatRanges.At(component);
            existing.Union(range);
        }
        internal bool HasTextureSwap;
        internal bool HasMeshBinding;
        internal bool RequiresObjectRewrite;
        internal bool UnsupportedObjectCurve;
        internal bool ComplexTextureCrossProduct;

        internal AnimationRendererState(Renderer renderer) => Renderer = renderer;
    }

    // Conservative bound on the values a float curve can produce.
    internal sealed class FloatRange
    {
        internal float Min = float.PositiveInfinity, Max = float.NegativeInfinity;
        internal bool Bounded = true;
        internal bool HasValues => Min <= Max;

        internal void Include(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) { Bounded = false; return; }
            if (value < Min) Min = value;
            if (value > Max) Max = value;
        }

        internal void Union(FloatRange other)
        {
            Bounded &= other.Bounded;
            if (other.HasValues) { Include(other.Min); Include(other.Max); }
        }

        // Every Unity curve segment is a cubic Bezier in value (Hermite tangents: 1/3 weights; weighted tangents: their own), so it stays within its
        // control values, overshoot included. An infinite tangent holds the first key's value. Wrap modes only repeat or hold segment values.
        internal static FloatRange OfCurve(Keyframe[] keys, bool unbounded)
        {
            var range = new FloatRange { Bounded = !unbounded };
            if (keys == null) return range;
            for (int i = 0; i < keys.Length; i++)
            {
                var a = keys[i];
                range.Include(a.value);
                if (i + 1 == keys.Length) continue;
                var b = keys[i + 1];
                if (float.IsInfinity(a.outTangent) || float.IsInfinity(b.inTangent)) continue;
                float dt = b.time - a.time;
                float outWeight = (a.weightedMode & WeightedMode.Out) != 0 ? a.outWeight : 1f / 3;
                float inWeight = (b.weightedMode & WeightedMode.In) != 0 ? b.inWeight : 1f / 3;
                range.Include(a.value + a.outTangent * outWeight * dt);
                range.Include(b.value - b.inTangent * inWeight * dt);
            }
            return range;
        }
    }

    internal sealed class VirtualObjectBinding
    {
        internal readonly VirtualClip Clip;
        internal readonly EditorCurveBinding Binding;

        internal VirtualObjectBinding(VirtualClip clip, EditorCurveBinding binding)
        {
            Clip = clip;
            Binding = binding;
        }
    }
}
