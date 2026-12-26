using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Report wording only: the reasons themselves are stored in users' caches, and code compares some. Unlisted ones are shown as they are.
    internal static class TextureReasons
    {
        private static readonly (string Start, string Plain)[] Known =
        {
            ("Clearing unused pixels and adding the edge-extension band would not change", Clean),
            ("A matching cached result found no pixel changes", Clean),
            ("No compressed-size saving", "By our estimate, cleaning it would not make the download smaller"),
            ("Fewer than 256 unused texels remain", "The used parts and the edges around them fill almost all of it"),
            ("Matcap images use view/normal-dependent sampling", "A matcap, which can show any part of the picture"),
            ("Main layer texture has non-default atlas/animation settings", "An extra colour layer with decal or animation settings Arclight can't follow"),
            ("SPS internal deformation/baked data", "Holds data for the shader, not a picture"),
            (LilToonSourceGuard.NoPackageFile, LilToonSourceGuard.NoPackageFile.TrimEnd('.')), // Both sentences: the second says what to do.
            ("Animation references could not be inspected", "Arclight could not read all of the avatar's animations"),
            ("Mesh animation exists on this renderer", "An animation swaps the mesh that shows it"),
            ("A matching validated replacement was reused from the cache", "Cleaned in an earlier build"),
            ("A replacement PNG was generated and selected", "Cleaned in this build"),
            ("A smaller replacement PNG was generated and selected", "Cleaned in this build"),
        };
        private const string Clean = "Already clean, nothing to change";

        // The first sentence, without the closing words every reason has.
        private static string First(string reason) => string.IsNullOrEmpty(reason) ? "No reason recorded" : Regex.Split(reason, @"(?<=[.;])\s|\s\(|\s\|\s")[0].TrimEnd('.', ';');

        internal static string Plain(string reason)
        {
            foreach (var (start, plain) in Known) if ((reason ?? "").StartsWith(start, StringComparison.Ordinal)) return plain;
            return First(reason);
        }

        // Grouping key: the same sentence with other numbers is the same reason.
        internal static string Group(string reason) => Regex.Replace(Regex.Replace(Plain(reason), @":[^:]*\d.*$", ""), @"\d[\d,.]*", "...");

        // What the group's heading leaves out: where the texture is used, other reasons, figures. Null: nothing.
        internal static string Details(string reason, string heading)
        {
            var parts = new List<string>();
            var uses = Regex.Matches(reason ?? "", @"Material: ([^|]*?) \|.*?Texture properties: ([^|]*)").Cast<Match>()
                .Select(m => "material " + m.Groups[1].Value.Trim() + ", slot " + m.Groups[2].Value.Trim()).Distinct().ToList();
            var sentences = Regex.Split(reason ?? "", @" \| ").Where(s => !Regex.IsMatch(s, @"^(Material|Shader|Shader asset|Texture properties):")).ToList();
            var other = sentences.Select(Plain).Where(s => s != heading).Distinct().ToList();
            if (uses.Count > 0) parts.Add("Used by " + string.Join("; ", uses));
            var sizes = Regex.Match(reason ?? "", @"estimated candidate ([\d,]+) bytes, original ([\d,]+) bytes");
            if (sizes.Success) parts.Add("Cleaned: about " + sizes.Groups[1].Value + " bytes. Now: " + sizes.Groups[2].Value + " bytes");
            // A reason without a plain text of its own: all it says.
            if (sentences.Count == 1 && uses.Count == 0 && Plain(sentences[0]) == First(sentences[0]) && sentences[0].TrimEnd('.', ';') != heading) parts.Add(sentences[0].TrimEnd('.'));
            else if (other.Count > 0) parts.Add((heading == null ? "" : "Also: ") + string.Join("; ", other));
            return parts.Count == 0 ? null : string.Join(". ", parts) + ".";
        }
    }
}
