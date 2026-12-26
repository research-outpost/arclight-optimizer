using System;
using nadena.dev.ndmf;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // One per build: a list before the textures are generated, one after, one in NDMF's last phase.
    internal sealed class NdmfStage
    {
        private readonly BuildContext ctx;
        private readonly GameObject root;
        private readonly SubstitutionState state;
        private readonly PassReport report;
        private readonly Stage stage;
        private bool told, whole; // whole: nothing failed in the list that runs.

        internal static NdmfStage Of(BuildContext ctx) => ctx.GetState(c => new NdmfStage(c));

        private NdmfStage(BuildContext ctx)
        {
            this.ctx = ctx;
            root = ctx.AvatarRootObject;
            state = ctx.GetState<SubstitutionState>();
            report = new PassReport(root, line => state.Report?.Add(null, line), (category, bytes, detail, unmeasured) => state.Report?.AddSavings(category, bytes, detail, unmeasured));
            stage = new Stage(state.Settings, Read)
            {
                MeshesFinal = !state.Settings.MergedLater,
                Clips = AnimationRewriter.For(ctx),
                Keep = state.Replaced,
                Finished = report.Finished,
            };
        }

        private AvatarAnalysis Read()
        {
            // A tool still to build this avatar will add animation: everything that needs all of it stands down.
            if (state.AnimationIncomplete) return AvatarAnalysis.Incomplete(root);
            var avatar = AvatarAnalysis.Build(ctx);
            if (avatar.Complete || told) return avatar;
            told = true;
            BuildWarnings.Report(root, BuildWarnings.UnreadTitle, BuildWarnings.Unread, avatar.Advice);
            state.Report?.Add(null, ReportStops.Prefix + BuildWarnings.Unread);
            return avatar;
        }

        // New meshes stay in memory; NDMF saves what the avatar references at the end of the build.
        internal void BeforeTextures()
        {
            VertexStreamStripper.NewBuild(); // Compile results in memory last one build.
            ShaderAdapterRegistry.BeginScan(); // So do verdicts on shader sources.
            AnimatorLayerMerger.NewBuild();
            var settings = state.Settings;
            if (!settings.MergeDuplicates && !settings.Meshes && !settings.Audio) return;
            var totals = new MeshAndAudioOptimizer.Result();
            Run("Avatar-wide optimization", "passes", () => totals.Changed ? "Before that, Arclight " + totals + ". " : "", () =>
            {
                NetworkIdPins.Pin(root, line => report.Say(line, console: false)); // Before any pass can remove a PhysBone.
                stage.Run(Order.BeforeTextures(ctx, totals));
            });
            if (whole && totals.Changed)
            {
                Debug.Log("Arclight Optimizer: " + totals + " on " + root.name + ".");
                state.Report?.AddSavings("Audio", totals.AudioBytes, OptimizationLog.Count(totals.MonoAudio, "made mono") +
                    OptimizationLog.Count(totals.AudioClips, "duplicate merged", "duplicates merged") +
                    OptimizationLog.Count(totals.CompressedAudio, "re-encoded as Vorbis"), totals.AudioUnmeasured);
                state.Report?.AddSavings("Meshes", totals.MeshBytes, OptimizationLog.Count(totals.Meshes, "duplicate merged", "duplicates merged") +
                    OptimizationLog.Count(totals.Compacted, "index buffer halved", "index buffers halved") +
                    OptimizationLog.Count(totals.Stripped, "with unused vertex channels removed") +
                    OptimizationLog.Count(totals.FrozenShapes, "blend shape baked or removed", "blend shapes baked or removed") +
                    (totals.MergedInto > 0 ? totals.MergedRenderers + " merged into " + totals.MergedInto +
                        (totals.Contacts > 0 ? " (" + OptimizationLog.Plural(totals.Contacts, "material contact") + " followed the merge)" : "") + ", " : ""));
            }
            state.Report?.Refresh(root, state);
        }

        internal void AfterTextures()
        {
            Run("The last optimization steps", "steps", () => "", () => stage.Run(Order.AfterTextures(ctx, state)));
            BuildWarnings.Try("save which cache files this build used", CacheUsage.FlushUsage); // Every pass that uses cache files has run. The next build saves what this one could not.
            if (state.Report != null)
                try { foreach (string hint in CostHints.Collect(root, state.AnimationIncomplete ? null : stage.Avatar)) report.Say("You could: " + hint, console: false); }
                catch (Exception e) { Debug.LogException(e); }
            BuildWarnings.Try("report how long the steps took", () => { if (BuildTimings.Current?.Summary() is string timings) report.Say(timings); });
            BuildTimings.Current = null;
            state.Report?.Refresh(root, state);
        }

        // In NDMF's last phase, when the avatar is complete.
        internal void Last()
        {
            void Stopped(Exception e)
            {
                string text = "Turning off Read/Write on meshes stopped (" + e.GetType().Name + "); the avatar keeps a second copy of some meshes in memory.";
                BuildWarnings.Stopped(root, "Turning off Read/Write stopped", text);
                state.Report?.Add(null, ReportStops.Prefix + text);
            }
            stage.Failed = (pass, e) => Stopped(e);
            try { stage.Run(Order.Last(root, state.SourceMeshes)); }
            catch (Exception e) { Debug.LogException(e); Stopped(e); }
            state.Report?.Refresh(root, state);
        }

        // Never fails the build. Every pass after a failing one is skipped, also when nothing of its change is left, so say so.
        private void Run(string what, string steps, Func<string> before, Action list)
        {
            whole = true;
            void Stopped(Exception e)
            {
                whole = false;
                string step = BuildTimings.Running, title = what + " stopped part-way";
                string text = BuildWarnings.Stopped(root, title, title + (step != null ? " in " + step : "") + " (" + e.GetType().Name + ": " + e.Message + "); the " + steps + " after it were skipped. " + before());
                state.Report?.Add(null, ReportStops.Prefix + text);
            }
            stage.Failed = (pass, e) => Stopped(e);
            try { list(); }
            catch (Exception e) { Debug.LogException(e); Stopped(e); }
        }
    }
}
