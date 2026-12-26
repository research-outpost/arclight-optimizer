using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer
{
    // One-click fixes for findings with an unambiguous fix. Run only on a button press; all but the import setting (Streaming) undo with Edit > Undo.
    // Each returns a sentence saying what it did.
    internal static class Fixes
    {
        // Data of a missing-parameter finding: names to add and their types.
        internal sealed class Parameters { public List<(string Name, AnimatorControllerParameterType Type)> Names = new List<(string, AnimatorControllerParameterType)>(); }
        // Removed by name, only when no Layer Control could point at a layer index that would shift.
        internal sealed class Layers { public List<string> Names = new List<string>(); }
        internal sealed class Scripts { public List<GameObject> Objects = new List<GameObject>(); }
        // Reference fields showing "Missing": (component, property path).
        internal sealed class References { public List<(Object Component, string Path)> Fields = new List<(Object, string)>(); }
        // Animator parameters to list in Expression Parameters, unsynced (face tracking fills them locally over OSC).
        internal sealed class ExpressionAdds { public List<(string Name, AnimatorControllerParameterType Type)> Names = new List<(string, AnimatorControllerParameterType)>(); }
        // Curves animating things the avatar doesn't have.
        internal sealed class Curves { public List<(AnimationClip Clip, EditorCurveBinding Binding, bool ObjectReference)> Bindings = new List<(AnimationClip, EditorCurveBinding, bool)>(); }
        // Textures (paths in Assets) that get Streaming Mipmaps.
        internal sealed class Streaming { public List<string> Paths = new List<string>(); }
        // Opt-in texture setting on the avatar's component: Compact Textures, or the size cap.
        internal sealed class SmallerTextures { public AvatarTextureOptimizer Component; public bool Compact; }
        // Scene objects whose active state differs from how FX starts them in game, with the in-game state.
        internal sealed class StartStates { public List<(GameObject Object, bool On)> Objects = new List<(GameObject, bool)>(); }

        // Its own .anim in Assets (not in a model, a controller or a read-only package).
        private static bool Editable(AnimationClip clip) => clip && AssetDatabase.IsMainAsset(clip) &&
            AssetDatabase.GetAssetPath(clip) is string path && path.StartsWith("Assets/", StringComparison.Ordinal) && path.EndsWith(".anim", StringComparison.OrdinalIgnoreCase);

        // Package files are read-only (VCC reinstalls them): a fix there would not last.
        internal static bool Writable(Object asset) => !AssetDatabase.GetAssetPath(asset).StartsWith("Packages/", StringComparison.Ordinal);

        // Asset files a fix changes, to be backed up first.
        private static List<Object> Changes(Finding finding) =>
            finding.Data is Curves c ? c.Bindings.Select(b => b.Clip).Where(Editable).Distinct().Cast<Object>().ToList()
            : (finding.Data is Parameters || finding.Data is Layers || finding.Data is ExpressionAdds) && finding.Target && AssetDatabase.GetAssetPath(finding.Target).Length > 0 ? new List<Object> { finding.Target }
            : new List<Object>();

        // Null when the finding has no safe fix, or its target is gone.
        internal static (string Label, Func<string> Apply)? For(Finding finding)
        {
            switch (finding.Data)
            {
                case Parameters p when finding.Target is AnimatorController controller && Writable(controller):
                    return ("Add them", () =>
                    {
                        Undo.RecordObject(controller, "Add missing parameters");
                        var have = new HashSet<string>(controller.parameters.Select(q => q.name), StringComparer.Ordinal);
                        var added = p.Names.Where(n => have.Add(n.Name)).ToList();
                        foreach (var (name, type) in added) controller.AddParameter(name, type);
                        EditorUtility.SetDirty(controller);
                        return "Added " + AvatarAnalyzer.N(added.Count, "parameter") + " to " + controller.name + ".";
                    });
                case Layers l when finding.Target is AnimatorController controller && Writable(controller):
                    return ("Remove them", () =>
                    {
                        Undo.RegisterCompleteObjectUndo(controller, "Remove unused layers");
                        int removed = 0;
                        for (int i = controller.layers.Length - 1; i > 0; i--)
                            if (l.Names.Contains(controller.layers[i].name)) { controller.RemoveLayer(i); removed++; }
                        EditorUtility.SetDirty(controller);
                        return "Removed " + AvatarAnalyzer.N(removed, "layer") + " from " + controller.name + ".";
                    });
                // Scene only: on a prefab asset picked in the Project window this would change the file with no backup.
                case Scripts s when s.Objects.All(o => !o || !EditorUtility.IsPersistent(o)):
                    return ("Remove them", () =>
                    {
                        int removed = 0, kept = 0;
                        foreach (var o in s.Objects.Where(o => o))
                        {
                            int before = GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(o);
                            Undo.RegisterCompleteObjectUndo(o, "Remove missing scripts");
                            GameObjectUtility.RemoveMonoBehavioursWithMissingScript(o);
                            int after = GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(o);
                            removed += before - after; kept += after;
                        }
                        return "Removed " + AvatarAnalyzer.N(removed, "missing script") + "." + (kept > 0 ? " " + kept + " sit inside a prefab; open the prefab to remove them there." : "");
                    });
                case References r when r.Fields.All(f => !f.Component || !EditorUtility.IsPersistent(f.Component)):
                    return ("Clear them", () =>
                    {
                        int cleared = 0;
                        foreach (var group in r.Fields.Where(f => f.Component).GroupBy(f => f.Component))
                            using (var serialized = new SerializedObject(group.Key))
                            {
                                foreach (var (_, path) in group)
                                {
                                    var property = serialized.FindProperty(path);
                                    if (property == null || property.objectReferenceValue || property.objectReferenceInstanceIDValue == 0) continue;
                                    property.objectReferenceValue = null;
                                    cleared++;
                                }
                                serialized.ApplyModifiedProperties(); // Recorded for Undo.
                            }
                        return "Cleared " + AvatarAnalyzer.N(cleared, "missing reference") + ". References to objects outside the avatar were left for you to point at the right object.";
                    });
                case SmallerTextures c when c.Component && !EditorUtility.IsPersistent(c.Component):
                    if (c.Compact) return ("Use Compact Textures", () =>
                    {
                        using (var serialized = new SerializedObject(c.Component))
                        {
                            serialized.FindProperty(nameof(AvatarTextureOptimizer.compactTextures)).boolValue = true;
                            serialized.ApplyModifiedProperties(); // Recorded for Undo.
                        }
                        return "Turned on Compact Textures (PC only). Build, and check skin and hands close up.";
                    });
                    return ("Set it to 1024 px", () =>
                    {
                        using (var serialized = new SerializedObject(c.Component))
                        {
                            var property = serialized.FindProperty(nameof(AvatarTextureOptimizer.textureSizeCap));
                            property.enumValueIndex = Array.IndexOf(Enum.GetValues(typeof(TextureSizeCap)), TextureSizeCap.Size1024);
                            serialized.ApplyModifiedProperties(); // Recorded for Undo.
                        }
                        return "Set Texture Size Cap to 1024 px (PC only). Build and look at the avatar close up.";
                    });
                case ExpressionAdds e when finding.Target && Writable(finding.Target):
                    return ("Add them", () =>
                    {
                        int added = 0;
                        using (var serialized = new SerializedObject(finding.Target))
                        {
                            var array = serialized.FindProperty("parameters");
                            var have = new HashSet<string>(Enumerable.Range(0, array.arraySize).Select(i => array.GetArrayElementAtIndex(i).FindPropertyRelative("name").stringValue), StringComparer.Ordinal);
                            foreach (var (name, type) in e.Names.Where(n => have.Add(n.Name)))
                            {
                                array.arraySize++;
                                var entry = array.GetArrayElementAtIndex(array.arraySize - 1);
                                entry.FindPropertyRelative("name").stringValue = name;
                                entry.FindPropertyRelative("valueType").intValue = type == AnimatorControllerParameterType.Int ? 0 : type == AnimatorControllerParameterType.Bool ? 2 : 1;
                                entry.FindPropertyRelative("defaultValue").floatValue = 0;
                                // A new entry starts as a copy of the last one, size and sign included.
                                var bits = entry.FindPropertyRelative("bitWidth"); if (bits != null) bits.intValue = type == AnimatorControllerParameterType.Bool ? 1 : 8;
                                var flipped = entry.FindPropertyRelative("flippedRepresentation"); if (flipped != null) flipped.boolValue = false;
                                var saved = entry.FindPropertyRelative("saved"); if (saved != null) saved.boolValue = false;
                                var synced = entry.FindPropertyRelative("networkSynced"); if (synced != null) synced.boolValue = false;
                                added++;
                            }
                            serialized.ApplyModifiedProperties(); // Recorded for Undo.
                        }
                        return "Added " + AvatarAnalyzer.N(added, "parameter") + " to " + finding.Target.name + ", not synced (they use no synced bits).";
                    });
                // Import setting, not a file edit: no backup; the action says how to turn it off. Changes only how the texture loads (mip levels
                // stream in), never its pixels.
                case Streaming st when st.Paths.Any(p => AssetImporter.GetAtPath(p) is TextureImporter i && !i.streamingMipmaps):
                    return ("Enable streaming", () =>
                    {
                        var changed = new List<string>();
                        AssetDatabase.StartAssetEditing();
                        try
                        {
                            foreach (string path in st.Paths)
                            {
                                if (!(AssetImporter.GetAtPath(path) is TextureImporter importer) || importer.streamingMipmaps) continue;
                                importer.streamingMipmaps = true;
                                importer.SaveAndReimport();
                                changed.Add(Path.GetFileName(path));
                            }
                        }
                        finally { AssetDatabase.StopAssetEditing(); }
                        return "Turned on Streaming Mipmaps on " + AvatarAnalyzer.N(changed.Count, "texture") + ": " + string.Join(", ", changed) + ". To undo, untick it in their import settings.";
                    });
                // Scene edit only (never a prefab asset), undone with Edit > Undo. The card lists only objects every state of their toggle sets, so
                // only what the scene shows changes.
                case StartStates start when start.Objects.Count > 0 && start.Objects.All(o => !o.Object || !EditorUtility.IsPersistent(o.Object)):
                    return ("Match the game", () =>
                    {
                        int changed = 0;
                        foreach (var (target, on) in start.Objects)
                        {
                            if (!target || target.activeSelf == on) continue;
                            Undo.RecordObject(target, "Match in-game start states");
                            target.SetActive(on);
                            changed++;
                        }
                        return "Turned " + AvatarAnalyzer.N(changed, "object") + " on or off in the scene to match how they start in game.";
                    });
                case Curves c when c.Bindings.Any(b => Editable(b.Clip)):
                    return ("Remove them", () =>
                    {
                        int removed = 0, kept = 0;
                        foreach (var group in c.Bindings.Where(b => Editable(b.Clip)).GroupBy(b => b.Clip))
                        {
                            var clip = group.Key;
                            Undo.RecordObject(clip, "Remove animations of missing things");
                            float length = clip.length;
                            // Keys kept so a curve can go back if the clip would get shorter: exit times and transitions follow its length.
                            var saved = new List<(EditorCurveBinding Binding, bool ObjectReference, AnimationCurve Curve, ObjectReferenceKeyframe[] Keys, float End)>();
                            foreach (var (_, binding, objectReference) in group)
                            {
                                var curve = objectReference ? null : AnimationUtility.GetEditorCurve(clip, binding);
                                var keys = objectReference ? AnimationUtility.GetObjectReferenceCurve(clip, binding) : null;
                                float end = curve != null && curve.length > 0 ? curve.keys[curve.length - 1].time : keys != null && keys.Length > 0 ? keys[keys.Length - 1].time : 0;
                                saved.Add((binding, objectReference, curve, keys, end));
                                if (objectReference) AnimationUtility.SetObjectReferenceCurve(clip, binding, null);
                                else AnimationUtility.SetEditorCurve(clip, binding, null);
                                removed++;
                            }
                            foreach (var s in saved.OrderByDescending(s => s.End))
                            {
                                if (clip.length == length) break;
                                if (s.ObjectReference) AnimationUtility.SetObjectReferenceCurve(clip, s.Binding, s.Keys);
                                else AnimationUtility.SetEditorCurve(clip, s.Binding, s.Curve);
                                removed--; kept++;
                            }
                            EditorUtility.SetDirty(clip);
                        }
                        int skipped = c.Bindings.Count(b => !Editable(b.Clip));
                        return "Removed " + AvatarAnalyzer.N(removed, "curve") + " from " + AvatarAnalyzer.N(c.Bindings.Select(b => b.Clip).Where(Editable).Distinct().Count(), "clip") + "." +
                            (kept > 0 ? " Kept " + kept + " so the animation's length (and so its timing) stays the same." : "") +
                            (skipped > 0 ? " " + skipped + " sit in clips inside a model, controller or package, which were left alone." : "");
                    });
                default:
                    return null;
            }
        }

        // Every fix is logged; a controller is copied before it changes, so it can be restored exactly after Unity's Undo history is gone. In the
        // project, not the Optimizer's cache, which cleans itself.
        internal static string Folder = "Assets/Arclight/Analyzer"; // Tests point it elsewhere.
        private static string HistoryFile => Folder + "/FixHistory.json";

        [Serializable] internal sealed class Entry { public string time, avatar, action, asset, backup, hashAfter; }
        [Serializable] private sealed class Log { public List<Entry> entries = new List<Entry>(); }

        internal static List<Entry> History() => History(out _);

        private static List<Entry> History(out bool unreadable)
        {
            unreadable = false;
            try { return File.Exists(HistoryFile) ? JsonUtility.FromJson<Log>(File.ReadAllText(HistoryFile))?.entries ?? new List<Entry>() : new List<Entry>(); }
            catch (Exception) { unreadable = true; return new List<Entry>(); }
        }

        private static void Append(Entry entry)
        {
            Directory.CreateDirectory(Folder);
            var entries = History(out bool unreadable);
            if (unreadable)
            {
                // E.g. a merge conflict: mendable by hand, and only this file knows which backup belongs to which file.
                string aside = Folder + "/FixHistory.broken-" + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss") + ".json";
                File.Move(HistoryFile, aside);
                Debug.LogWarning("Arclight Analyzer: the fix history couldn't be read, so a new one was started. The old one is kept as " + aside + ".");
            }
            entries.Add(entry);
            // Side file, then swap: a failed write never leaves half a history.
            string temporary = HistoryFile + ".tmp~";
            File.WriteAllText(temporary, JsonUtility.ToJson(new Log { entries = entries }, true));
            if (File.Exists(HistoryFile)) File.Replace(temporary, HistoryFile, null); else File.Move(temporary, HistoryFile);
            AssetDatabase.ImportAsset(HistoryFile);
        }

        private static string Hash(string path)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(path))).Replace("-", "");
        }

        // Saves every object in the file (a controller's states, transitions and blend trees are separate sub-assets), so the disk holds any unsaved
        // editor work.
        private static void SaveFile(string path) => AssetDatabase.SaveAssetIfDirty(AssetDatabase.GUIDFromAssetPath(path));

        private static bool Unsaved(string path) => AssetDatabase.LoadAllAssetsAtPath(path).Any(o => o && EditorUtility.IsDirty(o));

        // For a confirmation when another avatar also uses them.
        internal static List<string> Files(Finding finding) => Changes(finding).Select(AssetDatabase.GetAssetPath).ToList();

        // Other avatars whose playable layers use one of these files (shared controller, or a clip in one): open scenes, project prefabs and closed
        // scenes.
        internal static List<string> SharedWith(Finding finding, GameObject self)
        {
            var files = new HashSet<string>(Files(finding), StringComparer.Ordinal);
            if (files.Count == 0) return new List<string>();
            var others = new List<string>();
            for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                foreach (var descriptor in scene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<Component>(true)).Where(Descriptor.Is))
                {
                    if (descriptor.gameObject == self) continue;
                    var other = AvatarAnalyzer.Read(descriptor.gameObject);
                    var used = other.Playables.SelectMany(p => new[] { AssetDatabase.GetAssetPath(p.Controller) }
                        .Concat(AvatarAnalyzer.ClipsOf(p).Select(AssetDatabase.GetAssetPath)))
                        .Concat(other.ExpressionAsset ? new[] { AssetDatabase.GetAssetPath(other.ExpressionAsset) } : new string[0]);
                    if (used.Any(files.Contains)) others.Add(descriptor.gameObject.name);
                }
            }
            // The prefab this avatar is, or is an instance of, is the same avatar; a scene using the files only through it does not count.
            string own = AssetDatabase.GetAssetPath(self && !EditorUtility.IsPersistent(self) ? PrefabUtility.GetCorrespondingObjectFromSource(self) : self);
            foreach (string path in AssetDatabase.FindAssets("t:Prefab t:Scene", new[] { "Assets" }).Select(AssetDatabase.GUIDToAssetPath).Distinct())
            {
                if (path == own || UnityEngine.SceneManagement.SceneManager.GetSceneByPath(path).isLoaded || !AssetDatabase.GetDependencies(path, true).Any(files.Contains)) continue;
                if (path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                {
                    if (AssetDatabase.GetDependencies(path, false).Where(d => d != own).SelectMany(d => AssetDatabase.GetDependencies(d, true)).Any(files.Contains)) others.Add(Path.GetFileName(path));
                }
                else if (AssetDatabase.LoadAssetAtPath<GameObject>(path) is GameObject prefab && prefab.GetComponentsInChildren<Component>(true).Any(Descriptor.Is)) others.Add(prefab.name);
            }
            return others.Distinct().ToList();
        }

        // A Remove or Clear acts only on what is still wrong now and was listed at the check: the avatar can have changed since (layer turned up,
        // object renamed back). Null when nothing is left. Adding fixes are safe to repeat.
        internal static Finding Recheck(Finding shown, GameObject avatar)
        {
            if (!(shown.Data is Layers || shown.Data is Curves || shown.Data is Scripts || shown.Data is References || shown.Data is StartStates)) return shown;
            if (!avatar) return null;
            var fresh = AvatarAnalyzer.Group(AvatarAnalyzer.Check(avatar, images: false)).FirstOrDefault(f => f.Key == shown.Key);
            if (fresh == null || fresh.Data == null || fresh.Data.GetType() != shown.Data.GetType()) return null;
            int left;
            switch (fresh.Data)
            {
                case Layers l:
                    if (fresh.Target != shown.Target) return null;
                    l.Names.RemoveAll(n => !((Layers)shown.Data).Names.Contains(n)); left = l.Names.Count; break;
                case Curves c:
                    var listed = new HashSet<(AnimationClip, EditorCurveBinding, bool)>(((Curves)shown.Data).Bindings);
                    c.Bindings.RemoveAll(b => !listed.Contains(b)); left = c.Bindings.Count; break;
                case Scripts s:
                    s.Objects.RemoveAll(o => !((Scripts)shown.Data).Objects.Contains(o)); left = s.Objects.Count; break;
                case References r:
                    var fields = new HashSet<(Object, string)>(((References)shown.Data).Fields);
                    r.Fields.RemoveAll(f => !fields.Contains(f)); left = r.Fields.Count; break;
                case StartStates start:
                    var listedStates = new HashSet<(GameObject, bool)>(((StartStates)shown.Data).Objects);
                    start.Objects.RemoveAll(o => !listedStates.Contains(o)); left = start.Objects.Count; break;
                default: return null;
            }
            return left > 0 ? fresh : null;
        }

        // Backs up the files, runs the fix, logs it. Returns what was done.
        internal static string Apply(Finding finding, string avatar)
        {
            var fix = For(finding);
            if (!fix.HasValue) return null;
            var entry = new Entry { time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), avatar = avatar };
            // Several files: one per line in asset, backup and hashAfter.
            var changes = Changes(finding);
            var assets = new List<string>();
            var backups = new List<string>();
            if (changes.Count > 0)
            {
                // "Backups~" is hidden from Unity (no import, no .meta); the unique name separates two fixes in the same second.
                string folder = Folder + "/Backups~/" + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                Directory.CreateDirectory(folder);
                foreach (var asset in changes)
                {
                    string path = AssetDatabase.GetAssetPath(asset);
                    SaveFile(path);
                    string backup = folder + "/" + assets.Count + "_" + Path.GetFileName(path) + ".bak";
                    File.Copy(path, backup, true);
                    assets.Add(path);
                    backups.Add(backup);
                }
                entry.asset = string.Join("\n", assets);
                entry.backup = string.Join("\n", backups);
            }
            try
            {
                entry.action = fix.Value.Apply();
                if (changes.Count > 0)
                {
                    foreach (string path in assets) SaveFile(path);
                    entry.hashAfter = string.Join("\n", assets.Select(Hash));
                }
                Append(entry);
            }
            catch (Exception e)
            {
                // Also when saving or logging failed: restore the files and leave no orphan backup, so nothing changes unlogged.
                for (int i = 0; i < assets.Count; i++) { File.Copy(backups[i], assets[i], true); AssetDatabase.ImportAsset(assets[i], ImportAssetOptions.ForceUpdate); }
                if (backups.Count > 0) Directory.Delete(Path.GetDirectoryName(backups[0]), true);
                return "The fix failed and nothing was changed" + (assets.Count == 0 && entry.action != null ? " in the files (use Edit > Undo for the scene)" : "") + ": " + e.Message;
            }
            return entry.action;
        }

        // False when the user declines because it changed since the fix, or the backup is gone.
        internal static bool Restore(Entry entry, bool ask = true)
        {
            if (!CanRestore(entry)) return false;
            var assets = entry.asset.Split('\n');
            var backups = entry.backup.Split('\n');
            var hashes = (entry.hashAfter ?? "").Split('\n');
            // Unsaved editor edits count: restoring would throw them away.
            bool changedSince = assets.Select((a, i) => i >= hashes.Length || Unsaved(a) || Hash(a) != hashes[i]).Any(c => c);
            if (ask && changedSince &&
                !EditorUtility.DisplayDialog("Restore " + Label(entry) + "?",
                    "It was changed after this fix (saved or not). Restoring puts back the version from before the fix, so those later changes are lost too.", "Restore", "Cancel"))
                return false;
            // Current files stay in memory until every file is back and the history is written: a failure puts them all back.
            foreach (string asset in assets) SaveFile(asset);
            var current = assets.Select(a => File.ReadAllBytes(a)).ToArray();
            try
            {
                for (int i = 0; i < assets.Length; i++)
                {
                    File.Copy(backups[i], assets[i], true);
                    AssetDatabase.ImportAsset(assets[i], ImportAssetOptions.ForceUpdate);
                }
                Append(new Entry { time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), avatar = entry.avatar, action = "Restored " + Label(entry) + " to before: " + entry.action });
            }
            catch (Exception e)
            {
                for (int i = 0; i < assets.Length; i++) { File.WriteAllBytes(assets[i], current[i]); AssetDatabase.ImportAsset(assets[i], ImportAssetOptions.ForceUpdate); }
                Debug.LogWarning("Arclight Analyzer: Restore failed and nothing was changed: " + e.Message);
                return false;
            }
            return true;
        }

        internal static bool CanRestore(Entry entry) =>
            !string.IsNullOrEmpty(entry.backup) && !string.IsNullOrEmpty(entry.asset) &&
            entry.backup.Split('\n').All(File.Exists) && entry.asset.Split('\n').All(File.Exists) && entry.backup.Split('\n').Length == entry.asset.Split('\n').Length;

        // "FX.controller", or "3 files".
        internal static string Label(Entry entry)
        {
            var assets = (entry.asset ?? "").Split('\n');
            return assets.Length == 1 ? Path.GetFileName(assets[0]) : assets.Length + " files";
        }

        // Older versions used "Backups"; "Backups~" is hidden from Unity.
        private static IEnumerable<string> BackupFolders() => new[] { Folder + "/Backups~", Folder + "/Backups" }.Where(Directory.Exists);

        internal static long BackupBytes() => BackupFolders().Sum(f => new DirectoryInfo(f).GetFiles("*.bak", SearchOption.AllDirectories).Sum(x => x.Length));

        // Their history entries stay, without Restore.
        internal static int DeleteBackups(int olderThanDays)
        {
            int deleted = 0;
            foreach (string root in BackupFolders().ToList())
                foreach (var dir in new DirectoryInfo(root).GetDirectories().Where(d => d.CreationTime < DateTime.Now.AddDays(-olderThanDays)))
                {
                    if (!AssetDatabase.DeleteAsset(root + "/" + dir.Name)) { dir.Delete(true); File.Delete(dir.FullName + ".meta"); }
                    deleted++;
                }
            return deleted;
        }
    }
}
