using System;
using System.Collections.Generic;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // After the other optimizers, on already saved assets. Only what this build made may change: never a source asset.
    internal static class LateStage
    {
        internal static void Run(GameObject avatar)
        {
            // NDMF has already removed the component, so its build hands the settings over.
            var settings = Settings.Take(avatar);
            if (settings != null && settings.Enabled && !Application.isPlaying) UnusedVariants.Begin(avatar.name);
            if (settings == null || !settings.MergeDuplicates && !settings.Animations && !settings.LateMeshes) return;
            var lines = new List<string>();
            var report = new PassReport(avatar, lines.Add);
            // NDMF's window is closed by now: only the report, the Console and Proof hear of these.
            void Warn(string title, string console, string line)
            {
                AnalyzerBuildNotes.Warning ??= title;
                Debug.LogWarning("Arclight Optimizer: " + console + " (" + avatar.name + ")");
                lines.Add(ReportStops.Prefix + line);
            }
            // Optimization only: never fail the upload. The exception's stack shows which step stopped.
            void Stopped(Exception e) => Warn("The late optimization stage stopped", "the late optimization stage stopped: " + e.Message, "Arclight's last steps stopped: " + e.GetType().Name + ": " + e.Message.TrimEnd(' ', '.') + ". Changes made before that stay, and the upload continues.");
            try
            {
                var saved = new SavedControllers(avatar, VRChatPlatformAnimatorBindings.Instance);
                bool told = false;
                AvatarAnalysis Read()
                {
                    if (RivalState.Of(avatar).AnimationIncomplete) return AvatarAnalysis.Incomplete(avatar);
                    var read = saved.Read();
                    if (!read.Complete && !told) Warn(BuildWarnings.UnreadTitle, BuildWarnings.UnreadTitle + ". " + BuildWarnings.Unread + " " + read.Advice, BuildWarnings.Unread);
                    told |= !read.Complete;
                    return read;
                }
                var stage = new Stage(settings, Read)
                {
                    MeshesFinal = true, Clips = saved.Curves(), MayReplace = SavedControllers.BuildAsset, Keep = SaveBeside,
                    Finished = report.Finished, Failed = (pass, e) => Stopped(e),
                };
                // Objects another optimizer merged lose their identity, so an avatar with excluded objects keeps its meshes as left.
                stage.Run(Order.Late(saved, SaveBeside, meshes: settings.LateMeshes && !Exclusions.Any(avatar)));
                if (settings.LateMeshes && Exclusions.Any(avatar)) report.Say(AfterOthers.MeshesKept);
            }
            catch (Exception e) { Debug.LogException(e); Stopped(e); }
            OptimizationLog.AppendLate(avatar, lines);
        }

        // NDMF has already saved the build's assets, and the SDK saves the avatar as a prefab: an unsaved mesh made here would be lost from the
        // upload, so each goes into the file of the one it replaces.
        private static void SaveBeside(Object original, Object by)
        {
            if (!SavedControllers.BuildAsset(original)) throw new InvalidOperationException((original ? original.name : "An object") + " is not one of this build's own assets.");
            AssetDatabase.AddObjectToAsset(by, AssetDatabase.GetAssetPath(original));
        }
    }
}
