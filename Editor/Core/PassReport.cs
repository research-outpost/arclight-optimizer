using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    internal sealed class PassReport
    {
        private readonly GameObject root;
        private readonly Action<string> add;
        private readonly Action<string, long, string, int> saved;
        internal PassReport(GameObject root, Action<string> add, Action<string, long, string, int> saved = null) { this.root = root; this.add = add; this.saved = saved; }

        internal void Say(string text, bool console = true)
        {
            if (console) Debug.Log("Arclight Optimizer: " + (ReportStops.Is(text) ? ReportSections.Plain(text) : text) + " (" + root.name + ")");
            add(text);
        }

        internal void Finished(Pass pass, Edit edit)
        {
            foreach (var (line, console) in edit.Lines) Say(line, console);
            foreach (var (category, bytes, detail, unmeasured) in edit.Savings) saved?.Invoke(category, bytes, detail, unmeasured);
        }

        // Reasons things stayed as they are, most common first, for the user to act on.
        internal static string WhyNot(string what, Dictionary<string, List<string>> reasons) =>
            "Why not: " + reasons.Values.Sum(n => n.Count) + " " + what + ". " + Because(reasons);

        private static string Because(Dictionary<string, List<string>> reasons) => string.Join("; ", reasons.OrderByDescending(p => p.Value.Count)
            .Select(p => p.Value.Count + " because " + p.Key + " (" + string.Join(", ", p.Value.Distinct().Take(6)) + (p.Value.Distinct().Count() > 6 ? ", ..." : "") + ")")) + ".";

        // Textures an option left as they are, by reason; null without any.
        internal static string Kept(Dictionary<string, List<string>> reasons) => reasons.Count == 0 ? null :
            OptimizationLog.Plural(reasons.Values.Sum(n => n.Count), "texture stays as it is", "textures stay as they are") + ". " + Because(reasons);
    }
}
