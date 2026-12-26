using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using nadena.dev.ndmf;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // NDMF's "Manual bake avatar" runs the whole build in one AssetDatabase editing batch, which imports nothing until it ends: a pass that writes a
    // file and loads it back gets nothing. Stages that make files run outside the batch, reopened afterwards.
    internal static class ImportBatch
    {
        internal static void Outside(BuildContext context, Action<BuildContext> stage)
        {
            // Uploads and Play Mode are never inside one; with Arclight off no stage makes a file.
            bool never = EditorApplication.isPlayingOrWillChangePlaymode || BuildOwnership.IsSdkBuild(context.AvatarRootObject) || !context.GetState<SubstitutionState>().Settings.Enabled;
            int left = 0;
            try
            {
                for (; !never && left < 8 && !Imports(); left++) AssetDatabase.StopAssetEditing();
                stage(context);
            }
            finally { for (; left > 0; left--) AssetDatabase.StartAssetEditing(); }
        }

        private const string Probe = "__ArclightImportProbe_";

        [InitializeOnLoadMethod]
        private static void ScheduleSweep() => EditorApplication.delayCall += Sweep;

        // Left by a build killed between making and deleting its file (below). Only names Arclight makes.
        internal static void Sweep()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return; // It loads scripts too, but must not change the project.
            foreach (string path in Directory.GetFiles("Assets", Probe + "*.txt").Select(p => p.Replace('\\', '/')).Where(p => Regex.IsMatch(p, "/" + Probe + "[0-9a-f]{32}\\.txt$")))
                Delete(path);
        }

        private static void Delete(string path)
        {
            try { if (!AssetDatabase.DeleteAsset(path)) { File.Delete(path); File.Delete(path + ".meta"); } }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { } // Held by another program: the next sweep takes it.
        }

        // Unity has no public way to ask whether a batch is open: import a file and see.
        private static bool Imports()
        {
            string path = "Assets/" + Probe + Guid.NewGuid().ToString("N") + ".txt";
            try
            {
                File.WriteAllText(path, "Safe to delete.");
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                return AssetDatabase.LoadAssetAtPath<TextAsset>(path);
            }
            finally { Delete(path); }
        }
    }
}
