using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine.SceneManagement;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // The report's part on what did not run: first in it, and shown by the component. The report itself is the memory: it outlives a restart, and the
    // next build writes it anew.
    internal static class ReportStops
    {
        internal const string Heading = "What did not run";
        private const string NotAnUpload = "This was not an upload"; // Expected in a manual bake, so no reason to warn.

        // Put in front of a line by whoever stops, like "You could: " and "Why not: ". Never shown: the heading says it.
        internal const string Prefix = "Did not run: ";

        internal static bool Is(string message) => message.StartsWith(Prefix, StringComparison.Ordinal);

        // Arclight's own refusals are InvalidOperationExceptions with a sentence for the user. Anything else is a fault, whose type helps to find it;
        // so is one a library threw ("Sequence contains no elements").
        internal static bool Unexpected(Exception e) => !(e is OperationCanceledException ||
            e is InvalidOperationException && (e.TargetSite == null || e.TargetSite.Module.Assembly == typeof(ReportStops).Assembly));

        internal static string Faults(List<string> textures) => Prefix + OptimizationLog.Plural(textures.Count, "texture") +
            " could not be cleaned because of an error in Arclight. Please report this: " + textures[0];

        internal static string Reason(Exception e) => Unexpected(e) ? e.GetType().Name + ": " + e.Message : e.Message;

        // Adds to the section in a report already written.
        internal static string Insert(string report, IEnumerable<string> messages) =>
            ReportSections.Insert(report, Heading, messages.Select(ReportSections.Plain));

        internal static List<string> Read(string report)
        {
            var section = Regex.Match(report, "^" + Heading + "\r?\n((?:- .*\n|  .*\n)*)", RegexOptions.Multiline);
            return Regex.Matches(section.Groups[1].Value, @"^- (.*\n(?:  .*\n)*)", RegexOptions.Multiline).Cast<Match>().Select(m => Regex.Replace(m.Groups[1].Value, @"\s+", " ").Trim())
                .Where(line => !line.StartsWith(NotAnUpload)).ToList();
        }

        private static (string Path, DateTime Written, string Scenes, string Text) shown;
        // Without NDMF's preview scene: in its package, can be open beside any avatar.
        private static List<string> OpenScenes => Enumerable.Range(0, SceneManager.sceneCount).Select(i => SceneManager.GetSceneAt(i).path).Where(path => !path.StartsWith("Packages/", StringComparison.Ordinal)).ToList();

        // The build's copy goes into the active scene, which need not be the avatar's, so the report names every open one; none when one has no file
        // yet, as the avatar can be in that.
        internal static string SceneLines(List<string> open = null) => (open ??= OpenScenes).Contains("") ? "" : string.Concat(open.Select(path => "Scene: " + path + "\n"));

        // Avatars of one name share a report file, so one from a scene that is not open is about another avatar. (Two of one name in the same scene
        // cannot be told apart: the build only sees a copy.) A scene whose file is gone was renamed or moved: can be any.
        internal static bool FromAnOpenScene(string report, List<string> open)
        {
            var scenes = Regex.Matches(report, @"^Scene: (.*?)\r?$", RegexOptions.Multiline).Cast<Match>().Select(m => m.Groups[1].Value).ToList();
            return scenes.Count == 0 || scenes.Any(scene => open.Contains(scene) || !File.Exists(scene));
        }

        // About the last build, or null. The inspector asks on every repaint, so a report is read once.
        internal static string Warning(string path)
        {
            if (path == null) return null;
            try
            {
                var written = File.GetLastWriteTimeUtc(path);
                var open = OpenScenes;
                string scenes = string.Join("|", open);
                if (shown.Path != path || shown.Scenes != scenes || shown.Written != written)
                {
                    string report = File.ReadAllText(path);
                    var stops = FromAnOpenScene(report, open) ? Read(report) : new List<string>();
                    shown = (path, written, scenes, stops.Count == 0 ? null : "In the last build, part of Arclight did not run. The avatar still builds; it is just optimized less.\n\n" +
                        string.Join("\n", stops.Take(3)) + (stops.Count > 3 ? "\n..." : "") + "\n\nThis message goes away after a build where everything runs.");
                }
                return shown.Text;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
    }
}
