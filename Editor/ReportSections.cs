using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Passes hand over finished sentences, so which part a line belongs in is told by its words.
    internal static class ReportSections
    {
        internal const string Hints = "What you could do", Reasons = "Why some things stayed as they are", Done = "What was done",
            Late = "What was done after every other tool", Textures = "Textures", BugReport = "For a bug report";
        private static readonly string[] Order = { ReportStops.Heading, "Saved this build", Hints, Reasons, Done, Late, Textures, BugReport };

        private static readonly Regex Hint = new Regex(@"^You could: |^Unsupported Shaders is on");
        private static readonly Regex Reason = new Regex(@"^Why not: |^Skipped, because |\bchanged nothing\b|: excluded from Arclight;|^Mesh precision kept|^Left \d|\bwere left as they are\b|\bkeep their original textures\b|: renderer has no mesh\.$|: missing material or shader\.$");
        private static readonly Regex Technical = new Regex(@"^Timings: |^Mipmap padding repair enabled");

        internal static string Of(string message) => Hint.IsMatch(message) ? Hints : Reason.IsMatch(message) ? Reasons : Technical.IsMatch(message) ? BugReport : Done;

        // The heading already says what the line is.
        internal static string Plain(string message)
        {
            string text = Regex.Replace(message, "^(You could|Why not|" + ReportStops.Prefix.TrimEnd(' ', ':') + "): ", "");
            return text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text.Substring(1);
        }

        // Adds lines to a part of a written report, making the part where it belongs if there is none.
        internal static string Insert(string report, string heading, IEnumerable<string> lines)
        {
            string added = string.Concat(lines.Select(line => "- " + Regex.Replace(line.TrimEnd(), @"\s*\n\s*", "\n  ") + "\n"));
            if (added.Length == 0) return report;
            var part = Regex.Match(report, "^" + heading + "\r?\n(- .*\n|  .*\n)*", RegexOptions.Multiline);
            if (part.Success) return report.Insert(part.Index + part.Length, added);
            var next = Order.SkipWhile(h => h != heading).Skip(1).Select(h => Regex.Match(report, "^" + h + @"(\r?$|:)", RegexOptions.Multiline)).FirstOrDefault(m => m.Success);
            return next != null ? report.Insert(next.Index, heading + "\n" + added + "\n") : report.TrimEnd() + "\n\n" + heading + "\n" + added;
        }
    }
}
