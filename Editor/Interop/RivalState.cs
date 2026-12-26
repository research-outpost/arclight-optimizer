using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // What the optional third-party optimizers mean for this avatar. The only type a pass may ask: no pass names a rival, so the core runs with
    // neither installed. Detection by type name and reflection (see D4rkOrdering/VrcfuryInterop), never a compile-time reference.
    internal sealed class RivalState
    {
        internal bool D4rkWillRun;
        internal bool VrcfuryPresent;
        internal bool VrcfuryBuilt;

        // Adding or removing a package reloads the domain, so the list cannot go stale.
        internal static readonly HashSet<string> Packages = new HashSet<string>(UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages().Select(p => p.name));

        // d4rk rewrites meshes, bones or clips around Arclight: before its merge it reads what a pass removed (a pruned bone list changes its
        // rounding), or it runs after and invalidates the proof. A pass whose output feeds that stays out. VRCFury that already built has finished
        // writing; if not, see AnimationIncomplete.
        internal bool StructureChanges => D4rkWillRun;

        // VRCFury will build this avatar but has not yet: its objects, readers and clips are missing, so proofs from the animation are unsound until
        // the later stage. Switched off for this run it never builds: the authored animation is final.
        internal bool AnimationIncomplete => VrcfuryPresent && !VrcfuryBuilt && VrcfuryInterop.WillBuildThisRun();

        // Whether a component could read animator parameters through data this scan cannot see. The caller handles Udon; this covers d4rk Fighting
        // Actions.
        internal static bool ReadsParametersOutsideTheScan(Type type) => D4rkOrdering.ReadsParameters(type);

        // Whether a build tool will change the states' Write Defaults; mixed: they differ now.
        internal static bool EvensOutWriteDefaults(GameObject root, bool mixed) => VrcfuryInterop.Present(root) && VrcfuryInterop.EvensOutWriteDefaults(root, mixed);

        // A build tool's note for its own inspector: nothing reads it in game.
        internal static bool IsEditorNote(Type type) => VrcfuryInterop.IsDebugInfo(type);
        // Of a tool that can merge controllers and rename parameters at upload.
        internal static bool WiresAtUpload(Type type) => VrcfuryInterop.IsComponent(type);
        // Of a tool that has built this avatar: it only waits to be removed, so what it names is not in use.
        internal bool Spent(Type type) => VrcfuryBuilt && VrcfuryInterop.IsComponent(type);
        // Saved by another optimizer for its latest build only.
        internal static bool IsBuildOutput(string assetPath) => D4rkOrdering.IsD4rkOutputPath(assetPath);
        // Written by a build tool into its own temporary folder.
        internal static bool IsToolCopy(string assetPath) => VrcfuryInterop.IsTempCopy(assetPath);

        // Whether a tool that runs later puts same-sized textures of materials it merges into texture arrays, and whether it can with this shader's.
        internal static bool MergesTextures(GameObject root) => D4rkOrdering.MergesTextures(root);
        internal static bool MergesTexturesOf(Shader shader) => D4rkOrdering.MergesTexturesOf(shader);

        // d4rk ran before Arclight despite the ordering fix: report it, not silently keep unoptimized materials. Null when d4rk is absent or has not
        // run.
        internal static string OrderingWarning(Renderer[] renderers) => D4rkOrdering.RanBeforeWarning(renderers);

        // Objects the user told an optimizer running after Arclight to leave alone. Null when unreadable: merge nothing then, as a mesh could be such
        // an object.
        internal static HashSet<Transform> LeftAlone(GameObject root) =>
            !D4rkOrdering.MayRun(root) ? new HashSet<Transform>() : D4rkOrdering.Unrecognised(root) ? null : D4rkOrdering.Excluded(root);

        // For an installed optimizer Arclight cannot read; null when there is none.
        internal static (string Title, string Text, string Hint)? Unrecognised(GameObject root) => !D4rkOrdering.MayRun(root) || !D4rkOrdering.Unrecognised(root) ? ((string, string, string)?)null :
            ("This version of d4rkAvatarOptimizer is not recognised",
             "Arclight could not read d4rkAvatarOptimizer's settings, so it assumes that d4rk will run. Arclight merges no meshes on this avatar.",
             "Update Arclight Optimizer. If it is up to date, please report this with the version of d4rkAvatarOptimizer.");

        // Keeps the optimizer that runs before Arclight's late hook there (see D4rkOrdering). Null: nothing to order; never an error.
        internal static bool? EnsureOrderingBeforeLate() => D4rkOrdering.EnsureNdmfFirst();

        internal static RivalState Of(GameObject root) => Detect(root);

        internal static RivalState Detect(GameObject root)
        {
            if (!root) return new RivalState();
            return new RivalState
            {
                D4rkWillRun = D4rkOrdering.MayRun(root),
                VrcfuryPresent = VrcfuryInterop.Present(root),
                VrcfuryBuilt = VrcfuryInterop.Built(root),
            };
        }
    }
}
