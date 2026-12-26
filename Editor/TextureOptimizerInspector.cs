using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    [CustomEditor(typeof(AvatarTextureOptimizer))]
    internal sealed class TextureOptimizerInspector : UnityEditor.Editor
    {
        internal sealed class Option
        {
            internal readonly string Field, Label;
            internal bool PcOnly; // As in Settings.Of.
            internal string[] For; // Shown only while one of these options is on.
            internal Option(string field, string label) { Field = field; Label = label; }
        }

        // By what they change, the largest saving first; the last group saves nothing. Each list stands right below its option. Mouse-over text is
        // the field's own [Tooltip].
        internal static readonly (string Title, Option[] Options)[] Groups =
        {
            ("Textures", new[]
            {
                new Option(nameof(AvatarTextureOptimizer.textureSizeCap), "Texture Size Cap") { PcOnly = true },
                new Option(nameof(AvatarTextureOptimizer.shrinkSmoothTextures), "Shrink Smooth Textures") { PcOnly = true },
                new Option(nameof(AvatarTextureOptimizer.textureSizeCapExclude), "Textures to Keep Full Size") { PcOnly = true, For = new[] { nameof(AvatarTextureOptimizer.textureSizeCap), nameof(AvatarTextureOptimizer.shrinkSmoothTextures) } },
                new Option(nameof(AvatarTextureOptimizer.compactTextures), "Compact Textures") { PcOnly = true },
                new Option(nameof(AvatarTextureOptimizer.compactStrength), "Compact Strength") { PcOnly = true, For = new[] { nameof(AvatarTextureOptimizer.compactTextures) } },
                new Option(nameof(AvatarTextureOptimizer.narrowOpaqueTextures), "Narrow Opaque Textures") { PcOnly = true },
                new Option(nameof(AvatarTextureOptimizer.narrowOpaqueExclude), "Exclude Textures From Narrowing") { PcOnly = true, For = new[] { nameof(AvatarTextureOptimizer.narrowOpaqueTextures) } },
                new Option(nameof(AvatarTextureOptimizer.repackTextures), "Repack Textures") { PcOnly = true },
                new Option(nameof(AvatarTextureOptimizer.menuIconCap), "Menu Icon Cap"),
            }),
            ("Meshes", new[]
            {
                new Option(nameof(AvatarTextureOptimizer.trimMeshPrecision), "Trim Mesh Precision") { PcOnly = true },
                new Option(nameof(AvatarTextureOptimizer.removeTransparentTriangles), "Remove Transparent Triangles") { PcOnly = true },
                new Option(nameof(AvatarTextureOptimizer.unifiedBounds), "Unified Bounds"),
            }),
            ("Animations and Audio", new[]
            {
                new Option(nameof(AvatarTextureOptimizer.thinDances), "Thin Dances"),
                new Option(nameof(AvatarTextureOptimizer.compressAudio), "Compress Audio"),
                new Option(nameof(AvatarTextureOptimizer.audioQuality), "Audio Quality") { For = new[] { nameof(AvatarTextureOptimizer.compressAudio) } },
            }),
            ("Compatibility and Fixes", new[]
            {
                new Option(nameof(AvatarTextureOptimizer.keepMmdShapes), "MMD Support"),
                new Option(nameof(AvatarTextureOptimizer.writeDefaults), "Write Defaults"),
                new Option(nameof(AvatarTextureOptimizer.keepOscParameters), "Keep Parameters for OSC Apps"),
                new Option(nameof(AvatarTextureOptimizer.allowUnsupportedShaders), "Unsupported Shaders"),
                new Option(nameof(AvatarTextureOptimizer.exclude), "Exclude Objects"),
            }),
        };

        private static string Label(Option option, bool pc) => option.Label + (option.PcOnly && !pc ? " (PC only)" : "");

        // On: a list that holds something, a choice that is not the first one, also a size only a newer version knows.
        private static bool On(SerializedObject component, string field)
        {
            var property = component.FindProperty(field);
            return property.isArray ? property.arraySize > 0 : property.propertyType == SerializedPropertyType.Boolean ? property.boolValue : property.intValue != 0;
        }

        internal static int CountOn(SerializedObject component, Option[] options) => options.Count(o => o.For == null && On(component, o.Field));

        // Open or closed belongs to the person at the PC, not to the avatar.
        internal static string OpenKey(string title) => "Arclight Optimizer/Open/" + title;

        private bool Open(string title, Option[] options)
        {
            var line = EditorGUILayout.GetControlRect();
            float labels = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = line.width; // Unity draws the bar as wide as a label.
            bool was = EditorPrefs.GetBool(OpenKey(title)), open = EditorGUI.Foldout(line, was, title, true, EditorStyles.foldoutHeader);
            EditorGUIUtility.labelWidth = labels;
            if (open != was) EditorPrefs.SetBool(OpenKey(title), open);
            int on = CountOn(serializedObject, options);
            if (on > 0) GUI.Label(new Rect(line) { xMax = line.xMax - 6 }, on + " on", new GUIStyle(EditorStyles.miniLabel) { alignment = TextAnchor.MiddleRight });
            return open;
        }

        private void Draw(Option option, bool pc)
        {
            if (option.For != null && !option.For.Any(field => On(serializedObject, field))) return;
            var property = serializedObject.FindProperty(option.Field);
            var label = new GUIContent(Label(option, pc), property.tooltip);
            using (new EditorGUI.IndentLevelScope(option.For != null ? 1 : 0))
            using (new EditorGUI.DisabledScope(option.PcOnly && !pc))
                if (property.propertyType == SerializedPropertyType.Enum) // For names like "1024 px"; otherwise the same control.
                {
                    // Written only on a change: a newer version's value has no index here.
                    EditorGUI.BeginChangeCheck();
                    int chosen = EditorGUILayout.Popup(label, property.enumValueIndex, property.enumNames.Select(n => new GUIContent(n.StartsWith("Size") ? n.Substring(4) + " px" : ObjectNames.NicifyVariableName(n))).ToArray());
                    if (EditorGUI.EndChangeCheck()) property.enumValueIndex = chosen;
                }
                else EditorGUILayout.PropertyField(property, label, true);
        }

        // Why the build will stop; null when it won't. Switched off, Arclight does not stop it.
        internal static string Conflict(Behaviour component)
        {
            var other = component.enabled ? AvatarOptimizerConflict.Find(component.gameObject) : null;
            return !other ? null : "This avatar has Avatar Optimizer's " + other.GetType().Name + " component on " + other.gameObject.name +
                ". Arclight Optimizer does not work alongside Avatar Optimizer, so the build will stop with an error. Remove Avatar Optimizer's components, or switch off or remove this one.";
        }

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            var root = ((Component)target).gameObject; // The component sits on the avatar root.
            if (!nadena.dev.ndmf.runtime.RuntimeUtil.IsAvatarRoot(root.transform))
                EditorGUILayout.HelpBox("This component does nothing here. Move it to the avatar root, the object with the VRC Avatar Descriptor.", MessageType.Warning);
            string stopped = ((Behaviour)target).enabled ? ReportStops.Warning(LastReport(root.name)) : null; // Switched off, it writes no report that could clear this.
            if (stopped != null) EditorGUILayout.HelpBox(stopped, MessageType.Warning);
            string conflict = Conflict((Behaviour)target);
            if (conflict != null) EditorGUILayout.HelpBox(conflict, MessageType.Error);
            bool pc = GeneratedTargetValidator.IsStandalone;
            if (!pc)
                EditorGUILayout.HelpBox("This project builds for " + EditorUserBuildSettings.activeBuildTarget + ". Options marked \"PC only\" do nothing here. They still apply to your PC builds.", MessageType.Info);
            float labels = EditorGUIUtility.labelWidth;
            if (!pc) EditorGUIUtility.labelWidth = Mathf.Max(labels, Groups.SelectMany(g => g.Options).Max(o => EditorStyles.label.CalcSize(new GUIContent(Label(o, pc))).x + 4));
            EditorGUILayout.Space();
            foreach (var (title, options) in Groups)
            {
                if (!Open(title, options)) continue;
                using (new EditorGUI.IndentLevelScope()) foreach (var option in options) Draw(option, pc);
                EditorGUILayout.Space();
            }
            EditorGUIUtility.labelWidth = labels;
            EditorGUILayout.Space();
            serializedObject.ApplyModifiedProperties();
            using (new EditorGUILayout.HorizontalScope())
            {
                string report = LastReport(root.name);
                using (new EditorGUI.DisabledScope(report == null))
                    if (GUILayout.Button(new GUIContent("Open last report", report == null ? "No report for this avatar yet; build or enter Play Mode first." : report + "\nReports are kept by avatar name: avatars with the same name share one.")))
                        EditorUtility.OpenWithDefaultApp(report);
                if (GUILayout.Button("Open reports folder"))
                {
                    AutomaticTextureOptimizer.EnsureFolder(AvatarTextureOptimizer.OutputFolder);
                    EditorUtility.RevealInFinder(AvatarTextureOptimizer.OutputFolder);
                }
                if (GUILayout.Button(new GUIContent("Clear cache", "Moves every generated texture and audio clip to the trash, except those a baked avatar or an open scene uses. They are generated again on the next build, which then takes longer.")))
                    ClearCache();
            }
        }

        // Newest of this avatar's own reports. File names are rebuilt exactly as the report writer makes them (ending in a hash of the full name),
        // for the avatar and its build copy, in and out of Play Mode, so a similar name ("Fox" and "Fox Summer") never matches. Avatars of the very
        // same name share one file.
        private static string LastReport(string avatarName)
        {
            string folder = AvatarTextureOptimizer.OutputFolder;
            if (!Directory.Exists(folder)) return null;
            try
            {
                return new[] { avatarName, avatarName + "(Clone)" }
                    .SelectMany(name => new[] { false, true }.Select(play => folder.TrimEnd('/') + "/" + OptimizationLog.ReportFileName(name, play, folder)))
                    .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            }
            catch (IOException) { return null; } // The folder path is too long for any report name.
        }

        private static void ClearCache()
        {
            string folder = AutomaticTextureOptimizer.CacheFolder;
            var plan = CacheCleanup.Prepare(folder, unusedDays: -1); // -1: every entry counts as unused.
            string inUse = plan.InUse.Count == 0 ? "" : "\n\nKept: " + OptimizationLog.Plural(plan.InUse.Count, "file") + " that a baked avatar in this project or an open scene uses.";
            if (plan.IsEmpty) { EditorUtility.DisplayDialog("Clear cache", (inUse.Length > 0 ? "Nothing to clear." : "The cache is already empty.") + inUse, "OK"); return; }
            if (!EditorUtility.DisplayDialog("Clear cache", "Cached files: " + plan.Assets.Count + " (" + EditorUtility.FormatBytes(plan.Bytes) +
                "). Move to the trash? They're rebuilt on the next build." + inUse, "Clear", "Cancel")) return;
            CacheCleanup.Apply(plan, folder);
        }
    }
}
