using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using nadena.dev.ndmf;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer
{
    internal enum Severity { Broken, WorthChecking, TidyUp }

    // One problem in words for the avatar's owner: what is wrong, why it matters, how to fix it by hand.
    internal sealed class Finding
    {
        public Severity Severity;
        public string Title, Detail, Fix;
        public Object Target;
        // Same problem, same place: matches the avatar as authored with the built one.
        public string Key;
        // Null: found in every version checked. Else says it is only in the uploaded version.
        public string Where;
        // What a one-click fix needs (see Fixes); null: no such fix.
        public object Data;
        // Playable layer it is in (FX, Gesture...), or null.
        public string Playable;
        // Everything the card lists, untruncated: what Ignore remembers. Null: Detail lists it all.
        public string Identity;
    }

    // Reports setup mistakes, never changes the avatar. No VRChat SDK reference: its components and assets are read through serialized fields.
    internal static partial class AvatarAnalyzer
    {
        // VRCAvatarDescriptor.AnimLayerType values (1 is an unused old value).
        private static readonly string[] LayerNames = { "Base", "Layer 1", "Additive", "Gesture", "Action", "FX", "Sitting", "TPose", "IKPose" };

        // Runtime: what the descriptor names. Controller: that, or the one under its Animator Override Controllers.
        internal sealed class Playable { public string Name; public AnimatorController Controller; public RuntimeAnimatorController Runtime; }
        // Bits: cost when synced. Signed: can hold values below 0.
        internal sealed class ExpressionParameter
        {
            public string Name; public AnimatorControllerParameterType Type; public bool Synced, Saved, Signed; public float Default; public int Bits;
            public float Min => !Signed ? 0 : Type == AnimatorControllerParameterType.Int ? -(1 << Bits - 1) : -1;
            public float Max => Type != AnimatorControllerParameterType.Int ? 1 : (1 << (Signed ? Bits - 1 : Bits)) - 1;
            public bool OwnRange => Type == AnimatorControllerParameterType.Int ? Signed || Bits != 8 : !Signed;
            public bool Holds(float value) => value >= Min && value <= Max && (Type != AnimatorControllerParameterType.Int || value == Mathf.Round(value));
        }
        // Value: what pressing the control sets; for a puppet's own parameter the lowest value it can reach.
        internal sealed class MenuControl { public string Path; public string Parameter; public Object Menu; public string Type; public float Value; }

        internal sealed class Avatar
        {
            public GameObject Root;
            public Component Descriptor;
            public readonly List<Playable> Playables = new List<Playable>();
            public Object ExpressionAsset, MenuAsset;
            public readonly List<ExpressionParameter> Expressions = new List<ExpressionParameter>();
            public int SyncedBits; // As the SDK counts them, nameless entries included.
            public readonly List<MenuControl> Controls = new List<MenuControl>();
            public readonly List<(string Kind, string Path, Object Menu)> MenuIssues = new List<(string, string, Object)>();
        }

        internal static Avatar Read(GameObject root)
        {
            var avatar = new Avatar { Root = root, Descriptor = Editor.Descriptor.Of(root) };
            if (!avatar.Descriptor) return avatar;
            using (var serialized = new SerializedObject(avatar.Descriptor))
            {
                // Without "Customize" VRChat uses its own controllers everywhere.
                bool custom = serialized.FindProperty("customizeAnimationLayers")?.boolValue ?? true;
                foreach (string list in custom ? new[] { "baseAnimationLayers", "specialAnimationLayers" } : new string[0])
                {
                    var layers = serialized.FindProperty(list);
                    for (int i = 0; layers != null && i < layers.arraySize; i++)
                    {
                        var layer = layers.GetArrayElementAtIndex(i);
                        int type = layer.FindPropertyRelative("type")?.intValue ?? -1;
                        string name = type >= 0 && type < LayerNames.Length ? LayerNames[type] : "Layer " + type;
                        avatar.Playables.RemoveAll(p => p.Name == name); // VRChat uses only the last entry of each type.
                        if (layer.FindPropertyRelative("isDefault")?.boolValue == true) continue; // VRChat's own controller.
                        var runtime = layer.FindPropertyRelative("animatorController")?.objectReferenceValue as RuntimeAnimatorController;
                        var controller = Base(runtime);
                        if (controller) avatar.Playables.Add(new Playable { Name = name, Controller = controller, Runtime = runtime });
                    }
                }
                // Without "Customize" under Expressions VRChat uses its defaults.
                if (serialized.FindProperty("customExpressions")?.boolValue ?? true)
                {
                    avatar.ExpressionAsset = serialized.FindProperty("expressionParameters")?.objectReferenceValue;
                    avatar.MenuAsset = serialized.FindProperty("expressionsMenu")?.objectReferenceValue;
                }
            }
            if (avatar.ExpressionAsset)
                using (var serialized = new SerializedObject(avatar.ExpressionAsset))
                {
                    var array = serialized.FindProperty("parameters");
                    for (int i = 0; array != null && i < array.arraySize; i++)
                    {
                        var entry = array.GetArrayElementAtIndex(i);
                        string name = entry.FindPropertyRelative("name")?.stringValue;
                        int valueType = entry.FindPropertyRelative("valueType")?.intValue ?? 1;
                        // SDK 3.11: Int and Float take 2 to 8 bits and can flip signedness (default: Float signed, Int not).
                        int bits = valueType == 2 ? 1 : Mathf.Clamp(entry.FindPropertyRelative("bitWidth")?.intValue ?? 8, 2, 8);
                        bool synced = entry.FindPropertyRelative("networkSynced")?.boolValue ?? true, flipped = entry.FindPropertyRelative("flippedRepresentation")?.boolValue ?? false;
                        if (synced) avatar.SyncedBits += bits;
                        if (string.IsNullOrEmpty(name)) continue;
                        avatar.Expressions.Add(new ExpressionParameter
                        {
                            Name = name, Synced = synced, Bits = bits, Signed = valueType != 2 && flipped == (valueType == 0), Default = entry.FindPropertyRelative("defaultValue")?.floatValue ?? 0, Saved = entry.FindPropertyRelative("saved")?.boolValue ?? false,
                            Type = valueType == 0 ? AnimatorControllerParameterType.Int : valueType == 2 ? AnimatorControllerParameterType.Bool : AnimatorControllerParameterType.Float
                        });
                    }
                }
            if (avatar.MenuAsset) ReadMenu(avatar, avatar.MenuAsset, "Menu", new HashSet<Object>(), new List<Object>());
            return avatar;
        }

        // The controller whose layers and states play; an Animator Override Controller only swaps its clips.
        private static AnimatorController Base(RuntimeAnimatorController runtime)
        {
            while (runtime is AnimatorOverrideController over) runtime = over.runtimeAnimatorController;
            return runtime as AnimatorController;
        }

        // The clip that plays where the controller names this one.
        private static AnimationClip Played(RuntimeAnimatorController runtime, AnimationClip clip)
        {
            if (!(runtime is AnimatorOverrideController over)) return clip;
            clip = Played(over.runtimeAnimatorController, clip);
            var swapped = over[clip];
            return swapped ? swapped : clip;
        }

        // Without rich-text tags or line breaks, shortened for a path.
        private static string Plain(string name)
        {
            string plain = System.Text.RegularExpressions.Regex.Replace(name ?? "", "<[^>]*>", "").Replace('\n', ' ').Trim();
            if (plain.Length == 0) return "(unnamed)";
            return plain.Length > 40 ? plain.Substring(0, 40) + "..." : plain;
        }

        // VRChat's maximum of controls per menu page.
        private const int MenuLimit = 8;

        // ancestors: menus open above this one (naming one is a loop). seen: menus already read.
        private static void ReadMenu(Avatar avatar, Object menu, string path, HashSet<Object> seen, List<Object> ancestors)
        {
            if (!seen.Add(menu)) return;
            ancestors.Add(menu);
            using (var serialized = new SerializedObject(menu))
            {
                var controls = serialized.FindProperty("controls");
                if (controls != null && controls.arraySize > MenuLimit) avatar.MenuIssues.Add(("full", path + " (" + controls.arraySize + " controls)", menu));
                for (int i = 0; controls != null && i < controls.arraySize; i++)
                {
                    var control = controls.GetArrayElementAtIndex(i);
                    string name = control.FindPropertyRelative("name")?.stringValue;
                    string here = path + " > " + Plain(name);
                    var typeProperty = control.FindPropertyRelative("type");
                    int code = typeProperty?.intValue ?? 0;
                    string type = typeProperty != null && typeProperty.propertyType == SerializedPropertyType.Enum && typeProperty.enumValueIndex >= 0 ? typeProperty.enumNames[typeProperty.enumValueIndex]
                        : code == 101 ? "Button" : code == 102 ? "Toggle" : code == 103 ? "SubMenu" : code > 200 && code < 300 ? "Puppet" : "";
                    string parameter = control.FindPropertyRelative("parameter.name")?.stringValue;
                    if (!string.IsNullOrEmpty(parameter)) avatar.Controls.Add(new MenuControl { Path = here, Parameter = parameter, Menu = menu, Type = type, Value = control.FindPropertyRelative("value")?.floatValue ?? 1 });
                    var subs = control.FindPropertyRelative("subParameters");
                    bool anySub = false;
                    // Only puppets use sub-parameters; a Toggle or Button can keep stale ones from before a type change.
                    for (int j = 0; subs != null && type.Contains("Puppet") && j < subs.arraySize; j++)
                    {
                        string sub = subs.GetArrayElementAtIndex(j).FindPropertyRelative("name")?.stringValue;
                        if (string.IsNullOrEmpty(sub)) continue;
                        anySub = true;
                        avatar.Controls.Add(new MenuControl { Path = here, Parameter = sub, Menu = menu, Type = "Sub", Value = type == "TwoAxisPuppet" ? -1 : 0 });
                    }
                    var subMenu = control.FindPropertyRelative("subMenu")?.objectReferenceValue;
                    if (type == "SubMenu")
                    {
                        if (!subMenu) avatar.MenuIssues.Add(("empty", here, menu));
                        else if (ancestors.Contains(subMenu)) avatar.MenuIssues.Add(("loop", here, menu));
                        else ReadMenu(avatar, subMenu, here, seen, ancestors);
                    }
                    // A Button or Toggle without a parameter is often a label (GoGo Loco, SPS, VRCFT); puppets need one.
                    else if (type.Length > 0 && type != "Button" && type != "Toggle" && !anySub) avatar.MenuIssues.Add(("nothing", here, menu));
                }
            }
            ancestors.RemoveAt(ancestors.Count - 1);
        }

        // Checks the avatar as authored and, with includeBuild, a hidden copy put through the upload's build steps (Modular Avatar, VRCFury, NDMF
        // plugins, d4rk...). Breakage (missing parameters, dead menu controls) is judged on the uploaded version: what a tool adds counts, what the
        // build fixes is not shown, what only the build causes says so. Types and unused entries are judged as authored only: build tools retype and
        // trim parameters on purpose.
        // syncedBits: of the uploaded version (as authored when that is not checked).
        internal static List<Finding> Run(GameObject root, bool includeBuild, out string buildError, out int syncedBits)
        {
            buildError = null;
            syncedBits = Read(root).SyncedBits;
            if (!includeBuild) return Group(Check(root));
            (List<Finding> Findings, HashSet<string> Names, int Bits, List<Finding> Notes, HashSet<string> StillWrong) built;
            try { built = CheckBuilt(root); }
            catch (Exception e) { buildError = e.GetBaseException().Message; return Group(Check(root)); }
            syncedBits = built.Bits;
            var merged = Merge(Check(root, laterNames: built.Names), built.Findings, Read(root), built.StillWrong);
            // From Arclight's own passes in that build; they point at the avatar as authored.
            foreach (var note in built.Notes) { note.Target = root; merged.Add(note); }
            return Group(merged);
        }

        // Advice from Arclight's own build passes (AnalyzerBuildNotes), read right after the hidden build.
        // - VRCFury had not built the avatar when Arclight ran, so only exact duplicates were removed: far less optimized than possible, and the
        //   build only gives an easily missed warning.
        // - Skinned meshes that stayed separate renderers, with the reason per group: often one setting away from merging.
        internal static List<Finding> BuildNotes(bool vrcfuryStoodDown, Dictionary<string, List<string>> skinnedWhyNot)
        {
            var notes = new List<Finding>();
            if (vrcfuryStoodDown)
                notes.Add(new Finding
                {
                    Severity = Severity.WorthChecking, Key = "vrcfury",
                    Title = "Arclight Optimizer barely runs on this upload: VRCFury doesn't build the avatar first",
                    Detail = "The avatar has VRCFury components, but VRCFury had not built it when Arclight ran, so its animation was incomplete. " +
                        "Arclight then only merges exact duplicate meshes and audio, and skips textures, animators and every other optimization.",
                    Fix = "Upload with VRCFury enabled and don't bake the avatar by hand beforehand. If VRCFury is enabled and this still shows, a VRCFury update may have changed how it marks a built avatar: please report it."
                });
            if (skinnedWhyNot != null && skinnedWhyNot.Count > 0)
            {
                var reasons = skinnedWhyNot.OrderByDescending(p => p.Value.Count).ThenBy(p => p.Key, StringComparer.Ordinal).ToList();
                notes.Add(new Finding
                {
                    Severity = Severity.TidyUp, Key = "whynot|skinned",
                    Title = N(reasons.SelectMany(p => p.Value).Distinct().Count(), "skinned mesh") + " couldn't be merged by Arclight",
                    Detail = "Each skinned mesh is drawn on its own. Arclight merges those that are provably drawn the same way and left these alone (another optimizer may still have joined some):\n" +
                        string.Join("\n", reasons.Take(8).Select(p => "• " + p.Key + ": " + string.Join(", ", p.Value.Distinct().Take(6)) + (p.Value.Distinct().Count() > 6 ? ", ..." : ""))) +
                        (reasons.Count > 8 ? "\n• and " + (reasons.Count - 8) + " more reasons" : ""),
                    Fix = "Where a reason names a setting (lighting point, renderer settings, mesh data), making it the same as on the other meshes lets them merge. Leave the rest as they are.",
                    Identity = string.Join("\n", reasons.Select(p => p.Key + ": " + string.Join(",", p.Value.Distinct().OrderBy(n => n, StringComparer.Ordinal))))
                });
            }
            return notes;
        }

        internal static List<Finding> Merge(List<Finding> authored, List<Finding> builtFindings, Avatar source, HashSet<string> stillWrong)
        {
            bool Breaks(Finding f) => Breakage(f);
            // These count only when the build tools left them wrong (StillWrong): before the build, Modular Avatar may not have added an object yet
            // or VRCFury evened out Write Defaults.
            bool InBoth(Finding f) => new[] { "path|", "driver|", "playdead|", "wd|", "emptywd|" }.Any(p => f.Key.StartsWith(p, StringComparison.Ordinal));
            var authoredKeys = new HashSet<string>(authored.Select(f => f.Key));
            var result = authored.Where(f => !Breaks(f) && (!InBoth(f) || stillWrong.Contains(f.Key))).ToList();
            // The uploaded version's own finding: its names are what the upload really lacks (keys group several names).
            foreach (var finding in builtFindings.Where(f => !InBoth(f)))
            {
                finding.Where = authoredKeys.Contains(finding.Key) ? null : "Only in the uploaded version: a tool that runs at upload causes this";
                // The button writes to the avatar's own controller, so it gets only names that one lacks. The others belong to a controller a tool
                // merges in, possibly renamed.
                if (finding.Data is Fixes.Parameters missing)
                {
                    var own = authored.FirstOrDefault(f => f.Key == finding.Key)?.Data as Fixes.Parameters;
                    int brought = missing.Names.RemoveAll(n => own == null || own.Names.All(o => o.Name != n.Name));
                    if (brought > 0) finding.Fix += " " + (missing.Names.Count == 0 ? "All" : brought.ToString()) + " of these belong to a controller a tool adds at upload (an outfit's, for example): add them there instead.";
                    if (missing.Names.Count == 0) finding.Data = null;
                }
                // The built copy is deleted: point at the authored asset it came from.
                finding.Target = finding.Playable != null ? source.Playables.FirstOrDefault(p => p.Name == finding.Playable)?.Controller
                    : new[] { "face|", "readonly|", "contacts|", "limit|", "planeglobal|" }.Any(p => finding.Key.StartsWith(p, StringComparison.Ordinal)) ? source.Descriptor
                    : finding.Key.StartsWith("menu", StringComparison.Ordinal) || finding.Key.StartsWith("puppet|", StringComparison.Ordinal) ? source.MenuAsset : source.ExpressionAsset;
                result.Add(finding);
            }
            return result;
        }

        // Keys of the problems above that an avatar still has. Ask after Modular Avatar and VRCFury, before any optimizer: optimizers delete curves
        // and driver entries that reach nothing, which hides the mistake without mending it.
        internal static HashSet<string> StillWrong(GameObject root)
        {
            var findings = new List<Finding>();
            var avatar = Read(root);
            if (avatar.Descriptor)
            {
                foreach (var playable in avatar.Playables) { AnimationTargets(avatar, playable, findings); WriteDefaults(playable, findings); DeadStates(playable, findings, built: true); }
                DriverTargets(avatar, findings);
                Behaviourals(avatar, findings);
            }
            return new HashSet<string>(findings.Select(f => f.Key));
        }

        // Judged on the uploaded version: upload tools often fix them (Modular Avatar, VRCFury).
        internal static bool Breakage(Finding f) => new[] { "missing|", "menu|", "menus|", "menuvalue", "budget", "puppet|", "ft|", "control|",
            "condtype|", "face|", "readonly|", "contacts|", "playaudio|", "driveradd|", "layer0|", "limit|", "planeglobal|" }.Any(p => f.Key.StartsWith(p, StringComparison.Ordinal));

        // True while CheckBuilt runs the upload steps: silences the upload report (UploadReport) for that copy.
        internal static bool Building { get; private set; }

        private static (List<Finding>, HashSet<string>, int, List<Finding>, HashSet<string>) CheckBuilt(GameObject root) => WithBuilt(root, null, clone =>
        {
            var avatar = Read(clone);
            return (Check(clone, built: true), new HashSet<string>(avatar.Playables.SelectMany(p => p.Controller.parameters.Select(q => q.name)), StringComparer.Ordinal), avatar.SyncedBits,
                BuildNotes(AnalyzerBuildNotes.VrcfuryStoodDown, StillApart(clone, AnalyzerBuildNotes.SkinnedWhyNot)), AnalyzerBuildNotes.StillWrong ?? StillWrong(clone));
        });

        // A crashed build leaves its folder behind. Builds end before the editor does anything else, so a folder found after a script load is a
        // leftover.
        [InitializeOnLoadMethod]
        private static void Tidy() => EditorApplication.delayCall += () => { if (!EditorApplication.isPlayingOrWillChangePlaymode && !Building) DeleteLeftovers(); };

        internal static void DeleteLeftovers()
        {
            foreach (string folder in AssetDatabase.GetSubFolders("Assets").Where(f => System.Text.RegularExpressions.Regex.IsMatch(f, "^Assets/__Arclight(Analyzer|KeptTextureSummary)_[0-9a-f]{32}$")))
                AssetDatabase.DeleteAsset(folder);
        }

        // Another optimizer can merge what Arclight left apart: only meshes still on the finished avatar count.
        internal static Dictionary<string, List<string>> StillApart(GameObject built, Dictionary<string, List<string>> whyNot)
        {
            var names = new HashSet<string>(built.GetComponentsInChildren<SkinnedMeshRenderer>(true).Select(r => r.name));
            // A reason's subject can follow the name.
            return whyNot?.ToDictionary(p => p.Key, p => p.Value.Where(w => names.Contains(w) || names.Any(n => w.StartsWith(n + ": ", StringComparison.Ordinal))).ToList()).Where(p => p.Value.Count > 0).ToDictionary(p => p.Key, p => p.Value);
        }

        // Runs the upload's build steps on a hidden copy, hands it to use, then deletes it and everything the steps saved. prepare: changes the copy
        // first.
        internal static T WithBuilt<T>(GameObject root, Action<GameObject> prepare, Func<GameObject, T> use)
        {
            string temporary = "Assets/__ArclightAnalyzer_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(temporary));
            var scene = EditorSceneManager.NewPreviewScene();
            var clone = Object.Instantiate(root);
            clone.name = root.name;
            var sdk = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("VRC.SDKBase.Editor.BuildPipeline.VRCBuildPipelineCallbacks")).FirstOrDefault(t => t != null);
            try
            {
                SceneManager.MoveGameObjectToScene(clone, scene);
                clone.SetActive(true); // Only an active avatar can be uploaded, and build steps skip inactive objects.
                prepare?.Invoke(clone);
                Building = true;
                AnalyzerBuildNotes.Reset(); // A build without Arclight's passes must not show an earlier build's notes.
                // The SDK's entry point runs every upload hook in order; no SDK: NDMF alone.
                var build = sdk?.GetMethod("OnPreprocessAvatar", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(GameObject) }, null);
                using (HiddenBuildHooks.LeaveOut())
                using (new OverrideTemporaryDirectoryScope(temporary))
                {
                    if (build != null) { if (build.Invoke(null, new object[] { clone }) is bool ok && !ok) throw new InvalidOperationException("A build step stopped the build. The console says which."); }
                    else AvatarProcessor.ProcessAvatar(clone);
                }
                Building = false;
                return use(clone);
            }
            finally
            {
                Building = false;
                if (clone) Object.DestroyImmediate(clone);
                EditorSceneManager.ClosePreviewScene(scene);
                // Upload cleanup: tools restore what they changed and delete their temporary files.
                using (new OverrideTemporaryDirectoryScope(temporary)) sdk?.GetMethod("OnPostprocessAvatar", Type.EmptyTypes)?.Invoke(null, null);
                AssetDatabase.DeleteAsset(temporary);
            }
        }

        // built: the uploaded version, only breakage is checked. laterNames: animator parameters the uploaded version has. images: decode large
        // textures for the empty-texture card, the one slow check.
        internal static List<Finding> Check(GameObject root, bool built = false, ICollection<string> laterNames = null, bool images = true)
        {
            var findings = new List<Finding>();
            var avatar = Read(root);
            if (!avatar.Descriptor) return findings;
            foreach (var playable in avatar.Playables)
            {
                MissingParameters(avatar, playable, findings);
                AnimationTargets(avatar, playable, findings);
                if (!built) { WriteDefaults(playable, findings); DeadLayers(avatar, playable, findings); DeadStates(playable, findings); }
            }
            DriverTargets(avatar, findings);
            if (avatar.Playables.Count > 0) LayerControls(avatar, findings);
            SetupChecks(avatar, findings);
            MenuStructure(avatar, findings);
            if (!built) { StartStates(avatar, findings); Components(avatar, findings, laterNames); MaterialChecks(avatar, findings); CapChecks(avatar, findings); if (images) EmptyTextureChecks(avatar, findings); RootController(avatar, findings); }
            ExpressionsAndMenu(avatar, findings, built, laterNames);
            return findings;
        }

        // VRChat plays only the descriptor's playable layers and replaces the controller on the root's Animator: one there with states that no
        // playable layer names works in the editor and is silently dropped at upload. Judged as authored, by controller object (the build copies
        // controllers, so identity means nothing there). Silent with any Modular Avatar or VRCFury component on the avatar: those can merge a
        // controller in at upload. Advice only.
        private static void RootController(Avatar avatar, List<Finding> findings)
        {
            var animator = avatar.Root.GetComponent<Animator>();
            var runtime = animator ? animator.runtimeAnimatorController : null;
            var controller = Base(runtime);
            if (!controller || avatar.Playables.Any(p => p.Controller == controller)) return;
            var layers = controller.layers.Where(l => ControllerWalk.States(l.stateMachine).Any()).Select(l => l.name).ToList();
            if (layers.Count == 0) return;
            if (avatar.Root.GetComponentsInChildren<Component>(true).Any(c => c && (RivalState.WiresAtUpload(c.GetType()) ||
                    (c.GetType().Namespace ?? "").StartsWith("nadena.dev.modular_avatar", StringComparison.Ordinal)))) return;
            // No playable layer of its own: this controller is the whole animation setup.
            bool nothingElse = avatar.Playables.Count == 0;
            findings.Add(new Finding
            {
                Severity = nothingElse ? Severity.Broken : Severity.WorthChecking,
                Key = "deadanim|" + controller.name, Target = animator,
                Title = "The Animator's controller \"" + controller.name + "\" isn't used in VRChat",
                Detail = "VRChat only plays the controllers listed under Playable Layers in the avatar descriptor, and replaces the one on the avatar's Animator. " +
                    "This controller isn't in that list, so " + N(layers.Count, "layer", "works", "work") + " in the editor but never in game: " + Join(layers, 6) + "." +
                    (nothingElse ? " The descriptor has no custom playable layers, so none of this avatar's own animation is uploaded." : ""),
                Fix = "In the avatar descriptor, tick Customize under Playable Layers and put this controller in the layer it belongs to (usually FX). " +
                    "If it is only there for previewing in the editor, it's fine as it is.",
                Identity = string.Join("\n", layers)
            });
        }

        // Check 1: parameters read but not declared. Unity then reads nothing it can rely on.
        private static void MissingParameters(Avatar avatar, Playable playable, List<Finding> findings)
        {
            var controller = playable.Controller;
            var declared = new HashSet<string>(controller.parameters.Select(p => p.name), StringComparer.Ordinal);
            // By name; Type: what the read implies.
            var reads = new Dictionary<string, (string How, AnimatorControllerParameterType Type, List<string> Where)>(StringComparer.Ordinal);
            void Read(string name, string how, AnimatorControllerParameterType type, string where)
            {
                if (string.IsNullOrEmpty(name) || declared.Contains(name)) return;
                if (!reads.TryGetValue(name, out var entry)) reads[name] = entry = (how, type, new List<string>());
                else if (Rank(how) < Rank(entry.How)) reads[name] = entry = (how, type, entry.Where);
                if (!entry.Where.Contains(where)) entry.Where.Add(where);
            }
            var tested = new Dictionary<string, HashSet<AnimatorConditionMode>>(StringComparer.Ordinal); // How conditions test each name.
            void Motion(Motion motion, string where, HashSet<Motion> seen)
            {
                if (!(motion is BlendTree tree) || !seen.Add(tree)) return;
                if (tree.blendType == BlendTreeType.Direct)
                    foreach (var child in tree.children) Read(child.directBlendParameter, "direct", AnimatorControllerParameterType.Float, where);
                else
                {
                    Read(tree.blendParameter, "tree", AnimatorControllerParameterType.Float, where);
                    if (tree.blendType != BlendTreeType.Simple1D) Read(tree.blendParameterY, "tree", AnimatorControllerParameterType.Float, where);
                }
                foreach (var child in tree.children) Motion(child.motion, where, seen);
            }
            void Transitions(IEnumerable<AnimatorTransitionBase> transitions, string where)
            {
                foreach (var transition in transitions.Where(t => t))
                    foreach (var condition in transition.conditions)
                    {
                        Read(condition.parameter, "condition", AnimatorControllerParameterType.Float, where);
                        tested.At(condition.parameter ?? "").Add(condition.mode);
                    }
            }
            var motions = new HashSet<Motion>();
            for (int index = 0; index < controller.layers.Length; index++)
            {
                var layer = controller.layers[index];
                var machine = layer.syncedLayerIndex >= 0 && layer.syncedLayerIndex < controller.layers.Length ? controller.layers[layer.syncedLayerIndex].stateMachine : layer.stateMachine;
                foreach (var (sm, state) in ControllerWalk.States(machine))
                {
                    string where = layer.name;
                    var motion = layer.syncedLayerIndex >= 0 ? layer.GetOverrideMotion(state) : state.motion;
                    Motion(motion, where, motions);
                    if (layer.syncedLayerIndex >= 0) continue; // Shares the source layer's transitions and parameters.
                    Transitions(state.transitions, where);
                    if (state.speedParameterActive) Read(state.speedParameter, "state", AnimatorControllerParameterType.Float, where);
                    if (state.timeParameterActive) Read(state.timeParameter, "state", AnimatorControllerParameterType.Float, where);
                    if (state.cycleOffsetParameterActive) Read(state.cycleOffsetParameter, "state", AnimatorControllerParameterType.Float, where);
                    if (state.mirrorParameterActive) Read(state.mirrorParameter, "state", AnimatorControllerParameterType.Bool, where);
                }
                if (layer.syncedLayerIndex >= 0) continue;
                foreach (var sm in ControllerWalk.Machines(machine))
                {
                    Transitions(sm.anyStateTransitions, layer.name);
                    Transitions(sm.entryTransitions, layer.name);
                    foreach (var child in sm.stateMachines) Transitions(sm.GetStateMachineTransitions(child.stateMachine), layer.name);
                }
            }

            // One card per controller, one line per way of reading: stays short when many are missing.
            var expressionNames = new HashSet<string>(avatar.Expressions.Select(e => e.Name), StringComparer.Ordinal);
            // Blend tree weights and inputs and state speed/time read only a Float, whatever the Expression Parameter is (VRChat converts it). A name
            // only conditions read takes the Expression Parameter's type when every test works on it, else the type the tests need.
            AnimatorControllerParameterType TypeOf(string name, AnimatorControllerParameterType implied)
            {
                if (reads[name].How != "condition") return implied;
                var modes = tested[name];
                var listed = avatar.Expressions.FirstOrDefault(e => e.Name == name);
                if (listed != null && modes.All(m => Fits(listed.Type, m))) return listed.Type;
                return new[] { AnimatorControllerParameterType.Bool, AnimatorControllerParameterType.Float }.Where(t => modes.All(m => Fits(t, m))).DefaultIfEmpty(AnimatorControllerParameterType.Int).First();
            }
            if (reads.Count == 0) return;
            var all = reads.OrderBy(p => Rank(p.Value.How)).ThenBy(p => p.Key, StringComparer.Ordinal).ToList();
            var lines = new List<string>();
            foreach (var group in all.GroupBy(p => p.Value.How))
            {
                var names = group.Select(p => p.Key).ToList();
                bool one = names.Count == 1;
                // Effect first, so the sentence reads the same for one name or many.
                string effect = group.Key == "direct" ? (one ? "This one sets how strongly an animation plays, so that animation stays off" : "These set how strongly animations play, so those animations stay off")
                    : group.Key == "tree" ? (one ? "This one decides what a blend tree plays, so the tree behaves unpredictably" : "These decide what blend trees play, so those trees behave unpredictably")
                    : group.Key == "condition" ? (one ? "This one decides when a transition happens, so that transition never fires as it should" : "These decide when transitions happen, so those transitions never fire as they should")
                    : (one ? "This one sets a state's speed, time or mirroring, which stays at its default" : "These set states' speed, time or mirroring, which stay at their defaults");
                lines.Add("• " + effect + ": " + Join(names, 6) + ".");
            }
            int inExpressions = all.Count(p => expressionNames.Contains(p.Key));
            if (inExpressions > 0) lines.Add(inExpressions == all.Count ? (all.Count == 1 ? "It's already in your Expression Parameters, so only " + playable.Name + " needs it."
                : "They're already in your Expression Parameters, so only " + playable.Name + " needs them.")
                : inExpressions + " of them are already in your Expression Parameters.");
            var layersUsed = all.SelectMany(p => p.Value.Where).Distinct().ToList();
            lines.Add("Found in " + (layersUsed.Count == 1 ? "layer " : "layers ") + Join(layersUsed, 4) + ".");
            findings.Add(new Finding
            {
                Severity = Severity.Broken,
                Key = "missing|" + playable.Name, Playable = playable.Name,
                Title = all.Count == 1 ? playable.Name + " uses a parameter it doesn't have: \"" + all[0].Key + "\"" : playable.Name + " uses " + all.Count + " parameters it doesn't have",
                Detail = string.Join("\n", lines),
                Fix = "Open the " + playable.Name + " controller, go to its Parameters tab and add " + string.Join(", ", all.Take(20).Select(p => "\"" + p.Key + "\" (" + TypeOf(p.Key, p.Value.Type) + ")")) +
                    (all.Count > 20 ? " and " + (all.Count - 20) + " more" : "") + ". If these came with a template (face tracking, for example), its setup guide lists them.",
                Target = controller,
                Data = new Fixes.Parameters { Names = all.Select(p => (p.Key, TypeOf(p.Key, p.Value.Type))).ToList() },
                Identity = string.Join("\n", all.Select(p => p.Key + " " + p.Value.How + " " + string.Join(",", p.Value.Where)))
            });
        }

        // "1 layer" / "3 layers", with an agreeing verb: N(1, "layer", "never does", "never do").
        internal static string N(int n, string noun, string one = null, string many = null) =>
            n + " " + (n == 1 ? noun : noun.EndsWith("s") || noun.EndsWith("sh") || noun.EndsWith("ch") || noun.EndsWith("x") || noun.EndsWith("z") ? noun + "es" : noun + "s") + (one == null ? "" : " " + (n == 1 ? one : many));

        internal static string Short(string path)
        {
            var parts = path.Split('/');
            return parts.Length <= 3 ? path : "…/" + string.Join("/", parts.Skip(parts.Length - 3));
        }

        internal static string Join(IReadOnlyList<string> names, int n) =>
            string.Join(", ", names.Take(n).Select(x => "\"" + x + "\"")) + (names.Count > n ? " and " + (names.Count - n) + " more" : "");

        private static int Rank(string how) => how == "direct" ? 0 : how == "tree" ? 1 : how == "condition" ? 2 : 3;

        // Checks 2 and 3: expression parameters, menu and animators agree on names and types.
        private static void ExpressionsAndMenu(Avatar avatar, List<Finding> findings, bool built, ICollection<string> laterNames)
        {
            var animatorTypes = new Dictionary<string, List<(string Playable, AnimatorControllerParameterType Type)>>(StringComparer.Ordinal);
            foreach (var playable in avatar.Playables)
                foreach (var p in playable.Controller.parameters)
                {
                    animatorTypes.At(p.name).Add((playable.Name, p.type));
                }
            var expressionNames = new HashSet<string>(avatar.Expressions.Select(e => e.Name), StringComparer.Ordinal);
            var menuNames = new HashSet<string>(avatar.Controls.Select(c => c.Parameter), StringComparer.Ordinal);

            // A submenu still opens and a puppet still moves its own parameters when the one they set on opening is missing.
            bool Opens(MenuControl c) => c.Type == "SubMenu" || c.Type.Contains("Puppet");
            foreach (var group in avatar.Controls.Where(c => Opens(c) && !expressionNames.Contains(c.Parameter)).GroupBy(c => c.Parameter))
                findings.Add(new Finding
                {
                    Severity = Severity.WorthChecking,
                    Key = "menu|" + group.Key + "|open",
                    Title = "A submenu or puppet sets \"" + group.Key + "\" when it opens, but that isn't an Expression Parameter",
                    Detail = "The control itself still works; only this extra parameter isn't set. Control: " + string.Join("; ", group.Select(c => c.Path).Distinct().Take(5)) + ".",
                    Fix = "If something should react to it opening, add \"" + group.Key + "\" to the avatar's Expression Parameters. Otherwise clear the control's Parameter, or ignore this.",
                    Target = group.First().Menu,
                    Identity = string.Join("\n", group.Select(c => c.Path).Distinct())
                });
            foreach (var group in avatar.Controls.Where(c => !Opens(c) && !expressionNames.Contains(c.Parameter)).GroupBy(c => c.Parameter))
                findings.Add(new Finding
                {
                    Severity = Severity.Broken,
                    Key = "menu|" + group.Key,
                    Title = "A menu control does nothing: \"" + group.Key + "\" isn't an Expression Parameter",
                    Detail = "The menu can only change Expression Parameters, so pressing this control has no effect. Control: " +
                        string.Join("; ", group.Select(c => c.Path).Distinct().Take(5)) + ".",
                    Fix = "Add \"" + group.Key + "\" to the avatar's Expression Parameters with the type the animator uses" +
                        (animatorTypes.TryGetValue(group.Key, out var used) ? " (" + used[0].Type + ")" : "") + ", or point the control at the right parameter.",
                    Target = group.First().Menu,
                    Identity = string.Join("\n", group.Select(c => c.Path).Distinct())
                });

            var listed = avatar.Expressions.GroupBy(e => e.Name).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var types = listed.ToDictionary(p => p.Key, p => p.Value.Type, StringComparer.Ordinal);
            // Values the parameter can't hold: an Int that isn't a whole number from 0 to 255 or a Float outside -1 to 1, unless it has a range of
            // its own. An Int toggle at 0 is fine: swap menus pick option 0 with it.
            var badValues = avatar.Controls.Where(c => (c.Type == "Toggle" || c.Type == "Button") && listed.TryGetValue(c.Parameter, out var p) &&
                p.Type != AnimatorControllerParameterType.Bool && !p.Holds(c.Value)).ToList();
            bool ownRange = badValues.Any(c => listed[c.Parameter].OwnRange);
            if (badValues.Count > 0)
                findings.Add(new Finding
                {
                    Severity = Severity.Broken, Key = "menuvalue", Target = badValues[0].Menu,
                    Title = N(badValues.Count, "menu control", "sets", "set") + " a value its parameter can't use",
                    Detail = "Ints hold whole numbers from 0 to 255 and Floats -1 to 1" + (ownRange ? " unless you set another size or sign" : "") + ", so these controls can't set what they ask for:\n" +
                        string.Join("\n", badValues.Take(8).Select(c => "• " + c.Path + " (\"" + c.Parameter + "\" = " + c.Value +
                            (listed[c.Parameter].OwnRange ? ", which holds " + listed[c.Parameter].Min + " to " + listed[c.Parameter].Max : "") + ")")) + (badValues.Count > 8 ? "\n• and " + (badValues.Count - 8) + " more" : ""),
                    Fix = ownRange ? "In the menu, keep each value in its parameter's range." : "In the menu, keep each value in range: 0–255 for Int, -1 to 1 for Float.",
                    Identity = string.Join("\n", badValues.Select(c => c.Path + " " + c.Parameter + " " + c.Value))
                });

            // Radial and axis puppets only write Floats: no effect on a Bool or Int.
            foreach (var group in avatar.Controls.Where(c => c.Type == "Sub" && types.TryGetValue(c.Parameter, out var t) && t != AnimatorControllerParameterType.Float).GroupBy(c => c.Parameter))
                findings.Add(new Finding
                {
                    Severity = Severity.Broken,
                    Key = "puppet|" + group.Key,
                    Title = "A puppet control does nothing: \"" + group.Key + "\" is a " + types[group.Key] + ", not a Float",
                    Detail = "Radial and axis puppets can only move Float parameters. Control: " + string.Join("; ", group.Select(c => c.Path).Distinct().Take(5)) + ".",
                    Fix = "Change \"" + group.Key + "\" to Float in Expression Parameters and in the animator, or use a Toggle or Button for it instead.",
                    Target = group.First().Menu,
                    Identity = string.Join("\n", group.Select(c => c.Path).Distinct())
                });

            // Face tracking (VRCFaceTracking) sends OSC, which only reaches Expression Parameters: an animator parameter named like one ("FT/v2/..."
            // or "v2/...") but not listed never gets a value. Names the animator writes itself (a clip's Animator curve or a Parameter Driver, as
            // binary decoders do) aren't fed by OSC.
            var written = new HashSet<string>(avatar.Playables.SelectMany(ClipsOf)
                .SelectMany(c => AnimationUtility.GetCurveBindings(c)).Where(b => b.type == typeof(Animator) && b.path.Length == 0).Select(b => b.propertyName), StringComparer.Ordinal);
            written.UnionWith(DriverSets(avatar));
            var unreachable = animatorTypes.Keys.Where(n => (n.StartsWith("FT/v2/", StringComparison.Ordinal) || n.StartsWith("v2/", StringComparison.Ordinal)) && !expressionNames.Contains(n) && !written.Contains(n))
                .OrderBy(n => n, StringComparer.Ordinal).ToList();
            // Binary bits (JawOpen1, JawOpen2, ...Negative) carry the synced data and must be synced; the plain value behind them can stay local. A
            // plain value without bits (templates send the eyes so) is all others get, so it must be synced. Judge a bit by name: templates list it
            // as Bool even where the animator has a Float.
            bool Bit(string n) => char.IsDigit(n[n.Length - 1]) || n.EndsWith("Negative", StringComparison.Ordinal);
            bool Local(string n) => !Bit(n) &&
                new[] { "1", "2", "4", "8" }.Any(bit => animatorTypes.ContainsKey(n + bit) || expressionNames.Contains(n + bit));
            var values = unreachable.Where(Local).ToList();
            var synced = unreachable.Where(n => !Local(n)).ToList();
            if (unreachable.Count > 0)
                findings.Add(new Finding
                {
                    Severity = Severity.WorthChecking, Key = "ft|", Target = avatar.ExpressionAsset,
                    Title = N(unreachable.Count, "face-tracking parameter", "can't receive", "can't receive") + " tracking data",
                    Detail = "Face tracking can only send values to Expression Parameters. " + (unreachable.Count == 1 ? "This one is in the animator but missing from Expression Parameters, so it never moves: " : "These are in the animator but missing from Expression Parameters, so they never move: ") +
                        Join(unreachable, 8) + ".",
                    Fix = (values.Count > 0 && avatar.ExpressionAsset ? "List " + Join(values, 4) + " in Expression Parameters with Synced off (no synced bits). " : "") +
                        (synced.Count > 0 ? "Add " + Join(synced, 4) + " to Expression Parameters by hand with Synced on" + (synced.Any(Bit) ? " (as Bool where the name ends in a number or Negative)" : "") + ": they carry the tracking to other players and cost " +
                            N(synced.Sum(n => Bit(n) || animatorTypes[n][0].Type == AnimatorControllerParameterType.Bool ? 1 : 8), "synced bit") + ". " : "") + "Reinstalling the face-tracking template's parameters also works.",
                    // Only what can stay local gets a button: syncing spends the user's bit budget.
                    Data = values.Count > 0 && avatar.ExpressionAsset ? new Fixes.ExpressionAdds { Names = values.Select(n => (n, animatorTypes[n][0].Type)).ToList() } : null,
                    Identity = string.Join("\n", unreachable)
                });

            if (built) return;
            var read = BehaviourReads(avatar);
            // Emote and face-blend parameters of VRChat's own controllers (left as default, so not read here).
            foreach (var expression in avatar.Expressions.Where(e => e.Name != "VRCEmote" && e.Name != "VRCFaceBlendH" && e.Name != "VRCFaceBlendV"))
            {
                if (!animatorTypes.TryGetValue(expression.Name, out var used))
                {
                    if (read.Contains(expression.Name) || laterNames != null && laterNames.Contains(expression.Name)) continue; // A tool adds it at upload.
                    bool fromMenu = menuNames.Contains(expression.Name);
                    findings.Add(new Finding
                    {
                        Severity = fromMenu ? Severity.WorthChecking : Severity.TidyUp,
                        Key = "unused|" + expression.Name,
                        Title = fromMenu ? "A menu control changes \"" + expression.Name + "\", but nothing reacts to it" : "Expression parameter \"" + expression.Name + "\" isn't used by anything",
                        Detail = (fromMenu ? "No animator has a parameter with this name, so the control does nothing on the avatar."
                            : "No animator has a parameter with this name, so its value goes nowhere.") +
                            (expression.Synced ? " It still takes " + N(expression.Bits, "synced bit") + "." : ""),
                        Fix = fromMenu ? "Add a " + expression.Type + " parameter named \"" + expression.Name + "\" to the controller that should react (usually FX), or fix the spelling in one of the two places."
                            : "If it's a leftover (an old toggle, for example), remove it from Expression Parameters. If an OSC app or a build tool fills it in, it's fine as it is.",
                        Target = avatar.ExpressionAsset
                    });
                    continue;
                }
                foreach (var (playable, type) in used.Where(u => Lossy(expression.Type, u.Type)))
                    findings.Add(new Finding
                    {
                        Severity = Severity.WorthChecking,
                        Key = "type|" + playable + "|" + expression.Name, Playable = playable,
                        Title = "\"" + expression.Name + "\" is a " + expression.Type + " in Expression Parameters but " + (type == AnimatorControllerParameterType.Int ? "an " : "a ") + type + " in " + playable,
                        Detail = "VRChat converts the value on the way in, and " + Conversion(expression.Type) + " That's fine if it's intended.",
                        Fix = "If not intended, use the same type in Expression Parameters and the " + playable + " controller.",
                        Target = avatar.Playables.First(p => p.Name == playable).Controller
                    });
            }
        }

        // A Float or Int holds every Bool, a Float every Int, as templates intend; these lose values.
        private static bool Lossy(AnimatorControllerParameterType from, AnimatorControllerParameterType to) =>
            from == AnimatorControllerParameterType.Float && (to == AnimatorControllerParameterType.Int || to == AnimatorControllerParameterType.Bool) ||
            from == AnimatorControllerParameterType.Int && to == AnimatorControllerParameterType.Bool;

        private static string Conversion(AnimatorControllerParameterType from) =>
            from == AnimatorControllerParameterType.Float ? "fractions are lost: 0.5 doesn't arrive as 0.5." : "every value above 0 becomes true, so 2 and 1 look the same.";
    }
}
