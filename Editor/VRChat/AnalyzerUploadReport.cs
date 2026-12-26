using System.Linq;
using ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer;
using UnityEditor;
using UnityEngine;
using VRC.SDKBase.Editor.BuildPipeline;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Optional (Arclight Analyzer window): on upload, lists the avatar's problems in the console before any build step runs. Never stops the upload
    // or changes the avatar. Play Mode and the Analyzer's own build check are left alone.
    internal sealed class AnalyzerUploadReport : IVRCSDKPreprocessAvatarCallback
    {
        // Before NDMF, Modular Avatar and VRCFury, so the avatar is checked as authored.
        public int callbackOrder => -100000;

        public bool OnPreprocessAvatar(GameObject avatarGameObject)
        {
            if (!AnalyzerWindow.ReportOnUpload || AvatarAnalyzer.Building || EditorApplication.isPlayingOrWillChangePlaymode) return true;
            try
            {
                // Left out: problems upload tools may fix (missing parameters, menus, the budget, unused entries, animated or driven names they add,
                // Write Defaults VRCFury evens out). Those need the window's check of the uploaded version.
                var ignored = AnalyzerWindow.IgnoredOnOriginal(avatarGameObject);
                var all = AvatarAnalyzer.Group(AvatarAnalyzer.Check(avatarGameObject, images: false));
                bool evened = RivalState.EvensOutWriteDefaults(avatarGameObject, all.Any(f => f.Key.StartsWith("wd|", System.StringComparison.Ordinal)));
                var findings = all
                    .Where(f => f.Severity != Severity.TidyUp && !AnalyzerWindow.IsIgnored(ignored, f) && !AvatarAnalyzer.Breakage(f) && !f.Key.StartsWith("unused|", System.StringComparison.Ordinal)
                        && !f.Key.StartsWith("path|", System.StringComparison.Ordinal) && f.Key != "driver"
                        && !(evened && (f.Key.StartsWith("wd|", System.StringComparison.Ordinal) || f.Key.StartsWith("emptywd|", System.StringComparison.Ordinal)))).ToList();
                if (findings.Count == 0) return true;
                Debug.LogWarning("Arclight Analyzer: " + AvatarAnalyzer.N(findings.Count, "problem") + " on " + avatarGameObject.name + " (Tools > Arclight > Analyzer for details).");
                foreach (var finding in findings)
                    Debug.LogWarning("Arclight Analyzer [" + (finding.Severity == Severity.Broken ? "Broken" : "Worth checking") + "] " + finding.Title + ". " + finding.Detail + " How to fix: " + finding.Fix);
            }
            catch (System.Exception e) { Debug.LogWarning("Arclight Analyzer: the upload check failed and was skipped: " + e.Message); }
            return true;
        }
    }
}
