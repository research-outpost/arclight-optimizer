using System;
using System.Collections.Generic;
using nadena.dev.ndmf;
using nadena.dev.ndmf.localization;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Shows a build where Arclight did less than it could (stood down, or a pass stopped part-way) as a non-fatal warning in NDMF's error window, not
    // only in the Console. Outside a build NDMF just logs it.
    internal static class BuildWarnings
    {
        private const string Key = "arclight.warning";

        private static readonly Dictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Key] = "Arclight Optimizer: {0}",
            [Key + ":description"] = "{1}",
            [Key + ":hint"] = "{2}",
        };

        private static readonly Localizer Localizer = new Localizer("en-US", () =>
            new List<(string, Func<string, string>)> { ("en-US", key => English.TryGetValue(key, out var value) ? value : null) });

        internal const string UnreadTitle = "The avatar could not be fully read",
            Unread = "Arclight could not read all of this avatar's animation or components, so every optimization that depends on them was skipped.";

        // For a step that threw. Returns what NDMF's window says. e: null when the Console has it already.
        internal static string Stopped(GameObject root, string title, string sentence, Exception e = null)
        {
            if (e != null) Debug.LogException(e);
            string text = sentence.TrimEnd(' ', '.') + ". The Console has the details.";
            Report(root, title, text, "Please report this with the Console's exception. The avatar still builds; it is just optimized less.");
            return text;
        }

        // For what nothing on the avatar depends on: a failure only reaches the Console and the build goes on.
        internal static void Try(string what, Action action)
        {
            try { action(); }
            catch (Exception e) { Debug.LogWarning("Arclight Optimizer: could not " + what + ": " + e.GetType().Name + ": " + e.Message); }
        }

        internal static void Report(GameObject root, string title, string description, string hint)
        {
            AnalyzerBuildNotes.Warning ??= title;
            ErrorReport.ReportError(Localizer, ErrorSeverity.NonFatal, Key, title, description, hint);
            Debug.LogWarning("Arclight Optimizer: " + title + ". " + description + " (" + (root ? root.name : "") + ")");
        }
    }
}
