using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Facts from compiling shader variants (vertex inputs, uniforms read, vertex ID use), kept across editor sessions in
    // Library/AvatarTextureOptimizer/shader-facts.txt: lilToon's variants take minutes per avatar, and in-memory caches are lost at every domain
    // reload and in every batch build.
    // Key: shader asset (GUID, or name for Unity's built-in shaders), dependency hash (file and includes), keywords, target platform, Unity version,
    // this format's version, hash of the caller's code tables (keyword lists, lighting sets, stages).
    // Only shaders whose content the key covers go to disk; one made in memory (no path) or by another importer (ORL, ShaderCore) is compiled in
    // every build:
    // - a .shader file or built-in shader;
    // - a lilToon container (.lilcontainer, lilSSAO's entries), keyed by the shader source it generated, lilToon's own source fingerprint and every
    //   file beside the container (its inserts), since its importer does not declare those inputs;
    // - a shader saved in an .asset file (how a tool keeps a shader it patched), keyed by its content and every file it includes.
    internal static class ShaderFacts
    {
        private const string Version = "2";
        private const string FileName = "Library/AvatarTextureOptimizer/shader-facts.txt";
        private const long CompactAbove = 4L * 1024 * 1024;
        private static Dictionary<string, string> facts;
        private const string End = "\t.";

        internal static void NewBuild() => AssetHashes.Clear();

        // Null when this shader's facts must not outlive the build.
        internal static string Key(Material material, string platform, string code)
        {
            var shader = material.shader;
            string path = AssetDatabase.GetAssetPath(shader);
            string id;
            if (path.StartsWith("Resources/", StringComparison.Ordinal)) id = "builtin:" + shader.name;
            // No GUID: its content is part of the key, so a tool that writes the same shader again keeps its facts.
            else if (path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)) id = "asset:" + shader.name;
            else if ((path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".lilcontainer", StringComparison.OrdinalIgnoreCase)) && AssetDatabase.AssetPathToGUID(path) is string guid && guid.Length > 0)
                id = guid + ":" + shader.name;
            else return null;
            string dependencies = Dependencies(shader, new HashSet<Shader>());
            if (dependencies == null) return null;
            return Version + "|" + code + "|" + Application.unityVersion + "|" + platform + "|" + id + "|" + dependencies + "|" +
                string.Join(" ", new SortedSet<string>(material.shaderKeywords, StringComparer.Ordinal));
        }

        private static readonly Dictionary<string, string[]> UsePassTargets = new Dictionary<string, string[]>();

        // Dependency hash of the shader's file (follows its includes) and of every shader its UsePass lines name (it does not follow those; lilToon's
        // entries take their passes from other files). Null when a target is missing or of a kind the key cannot cover.
        private static string Dependencies(Shader shader, HashSet<Shader> seen)
        {
            if (!shader) return null;
            if (!seen.Add(shader)) return "";
            string path = AssetDatabase.GetAssetPath(shader);
            string hash = AssetDatabase.GetAssetDependencyHash(path).ToString();
            if (path.StartsWith("Resources/", StringComparison.Ordinal) || path.StartsWith("Library/", StringComparison.Ordinal)) return hash; // Built-in: no file to read.
            if (path.EndsWith(".lilcontainer", StringComparison.OrdinalIgnoreCase)) hash = ContainerInputs(path);
            else if (path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)) hash = AssetInputs(shader, path);
            else if (!path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase)) return null;
            if (hash == null) return null;
            if (!UsePassTargets.TryGetValue(path + "|" + hash, out var targets))
            {
                targets = UsePasses(shader).Select(u => u.Shader).Distinct().ToArray();
                UsePassTargets[path + "|" + hash] = targets;
            }
            var text = new System.Text.StringBuilder(hash);
            foreach (string target in targets)
            {
                string other = Dependencies(Shader.Find(target), seen);
                if (other == null) return null;
                text.Append('+').Append(other);
            }
            return text.ToString();
        }

        // UsePass "Shader/PASS" as Unity read them: a search of the text misses ways to write it.
        internal static List<(string Shader, string Pass)> UsePasses(Shader shader)
        {
            var found = new List<(string, string)>();
            using (var serialized = new SerializedObject(shader))
            {
                var subshaders = serialized.FindProperty("m_ParsedForm.m_SubShaders");
                for (int s = 0; s < subshaders.arraySize; s++)
                {
                    var passes = subshaders.GetArrayElementAtIndex(s).FindPropertyRelative("m_Passes");
                    for (int p = 0; p < passes.arraySize; p++)
                    {
                        string use = passes.GetArrayElementAtIndex(p).FindPropertyRelative("m_UseName").stringValue;
                        int slash = use.LastIndexOf('/');
                        if (slash >= 0) found.Add((use.Substring(0, slash), use.Substring(slash + 1)));
                    }
                }
            }
            return found;
        }

        private static readonly Dictionary<Shader, string> AssetHashes = new Dictionary<Shader, string>();

        // Hash of the asset file, the source of its passes and every file they include, directly or not; null when one cannot be named or read.
        // Unity's dependency hash of such a file does not follow its includes. Kept for one build: reading takes some milliseconds each time.
        private static string AssetInputs(Shader shader, string path)
        {
            if (AssetHashes.TryGetValue(shader, out string known)) return known;
            string hash = null;
            try
            {
                var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
                var text = new System.Text.StringBuilder();
                var subshader = ShaderUtil.GetShaderData(shader).ActiveSubshader;
                bool all = true;
                for (int p = 0; p < subshader.PassCount && all; p++)
                {
                    var pass = subshader.GetPass(p);
                    if (!VertexStreamStripper.Drawn(pass)) continue; // No check asks what a never-drawn pass reads.
                    text.Append(pass.SourceCode).Append('\n');
                    all = AddIncludes(pass.SourceCode, null, files);
                }
                foreach (var file in files) text.Append(file.Key).Append('=').Append(file.Value).Append('\n');
                if (all) hash = "asset:" + FingerprintService.Hash(File.ReadAllBytes(LongPath.For(FileUtil.GetPhysicalPath(path))), System.Text.Encoding.UTF8.GetBytes(text.ToString()));
            }
            catch (Exception) { }
            return AssetHashes[shader] = hash;
        }

        // Adds the hash of every file this source includes, recursively. Looked up where Unity does: beside the including file, from the project
        // folder, among Unity's own includes (covered by the Unity version). Places without the file count too, so one turning up there changes the
        // key. False when a macro makes the name or no place has the file; only a full path may be missing (lilToon names files of optional packages
        // behind an #if).
        private static bool AddIncludes(string source, string folder, IDictionary<string, string> files)
        {
            string project = Path.GetFullPath(".").Replace('\\', '/').TrimEnd('/') + "/";
            foreach (Match include in Regex.Matches(source, "^(?:[ \\t]|/\\*.*?\\*/)*#[ \\t]*include(?:_with_pragmas)?\\b[ \\t]*(?:[\"<]([^\">\\r\\n]+)[\">])?", RegexOptions.Multiline))
            {
                string name = include.Groups[1].Value.Replace('\\', '/');
                if (name.Length == 0) return false;
                bool found = name.StartsWith("Packages/", StringComparison.Ordinal) || name.StartsWith("Assets/", StringComparison.Ordinal) ||
                    File.Exists(EditorApplication.applicationContentsPath + "/CGIncludes/" + name);
                foreach (string place in folder == null ? new[] { "" } : new[] { "", folder + "/" })
                {
                    string file = Path.GetFullPath(place + name).Replace('\\', '/');
                    if (file.StartsWith(project, StringComparison.OrdinalIgnoreCase)) file = file.Substring(project.Length);
                    if (!files.TryGetValue(file, out string hash))
                    {
                        string disk = LongPath.For(FileUtil.GetPhysicalPath(file));
                        var bytes = File.Exists(disk) ? File.ReadAllBytes(disk) : null;
                        files[file] = hash = bytes == null ? "none" : FingerprintService.Hash(bytes);
                        if (bytes != null && !AddIncludes(System.Text.Encoding.UTF8.GetString(bytes), Path.GetDirectoryName(file).Replace('\\', '/'), files)) return false;
                    }
                    found |= hash != "none";
                }
                if (!found) return false;
            }
            return true;
        }

        // The source lilToon's importer generated for a container, or null.
        internal static string ContainerSource(string path) =>
            AssetDatabase.LoadAllAssetsAtPath(path).OfType<TextAsset>().FirstOrDefault(t => t.name == "Shader Source")?.text;

        // The generated source, lilToon's source files (LilToonSourceGuard) and every file in the container's own folder (inserts it includes by
        // name; their nested "Includes/" paths are lilToon's). Null when any cannot be read.
        private static string ContainerInputs(string path)
        {
            try
            {
                string source = ContainerSource(path);
                if (source == null || LilToonSourceGuard.Validate() != null || LilToonSourceGuard.SourceFingerprint == null) return null;
                string folder = Path.GetDirectoryName(path);
                var files = Directory.GetFiles(folder, "*", SearchOption.TopDirectoryOnly).Where(f => !f.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                    .Select(f => f.Replace('\\', '/')).OrderBy(f => f, StringComparer.Ordinal)
                    .Select(f => f + "=" + FingerprintService.Hash(File.ReadAllBytes(f)));
                return "container:" + FingerprintService.Hash(System.Text.Encoding.UTF8.GetBytes(
                    source + "\n" + LilToonSourceGuard.SourceFingerprint + "\n" + string.Join("\n", files)));
            }
            catch (Exception) { return null; }
        }

        internal static bool TryGet(string kind, string key, out string value)
        {
            value = null;
            if (key == null) return false;
            Load();
            return facts.TryGetValue(kind + "\t" + key, out value);
        }

        internal static void Put(string kind, string key, string value)
        {
            if (key == null) return;
            Load();
            string entry = kind + "\t" + key;
            if (facts.TryGetValue(entry, out string old) && old == value) return;
            facts[entry] = value;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FileName));
                File.AppendAllText(FileName, Line(entry, value));
            }
            catch (IOException) { } // Only a cache: the fact is recomputed next time.
            catch (UnauthorizedAccessException) { }
        }

        // Load splits at the last tab: a tab or newline in either side would strand the entry. Clean each side, NOT the separator between kind and
        // key.
        private static string Line(string entry, string value)
        {
            int split = entry.IndexOf('\t');
            string head = split < 0 ? entry : entry.Substring(0, split), key = split < 0 ? "" : entry.Substring(split + 1);
            string Clean(string s) => s.Replace("\n", " ").Replace("\t", " ");
            return (split < 0 ? Clean(head) : Clean(head) + "\t" + Clean(key)) + "\t" + Clean(value) + End + "\n";
        }

        private static void Load()
        {
            if (facts == null) facts = Read(FileName);
        }

        // Up to 1.9.1 "uniforms" lines listed all that a shader reads. One the compiler failed for halfway looks whole and would clear a texture or
        // value of the avatar in every build: believe none.
        private const string OldLists = "uniforms\t";

        internal static Dictionary<string, string> Read(string file)
        {
            var facts = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                if (!File.Exists(file)) return facts;
                facts = Parse(File.ReadAllLines(file));
                var old = facts.Keys.Where(k => k.StartsWith(OldLists, StringComparison.Ordinal)).ToList();
                foreach (string entry in old) facts.Remove(entry);
                // Every changed shader hash leaves its old lines behind: past a few megabytes keep only the latest of each. Old hashes' keys never
                // repeat, so when that leaves more than half, start again empty.
                if (old.Count > 0 || new FileInfo(file).Length > CompactAbove)
                {
                    string compact = string.Concat(facts.Select(p => Line(p.Key, p.Value)));
                    if (compact.Length > CompactAbove / 2) { facts.Clear(); compact = ""; }
                    File.WriteAllText(file, compact);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return facts;
        }

        // Later lines win. A line counts only with its end marker, so a torn write (a crash mid-line) is never read as a shorter value.
        internal static Dictionary<string, string> Parse(IEnumerable<string> lines)
        {
            var parsed = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string full in lines)
            {
                if (!full.EndsWith(End, StringComparison.Ordinal)) continue;
                string line = full.Substring(0, full.Length - End.Length);
                int last = line.LastIndexOf('\t');
                int first = line.IndexOf('\t');
                if (first <= 0 || last <= first) continue;
                parsed[line.Substring(0, last)] = line.Substring(last + 1);
            }
            return parsed;
        }
    }
}
