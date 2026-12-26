using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEngine;

[assembly: ExportsPlugin(typeof(ResearchOutpost.AvatarTextureOptimizer.Editor.TextureOptimizerPlugin))]

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    public sealed class TextureOptimizerPlugin : Plugin<TextureOptimizerPlugin>
    {
        public override string QualifiedName => "dev.okarin.avatar-texture-optimizer";
        public override string DisplayName => "Arclight Optimizer";

        protected override void Configure()
        {
            // Avatar Optimizer acts from Resolving on, and some of its components remove themselves as they apply: check the conflict before its
            // first pass. Record exclusions here too, before Modular Avatar and VRCFury move bones out from under their Exclude component.
            InPhase(BuildPhase.Resolving).BeforePlugin("com.anatawa12.avatar-optimizer")
                .Run("Record exclusions and check for Avatar Optimizer", ctx =>
                {
                    Settings.Forget();
                    SourceTexels.BeginBuild();
                    BundleSizeEstimator.BeginBuild(); // A failed size estimate is tried again each build.
                    // Callback order the late hook depends on (idempotent and cheap).
                    RivalState.EnsureOrderingBeforeLate();
                    var config = ctx.AvatarRootObject.GetComponent<AvatarTextureOptimizer>();
                    // Uploads and Play Mode run the SDK hook that lists the project's assets before any tool starts. Other builds list them here
                    // (conservative: a tool's output so far counts as the user's own), never by an earlier build's list, which misses everything
                    // imported since.
                    if (config && config.enabled && !BuildOwnership.IsSdkBuild(ctx.AvatarRootObject)) BuildOwnership.Begin();
                    var state = ctx.GetState<SubstitutionState>();
                    BuildWarnings.Try("list the meshes of the scene", () => state.SourceMeshes = MeshReadWrite.Record(ctx.AvatarRootObject));
                    try { Exclusions.Record(ctx.AvatarRootObject); }
                    catch (Exception e)
                    {
                        // Going on would change what the user excluded.
                        state.StandsDown = true;
                        if (config && config.enabled)
                            state.WhyNothing = BuildWarnings.Stopped(ctx.AvatarRootObject, "This avatar was not optimized", "What Arclight has to leave alone could not be read (" + e.GetType().Name + "), so it changed nothing on this avatar.", e);
                    }
                    if (config && config.enabled && !state.StandsDown) state.StandsDown = AvatarOptimizerConflict.Report(ctx.AvatarRootObject);
                });
            // Avatar-wide passes before textures: only objects and material slots that survive are processed, and coverage is measured on the final
            // meshes. Then generation, then cropping of the generated textures, and the menu icons, which can share a texture that ships anyway. Does
            // not run alongside Avatar Optimizer (see AvatarOptimizerConflict). After Modular Avatar, so the analysis sees the hierarchy it leaves,
            // and after the tools that work from the avatar's own meshes, materials and textures (see NeighbourTools).
            NeighbourTools.Order(InPhase(BuildPhase.Optimizing).AfterPlugin("nadena.dev.modular-avatar"))
                .Run("Read settings and start the report", Prepare)
                .Then.Run("Avatar-wide optimizations", ctx => ImportBatch.Outside(ctx, c => NdmfStage.Of(c).BeforeTextures()))
                .Then.Run("Generate and apply optimized textures", ctx => ImportBatch.Outside(ctx, Textures))
                .Then.Run("Crop textures to the part their meshes sample", ctx => ImportBatch.Outside(ctx, c => NdmfStage.Of(c).AfterTextures()));
            // After every optimizer of the phase above, whatever its name: a later one may still read the meshes.
            InPhase(BuildPhase.PlatformFinish).Run("Turn off mesh Read/Write", ctx => NdmfStage.Of(ctx).Last());
        }

        private static void Prepare(BuildContext ctx)
        {
            BuildTimings.Current = null; // Never carry another avatar's timings.
            AnalyzerBuildNotes.Reset();
            if (Analyzer.AvatarAnalyzer.Building) AnalyzerBuildNotes.StillWrong = Analyzer.AvatarAnalyzer.StillWrong(ctx.AvatarRootObject);
            GenerationCoordinator.ImporterFallbacks = 0; // Diagnostics are per build, not per editor session.
            var config = ctx.AvatarRootObject.GetComponent<AvatarTextureOptimizer>();
            if (!config)
            {
                if (ctx.AvatarRootObject.GetComponentInChildren<AvatarTextureOptimizer>(true) is AvatarTextureOptimizer misplaced && misplaced)
                    BuildWarnings.Report(ctx.AvatarRootObject, "The Arclight Optimizer component is on the wrong object",
                        "It is on " + misplaced.name + ", where it does nothing: it works only on the avatar root, so this avatar was not optimized.",
                        "Move the component to the object with the VRC Avatar Descriptor.");
                return;
            }
            var state = ctx.GetState<SubstitutionState>();
            if (state.StandsDown)
            {
                if (state.WhyNothing != null)
                {
                    AnalyzerBuildNotes.Warning = state.WhyNothing;
                    var report = new OptimizationLog(EditorApplication.isPlayingOrWillChangePlaymode); // Else the previous build's would still be shown.
                    report.Add(null, ReportStops.Prefix + state.WhyNothing);
                    report.Emit(ctx.AvatarRootObject, state, AutomaticTextureOptimizer.CacheFolder);
                }
                UnityEngine.Object.DestroyImmediate(config);
                return;
            }
            AnalyzerBuildNotes.Ran = config.enabled;
            if (config.enabled) state.Report = new OptimizationLog(EditorApplication.isPlayingOrWillChangePlaymode);
            BuildTimings.Current = config.enabled ? new BuildTimings() : null;
            // Without scene reload, Play Mode cannot restore the original avatar: the texture pass declines (and says why), and nothing else may act
            // either.
            if (EditorApplication.isPlayingOrWillChangePlaymode && AutomaticTextureOptimizer.SceneReloadDisabled) return;
            var rivals = RivalState.Of(ctx.AvatarRootObject);
            state.Settings = Settings.Of(config, mergedLater: rivals.StructureChanges);
            if (state.Report != null) state.Report.MeshesCutLater = rivals.StructureChanges;
            // Arclight's eye installer and island hider keep an undo record on the avatar. The SDK strips it only after this build; its links to the
            // original meshes would keep every mesh pass off them.
            if (config.enabled)
                foreach (var record in ctx.AvatarRootObject.GetComponentsInChildren<MonoBehaviour>(true).Where(c => c && c.GetType().Namespace == "Arclight.EyeInstaller").ToList())
                    UnityEngine.Object.DestroyImmediate(record);
            // VRCFury keeps its components until the very end of the build and marks a built avatar with VRCFuryTest. Before it builds (manual bake,
            // or switched off for this kind of build), the animation, parameters and readers it will add are missing, so nothing that depends on the
            // animation may run. It skips any avatar without a VRCFury component, so an un-built avatar without any has complete animation and gets
            // the full passes; one it should have built still carries them, so stand down.
            state.AnimationIncomplete = config.enabled && rivals.AnimationIncomplete;
            if (state.AnimationIncomplete)
            {
                AnalyzerBuildNotes.VrcfuryStoodDown = true;
                const string pending = "VRCFury did not build this avatar before Arclight ran, so its animation was incomplete: everything that depends on it was skipped.";
                BuildWarnings.Report(ctx.AvatarRootObject, "VRCFury had not built this avatar", pending,
                    "Build or upload with VRCFury enabled. A manual bake causes this, and so would a VRCFury update that changes how it marks a built avatar.");
                state.Report.Add(null, ReportStops.Prefix + pending);
            }
            if (config.enabled && RivalState.Unrecognised(ctx.AvatarRootObject) is var (title, unrecognised, hint))
            {
                BuildWarnings.Report(ctx.AvatarRootObject, title, unrecognised, hint);
                state.Report.Add(null, ReportStops.Prefix + unrecognised);
            }
            // The late stage (PostOptimizerMerge) is an SDK build step, which only uploads and Play Mode run.
            if (config.enabled && !EditorApplication.isPlayingOrWillChangePlaymode && !BuildOwnership.IsSdkBuild(ctx.AvatarRootObject))
                state.Report.Add(null, ReportStops.Prefix + "This was not an upload, so the steps Arclight runs after every other tool were skipped (merging duplicate materials and animation clips" +
                    (rivals.StructureChanges ? ", and the mesh cleanup that waits for the other optimizer" : "") + "). Upload the original avatar rather than this baked copy.");
            state.Settings.Hand(ctx.AvatarRootObject);
            // Opt-in, PC only: BC7 -> BC1 halves opaque colour textures but can show banding.
            ChannelFormats.NarrowBc7 = state.Settings.NarrowOpaqueTextures;
            ChannelFormats.NarrowExcludedGuids = state.Settings.NarrowOpaqueTextures
                ? new HashSet<string>(config.narrowOpaqueExclude.Where(t => t)
                    .Select(t => AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(t))).Where(guid => guid.Length > 0))
                : null;
            if (config.enabled && !GeneratedTargetValidator.IsStandalone && Settings.SkippedOffPc(config) is string skipped) state.Report.Add(null, skipped);
        }

        private static void Textures(BuildContext ctx)
        {
            BuildTimings.Step("Texture pass");
            var config = ctx.AvatarRootObject.GetComponent<AvatarTextureOptimizer>();
            if (!config) return;
            var state = ctx.GetState<SubstitutionState>();
            Action<UnityEngine.Object, UnityEngine.Object> register =
                ReplacementRegistry.Register;
            // Clip merging alone still activates the virtual controller context: deactivating it commits every controller as a build-owned asset, so
            // the later hook can edit them safely.
            if (!config.enabled || !(config.optimizeTextures || config.mergeDuplicates || config.optimizeAnimations) ||
                (EditorApplication.isPlayingOrWillChangePlaymode && AutomaticTextureOptimizer.SceneReloadDisabled))
            {
                AutomaticTextureOptimizer.Run(ctx.AvatarRootObject, state, register);
                return;
            }
            using (var progress = new OptimizationProgress())
            {
                // This pass declares no compatible animator extension, so NDMF first commits preceding virtual edits. Inspect serialized
                // marker/legacy clips before activating our own virtual context, with no plugin pass in between.
                if (config.optimizeTextures)
                {
                    progress.Overall("Analyzing animation", 0, false);
                    try { state.SerializedAnimation = AnimationSnapshot.Inventory(ctx.AvatarRootObject); }
                    catch (Exception e)
                    {
                        // Coverage needs it, the rest of the pass does not. Thrown on, it would stop the upload.
                        AutomaticTextureOptimizer.Stopped(ctx.AvatarRootObject, state.Report, e);
                        config.optimizeTextures = false;
                    }
                }
                try
                {
                    progress.Overall("Preparing animation controllers", 0, false);
                    var animation = ctx.ActivateExtensionContext<VirtualControllerContext>();
                    AutomaticTextureOptimizer.Run(ctx.AvatarRootObject, state, register,
                        animationContext: animation, progress: progress);
                }
                finally
                {
                    ctx.DeactivateExtensionContext<VirtualControllerContext>();
                }
                // Unity can restore animated renderer defaults when the committed controller is assigned: reapply our material mapping after that
                // rebind (curves already reference the clones). Never edit a material through renderer.material.
                // When it stops, some slots hold the original again, which looks the same as its copy.
                try { TemporaryMaterialSubstituter.ReapplyAfterControllerCommit(ctx.AvatarRootObject, state); }
                catch (Exception e)
                {
                    string kept = "Putting the cleaned textures back after the animation was saved stopped (" + e.GetType().Name + "); some objects may keep their original textures.";
                    BuildWarnings.Stopped(ctx.AvatarRootObject, "Texture optimization stopped part-way", kept, e);
                    state.Report?.Add(null, ReportStops.Prefix + kept);
                }
            }
        }
    }

    // What the latest build said that the Analyzer shows as advice. Written by the build passes, reset when a build starts and before the Analyzer's
    // hidden build, read right after that build; changes nothing in a build.
    internal static class AnalyzerBuildNotes
    {
        internal static bool VrcfuryStoodDown;
        internal static Dictionary<string, List<string>> SkinnedWhyNot;
        // What AvatarAnalyzer.StillWrong found before any optimizer ran; null when NDMF did not run.
        internal static HashSet<string> StillWrong;
        // Ran: an enabled Arclight component was seen. Cancelled: the user cancelled a pass, which leaves the rest undone.
        internal static bool Ran, Cancelled;
        internal static string Warning; // The first thing that made Arclight do less than it could.
        internal static void Reset() { VrcfuryStoodDown = Ran = Cancelled = false; SkinnedWhyNot = null; StillWrong = null; Warning = null; }
    }

    internal sealed class SubstitutionState
    {
        public readonly Dictionary<Material, Material> Clones = new Dictionary<Material, Material>();
        public bool Applied;
        public bool Cancelled;
        // Everything is off until Prepare lets the build go ahead.
        internal Settings Settings = new Settings();

        internal void Replaced(UnityEngine.Object original, UnityEngine.Object replacement)
        {
            if (original is Texture from && replacement is Texture to) Settings.Follow(from, to);
            ReplacementRegistry.Register(original, replacement);
        }
        // Set before Avatar Optimizer runs when the avatar carries it; then no Arclight pass acts.
        internal bool StandsDown; // Arclight does nothing in this build, and has said why.
        internal string WhyNothing; // What it said, for the report and Proof; null when it stopped the build instead.
        // VRCFury has not built the avatar yet (see Prepare).
        internal bool AnimationIncomplete;
        // Non-asset meshes from before any pass ran; they belong to the user's scene (see MeshReadWrite.Record).
        internal HashSet<Mesh> SourceMeshes;
        public int AppliedTextures;
        public readonly HashSet<Texture> MergedDuplicates = new HashSet<Texture>();
        // Kept readable sources and their Read/Write-off copies (ReadableTextureCopies); ReadableDropped: those applied.
        internal Dictionary<Texture, Texture> ReadableDrops;
        internal readonly HashSet<Texture> ReadableDropped = new HashSet<Texture>();
        internal AnimationSnapshot SerializedAnimation;
        // From the texture pass, reused by the later crop pass (content-keyed and LRU-bounded).
        internal UvCoverageCache Coverage;
        public readonly GenerationSummary Summary = new GenerationSummary();
        // Started by the first pass, written by the texture pass, refreshed by later passes.
        internal OptimizationLog Report;
    }

    internal static class ReplacementRegistry
    {
        // For tools that follow references through the build. Information only: when the replacement already had its reference taken (e.g. a merge
        // host), NDMF refuses the record, and the pass carries on rather than stopping the build.
        internal static void Register(UnityEngine.Object original, UnityEngine.Object replacement)
        {
            if (!original || !replacement) throw new ArgumentNullException(original ? nameof(replacement) : nameof(original));
            ObjectRegistry.TryRegisterReplacedObject(ObjectRegistry.GetReference(original), replacement);
        }
    }
    internal static class ControllerCommit
    {
        private static VirtualControllerContext open;

        // Controllers something on the avatar plays, each with the object its clips' paths start from. NDMF also keeps the controller of an Animator
        // that is gone (a tool can delete its prefab's own after merging it, a pass can remove one): nothing plays that.
        internal static List<(object Key, Transform Owner, VirtualAnimatorController Controller)> Played(GameObject root, IEnumerable<KeyValuePair<object, VirtualAnimatorController>> controllers) =>
            controllers.Where(c => c.Value != null && !(c.Key is UnityEngine.Object gone && !gone))
                .Select(c => (c.Key, c.Key is Animator animator ? animator.transform : root.transform, c.Value)).ToList();

        // Without the root Animator's own, which VRChat replaces with the playable layers. It is often FX itself, left from recording clips, and
        // would count as a second animator moving all that FX moves.
        internal static List<(object Key, Transform Owner, VirtualAnimatorController Controller)> PlayedInGame(GameObject root, IReadOnlyCollection<KeyValuePair<object, VirtualAnimatorController>> controllers) =>
            Played(root, controllers).Where(c => !(c.Key is Animator animator && animator.gameObject == root && controllers.Any(o => o.Value != null && o.Key is Enum))).ToList();

        // Commits the controllers afterwards. Inside another Around they are open already, and the outer one commits.
        internal static void Around(BuildContext context, Action<VirtualControllerContext> use)
        {
            if (open != null) { use(open); return; }
            open = context.ActivateExtensionContext<VirtualControllerContext>();
            try { use(open); }
            finally
            {
                open = null;
                Preserving(context.AvatarRootObject, () => context.DeactivateExtensionContext<VirtualControllerContext>());
            }
        }

        // NDMF's commit (deactivating the virtual controller context) assigns every controller again, and a bound Animator then writes the defaults
        // of its last bind into animated slots: maybe materials a pass has since replaced, or slots it renumbered. Keep every slot as before the
        // commit, and rebind, so these materials become the captured defaults.
        internal static void Preserving(GameObject root, Action commit)
        {
            var renderers = root.GetComponentsInChildren<Renderer>(true).Where(r => r is MeshRenderer || r is SkinnedMeshRenderer).ToList();
            var before = renderers.ToDictionary(r => r, r => r.sharedMaterials);
            BuildTimings.Commit(commit);
            var changed = renderers.Where(r => r && !r.sharedMaterials.SequenceEqual(before[r])).ToList();
            if (changed.Count == 0) return;
            var animators = root.GetComponentsInChildren<Animator>(true).Where(a => a.runtimeAnimatorController)
                .ToDictionary(a => a, a => a.runtimeAnimatorController);
            foreach (var animator in animators.Keys) animator.runtimeAnimatorController = null;
            try { foreach (var renderer in changed) renderer.sharedMaterials = before[renderer]; }
            finally { foreach (var pair in animators) pair.Key.runtimeAnimatorController = pair.Value; }
        }
    }

    internal static class TemporaryMaterialSubstituter
    {
        internal static void ReapplyAfterControllerCommit(GameObject root, SubstitutionState state)
        {
            if (state.Clones.Count == 0) return;
            // Assigning a controller makes an Animator write back the defaults it captured when last bound (here, the original material slots) and
            // capture new ones. Unbind, apply the clones, rebind: the clones become the captured defaults, and a later controller reassignment
            // (d4rk's or VRCFury's) keeps them.
            var animators = root.GetComponentsInChildren<Animator>(true)
                .Where(animator => animator.runtimeAnimatorController)
                .ToDictionary(animator => animator, animator => animator.runtimeAnimatorController);
            foreach (var animator in animators.Keys) animator.runtimeAnimatorController = null;
            try
            {
                foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
                {
                    if (!(renderer is MeshRenderer) && !(renderer is SkinnedMeshRenderer)) continue;
                    // Apply skipped excluded renderers, so a clone only lands on their slots if they share a material with an optimized renderer.
                    if (Exclusions.Excluded(renderer)) continue;
                    var materials = renderer.sharedMaterials;
                    bool changed = false;
                    for (int slot = 0; slot < materials.Length; slot++)
                        if (materials[slot] && state.Clones.TryGetValue(materials[slot], out var replacement))
                        {
                            materials[slot] = replacement;
                            changed = true;
                        }
                    if (changed) renderer.sharedMaterials = materials;
                }
            }
            finally
            {
                foreach (var pair in animators) pair.Key.runtimeAnimatorController = pair.Value;
            }
        }

        private sealed class RendererAssignment
        {
            internal Renderer Renderer;
            internal Material[] Original;
            internal Material[] Replacement;
        }

        private sealed class CurveEdit
        {
            internal VirtualClip Clip;
            internal EditorCurveBinding Binding;
            internal ObjectReferenceKeyframe[] Original;
            internal ObjectReferenceKeyframe[] Replacement;
        }

        // buildRoot must be the NDMF build avatar, never a source scene avatar. Tests pass no scan so an earlier selection is re-checked against the
        // avatar as it is now.
        public static void Apply(GameObject buildRoot, SubstitutionState state,
            Action<UnityEngine.Object, UnityEngine.Object> register,
            TextureOptimizationManifest selected,
            Action<UnityEngine.Object, string> report = null,
            VirtualControllerContext animationContext = null,
            ScanResult preparedScan = null)
        {
            if (state.Applied) return;
            state.Applied = true;
            var config = buildRoot.GetComponent<AvatarTextureOptimizer>();
            if (!config) return;
            report = report ?? ((target, message) => { });
            bool restored = true;
            try
            {
                if (!config.enabled || !selected) return;
                var scan = preparedScan ?? TextureUsageScanner.Scan(buildRoot, animationContext);
                var replacements = new Dictionary<Texture, Texture>();
                foreach (var group in scan.Groups)
                {
                    var mapping = selected.mappings.FirstOrDefault(m => m.source == group.Source);
                    if (mapping == null) continue;
                    try
                    {
                        if (group.Warning != null) throw new InvalidOperationException(group.Warning);
                        if (IsUnsafeStandaloneSwap(group, scan.Animation))
                            throw new InvalidOperationException("Animated material or texture swaps require the NDMF virtual controller context; original texture retained.");
                        if (!FingerprintService.IsReady(mapping, FingerprintService.Recipe(group)))
                            throw new InvalidOperationException("Generated mapping changed during processing; original texture retained. Retry the build.");
                        if (!GeneratedTargetValidator.IsValidated(mapping))
                            throw new InvalidOperationException("Replacement has not passed import checks for the active build target; original texture retained.");
                        TextureSafety.Validate(mapping.replacement);
                        replacements.Add(group.Source, mapping.replacement);
                    }
                    catch (Exception e) { report(group.Source, e.Message); }
                }
                // Copies use the texture they duplicate, or its optimized replacement.
                int optimized = replacements.Count;
                // A kept readable source uses its Read/Write-off copy: the same texture, so it counts as kept, not optimized.
                var readableDropped = new List<Texture>();
                if (state.ReadableDrops != null)
                    foreach (var group in scan.Groups)
                        if (!replacements.ContainsKey(group.Source) && state.ReadableDrops.TryGetValue(group.Source, out var copy) && copy)
                        {
                            replacements.Add(group.Source, copy);
                            readableDropped.Add(group.Source);
                        }
                foreach (var pair in scan.Duplicates)
                {
                    if (IsUnsafeStandaloneSwap(scan.Groups.First(g => g.Source == pair.Value), scan.Animation))
                    {
                        report(pair.Key, OptimizationLog.DuplicateKeptPrefix + " animated swaps require the NDMF virtual controller context.");
                        continue;
                    }
                    replacements[pair.Key] = replacements.TryGetValue(pair.Value, out var target) ? target : pair.Value;
                }
                foreach (var pair in replacements) state.Settings.Follow(pair.Key, pair.Value);

                // Prepare every material, renderer array and virtual object curve before committing any change.
                var assignments = new List<RendererAssignment>();
                var prepared = new List<Material>();
                var curveEdits = new List<CurveEdit>();
                try
                {
                    foreach (var renderer in buildRoot.GetComponentsInChildren<Renderer>(true))
                    {
                        if (!(renderer is MeshRenderer) && !(renderer is SkinnedMeshRenderer)) continue;
                        // Even where an excluded renderer holds an optimized texture in an unused slot.
                        if (Exclusions.Excluded(renderer)) continue;
                        string path = AnimationUtility.CalculateTransformPath(renderer.transform, buildRoot.transform);
                        var originalSlots = renderer.sharedMaterials;
                        var replacementSlots = (Material[])originalSlots.Clone();
                        bool changed = false;
                        for (int i = 0; i < replacementSlots.Length; i++)
                        {
                            var original = replacementSlots[i];
                            if (!original) continue;
                            var clone = PrepareClone(original, replacements, state, prepared);
                            if (!clone) continue;
                            replacementSlots[i] = clone;
                            changed = true;
                        }
                        if (changed)
                            assignments.Add(new RendererAssignment { Renderer = renderer, Original = originalSlots, Replacement = replacementSlots });

                        var animation = scan.Animation;
                        if (animation != null && animation.Renderers.TryGetValue(path, out var stateForRenderer))
                        {
                            foreach (var candidates in stateForRenderer.SlotMaterials.Values)
                                foreach (var candidate in candidates.Where(m => m))
                                    PrepareClone(candidate, replacements, state, prepared);
                        }
                    }

                    // Object-swap curves must not aim an excluded renderer at a clone either. Curve paths are animator-object-relative: exact for the
                    // root Animator; each nested Animator's transform prefix is tried too, so curves bound relative to one still hit the exclusion.
                    var excludedPaths = new HashSet<string>(buildRoot.GetComponentsInChildren<Renderer>(true)
                        .Where(r => (r is MeshRenderer || r is SkinnedMeshRenderer) && Exclusions.Excluded(r))
                        .Select(r => AnimationUtility.CalculateTransformPath(r.transform, buildRoot.transform)), StringComparer.Ordinal);
                    var animatorPrefixes = buildRoot.GetComponentsInChildren<Animator>(true)
                        .Where(a => a && a.transform != buildRoot.transform)
                        .Select(a => AnimationUtility.CalculateTransformPath(a.transform, buildRoot.transform) + "/")
                        .Distinct().ToList();
                    PrepareCurveEdits(scan.Animation, replacements, state, curveEdits, excludedPaths, animatorPrefixes);
                    foreach (var pair in state.Clones) register?.Invoke(pair.Key, pair.Value);
                    // NDMF's registry keys each replacement once (TryRegisterReplacedObject refuses a second reference), so only the first copy of a
                    // source can be recorded as replaced by it. Register one per source instead of relying on the refusals.
                    foreach (var pair in replacements.Where(p => scan.Duplicates.ContainsKey(p.Key))
                        .GroupBy(p => scan.Duplicates[p.Key]).Select(g => g.First()))
                        register?.Invoke(pair.Key, scan.Duplicates[pair.Key]);
                    foreach (var pair in replacements.Where(p => !scan.Duplicates.ContainsKey(p.Key)))
                        register?.Invoke(pair.Key, pair.Value);

                    foreach (var edit in curveEdits) edit.Clip.SetObjectCurve(edit.Binding, edit.Replacement);
                    foreach (var assignment in assignments) assignment.Renderer.sharedMaterials = assignment.Replacement;
                    state.AppliedTextures = optimized;
                    state.ReadableDropped.UnionWith(readableDropped);
                    state.MergedDuplicates.UnionWith(replacements.Keys.Where(scan.Duplicates.ContainsKey));
                }
                catch
                {
                    // Restore curves and renderer arrays committed before the failure, then release only temporary clones of this transaction.
                    foreach (var edit in curveEdits)
                    {
                        try { edit.Clip.SetObjectCurve(edit.Binding, edit.Original); }
                        catch { restored = false; /* retain the original exception */ }
                    }
                    foreach (var assignment in assignments)
                    {
                        try { assignment.Renderer.sharedMaterials = assignment.Original; }
                        catch { restored = false; /* retain the original exception */ }
                    }
                    if (restored) foreach (var material in prepared) UnityEngine.Object.DestroyImmediate(material);
                    state.Clones.Clear();
                    throw;
                }
            }
            catch (Exception e)
            {
                string aborted = OptimizationLog.NotPutOn + " (" + ReportStops.Reason(e).TrimEnd('.') + ")" +
                    (restored ? "; it keeps its original textures." : ", and not all of them could be taken back. Look at the avatar before uploading.");
                BuildWarnings.Stopped(buildRoot, "Texture optimization stopped", aborted, e);
                report(config, ReportStops.Prefix + aborted);
            }
            finally { UnityEngine.Object.DestroyImmediate(config); }
        }

        private static bool IsUnsafeStandaloneSwap(TextureGroup group, AnimationSnapshot animation)
        {
            if (animation == null || animation.HasVirtualContext || !animation.HasObjectCurves) return false;
            return group.Uses.Any(use => animation.Renderers.TryGetValue(use.RendererPath, out var state) &&
                                         state.RequiresObjectRewrite);
        }

        private static Material PrepareClone(Material original, Dictionary<Texture, Texture> replacements,
            SubstitutionState state, List<Material> prepared)
        {
            if (!original) return null;
            if (state.Clones.TryGetValue(original, out var existing)) return existing;
            var properties = original.GetTexturePropertyNames().Where(p =>
                original.GetTexture(p) && replacements.ContainsKey(original.GetTexture(p))).ToArray();
            if (properties.Length == 0) return null;
            // Keep the name: Poiyomi names its Rename Animated properties after the material when it locks it, which is after this.
            var clone = new Material(original) { name = original.name };
            foreach (string property in properties)
                clone.SetTexture(property, replacements[original.GetTexture(property)]);
            prepared.Add(clone);
            state.Clones.Add(original, clone);
            return clone;
        }

        private static void PrepareCurveEdits(AnimationSnapshot animation, Dictionary<Texture, Texture> replacements,
            SubstitutionState state, List<CurveEdit> edits, HashSet<string> excludedPaths, List<string> animatorPrefixes)
        {
            if (animation == null || !animation.CanRewriteObjectCurves) return;
            foreach (var group in animation.ObjectBindings.GroupBy(b => b.Clip))
            {
                var clip = group.Key;
                foreach (var binding in group.Select(b => b.Binding).Distinct())
                {
                    // By exact root-Animator path, or any nested Animator's prefix (over-approximating only declines a rewrite: the excluded renderer
                    // keeps its original materials).
                    if (excludedPaths.Contains(binding.path) || animatorPrefixes.Any(p => excludedPaths.Contains(p + binding.path))) continue;
                    var original = clip.GetObjectCurve(binding);
                    if (original == null) continue;
                    var replacement = (ObjectReferenceKeyframe[])original.Clone();
                    bool changed = false;
                    for (int i = 0; i < replacement.Length; i++)
                    {
                        var value = replacement[i].value;
                        if (value is Material material && state.Clones.TryGetValue(material, out var clone))
                        {
                            replacement[i].value = clone;
                            changed = true;
                        }
                        else if (value is Texture texture && replacements.TryGetValue(texture, out var optimized))
                        {
                            replacement[i].value = optimized;
                            changed = true;
                        }
                    }
                    if (!changed) continue;
                    edits.Add(new CurveEdit { Clip = clip, Binding = binding, Original = original, Replacement = replacement });
                }
            }
        }
    }
}
