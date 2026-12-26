using System;
using System.Collections.Generic;
using System.Linq;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using VRC.SDKBase.Editor.BuildPipeline;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // The last step of an upload, after every other optimizer, for tests that play that optimizer. The only place here that knows how a build asks
    // for the step.
    internal static class LateStage
    {
        // What exists now is the creator's; what a test makes later counts as made by the build.
        internal static void BeginBuild() => BuildOwnership.Begin();

        // Runs the step alone, on meshes and what else is asked for. Returns the lines it logged.
        internal static List<string> Run(GameObject avatar, bool duplicates = false, bool animations = false, bool danceWorlds = false, bool thinDances = false)
        {
            AssetDatabase.SaveAssets();
            Exclusions.Record(avatar); // As the first step of a build does.
            new Settings { Meshes = true, MergedLater = true, MergeDuplicates = duplicates, Animations = animations, KeepMmdShapes = danceWorlds, ThinDances = thinDances }.Hand(avatar);
            var said = new List<string>();
            void Hear(string text, string stack, LogType type) => said.Add(text);
            Application.logMessageReceived += Hear;
            try
            {
                var stage = TypeCache.GetTypesDerivedFrom<IVRCSDKPreprocessAvatarCallback>().Single(t => t.Name == "PostOptimizerMerge");
                if (!((IVRCSDKPreprocessAvatarCallback)Activator.CreateInstance(stage, true)).OnPreprocessAvatar(avatar)) throw new InvalidOperationException("The last step stopped the upload.");
            }
            finally
            {
                Application.logMessageReceived -= Hear;
                // Kept by the avatar's name, for the tests that follow.
                var nothing = new GameObject(avatar.name);
                Exclusions.Record(nothing);
                UnityEngine.Object.DestroyImmediate(nothing);
            }
            return said;
        }
    }
}
