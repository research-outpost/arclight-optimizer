using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // A build may only write what did not exist when it started: covers the generated assets of NDMF, VRCFury, d4rk and any future tool without
    // naming folders. An SDK callback takes the set before every preprocess hook (VRCFury at -10000 is the earliest third-party one) and mirrors it
    // to a file, as a domain reload mid-build would lose it. No snapshot (tests, Play Mode before the callback): the conservative folder rule
    // applies.
    internal static class BuildOwnership
    {
        private const string NdmfGenerated = "Packages/nadena.dev.ndmf/__Generated/";
        private static readonly string SnapshotFile = "Library/AvatarTextureOptimizer/ownership-snapshot.txt";

        private static HashSet<string> sourcePaths;
        private static bool snapshotChecked;

        // Set by the hook that runs before any other tool.
        private static GameObject sdkBuild;
        internal static void BeginSdkBuild(GameObject avatar) { sdkBuild = avatar; Begin(); }

        // Not for Play Mode, NDMF's manual bake or any other caller of NDMF.
        internal static bool IsSdkBuild(GameObject avatar) => avatar && sdkBuild == avatar;

        // SDK build: called at its start, before any other tool. Any other build: before Arclight's first pass.
        internal static void Begin()
        {
            try
            {
                sourcePaths = new HashSet<string>(AssetDatabase.GetAllAssetPaths()
                    .Where(path => !path.StartsWith(NdmfGenerated, StringComparison.Ordinal) && !D4rkOrdering.IsD4rkOutputPath(path)),
                    StringComparer.Ordinal);
                snapshotChecked = true;
                Directory.CreateDirectory(Path.GetDirectoryName(SnapshotFile));
                File.WriteAllLines(SnapshotFile, sourcePaths);
            }
            catch (Exception e)
            {
                Debug.LogWarning("Arclight Optimizer: could not snapshot the project's assets; only known generated folders are writable. " + e.Message);
                sourcePaths = null;
                snapshotChecked = true;
            }
        }

        internal static bool IsBuildOwned(UnityEngine.Object asset)
        {
            if (!asset) return false;
            string path = AssetDatabase.GetAssetPath(asset);
            if (path.Length == 0) return true; // In memory: made during this build.
            // Unity's own assets ("Library/unity default resources") are in no asset list.
            if (!path.StartsWith("Assets/", StringComparison.Ordinal) && !path.StartsWith("Packages/", StringComparison.Ordinal)) return false;
            if (LoadSnapshot()) return !sourcePaths.Contains(path);
            // No snapshot: only containers known to be build-generated are editable.
            return path.StartsWith(NdmfGenerated, StringComparison.Ordinal) || D4rkOrdering.IsD4rkOutput(asset);
        }

        // Returns tests and tooling to the folder rule, no snapshot left behind.
        internal static void Reset()
        {
            sourcePaths = null;
            snapshotChecked = false;
            try { if (File.Exists(SnapshotFile)) File.Delete(SnapshotFile); } catch (Exception) { }
        }

        private static bool LoadSnapshot()
        {
            if (snapshotChecked) return sourcePaths != null;
            snapshotChecked = true;
            try
            {
                if (!File.Exists(SnapshotFile)) return false;
                sourcePaths = new HashSet<string>(File.ReadAllLines(SnapshotFile), StringComparer.Ordinal);
                return true;
            }
            catch (Exception) { sourcePaths = null; return false; }
        }
    }
}
