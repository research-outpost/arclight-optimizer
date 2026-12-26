using System;
using System.Linq;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // VRCFury's presence and build state, without referencing its package. Its builder runs exactly when the avatar carries one of its components
    // (its ShouldRun gate); none means it deliberately passed the avatar over. It adds the built marker (VRCFuryTest) at the end of its bake.
    internal static class VrcfuryInterop
    {
        // For whoever looks at a copy built without its animation (see AnalyzerBuildNotes.VrcfuryStoodDown).
        internal const string StoodDown = "VRCFury did not build this copy, so Arclight skipped everything that depends on the animation. " +
            "What is compared here is not what an upload would make: turn VRCFury on for this avatar and compare again.";

        // The base type its builder tests with, found once per session; a package add/remove reloads the domain, so never stale. Null when the
        // package is absent or its assembly has not loaded.
        private static readonly Lazy<Type> furyBase = new Lazy<Type>(() =>
        {
            if (!PackageInstalled) return null;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (System.Reflection.ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                var found = types.FirstOrDefault(t => t.Name == "VRCFuryComponent" && typeof(Component).IsAssignableFrom(t));
                if (found != null) return found;
            }
            return null;
        });

        internal static bool PackageInstalled => RivalState.Packages.Contains("com.vrcfury.vrcfury");

        // Whether VRCFury's own pre-upload hook (-10000) will build this avatar in this run. Switched off for Play Mode or uploading it returns
        // early: the authored animation is then final and the full pipeline may run. Unknown answers fail closed (assume it builds). Asked only of an
        // avatar with VRCFury's components, so the package, which can go by another name, is not checked.
        internal static bool WillBuildThisRun()
        {
            try
            {
                bool playing = Application.isPlaying;
                // The Analyzer's hidden build stands for an upload.
                bool uploading = !playing && (Analyzer.AvatarAnalyzer.Building || (Setting("VF.Hooks.IsActuallyUploadingHook") ?? false));
                bool playModeOn = Setting("VF.Menu.PlayModeMenuItem") ?? true;
                bool useInUpload = Setting("VF.Menu.UseInUploadMenuItem") ?? true;
                return ShouldBuild(playing, uploading, playModeOn, useInUpload);
            }
            catch (Exception) { return true; }
        }

        // Its menu's "use in upload" switch is off (back on when the editor restarts).
        internal static bool OffForUploads => Setting("VF.Menu.UseInUploadMenuItem") == false;

        // Mirrors VRCFury's own decision: Play Mode and upload each follow their own switch; Build & Test (not uploading) always builds.
        internal static bool ShouldBuild(bool playing, bool uploading, bool playModeOn, bool useInUploadOn) =>
            playing ? playModeOn : !uploading || useInUploadOn;

        private static bool? Setting(string typeName)
        {
            Type type = null;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                type = assembly.GetType(typeName, false);
                if (type != null) break;
            }
            var get = type?.GetMethod("Get", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (get == null || get.ReturnType != typeof(bool)) return null;
            return (bool)get.Invoke(null, null);
        }

        internal static bool IsDebugInfo(Type type) => type.FullName == "VF.Model.VRCFuryDebugInfo";
        internal static bool IsComponent(Type type) => type.Name.Contains("VRCFury") || (type.Namespace ?? "").StartsWith("VF.", StringComparison.Ordinal);
        internal static bool IsTempCopy(string assetPath) => assetPath.StartsWith("Packages/com.vrcfury.temp/", StringComparison.Ordinal);

        // Whether VRCFury changes Write Defaults, so that a state now off can end up on. Its Fix Write Defaults component turns all on (ForceOn),
        // leaves them (Disabled), or picks one value for all (Auto) or off (ForceOff): where none is mixed, those two leave an off state off. Without
        // the component it asks, only where they are mixed. Its MMD Compatibility component turns all on regardless (FixWriteDefaultsService).
        internal static bool EvensOutWriteDefaults(GameObject avatar, bool mixed)
        {
            bool? evened = null;
            foreach (var component in avatar.GetComponentsInChildren<Component>(true).Where(c => c && c.GetType().FullName == "VF.Model.VRCFury"))
                using (var serialized = new UnityEditor.SerializedObject(component))
                {
                    string feature = serialized.FindProperty("content")?.managedReferenceFullTypename ?? "";
                    if (feature.EndsWith(".MmdCompatibility", StringComparison.Ordinal)) return true;
                    if (evened.HasValue || !feature.EndsWith(".FixWriteDefaults", StringComparison.Ordinal)) continue;
                    var mode = serialized.FindProperty("content.mode");
                    string name = mode == null || mode.enumValueIndex < 0 ? "" : mode.enumNames[mode.enumValueIndex];
                    evened = name == "ForceOn" || mixed && name != "Disabled";
                }
            return evened ?? mixed;
        }

        internal static bool Built(GameObject avatar) => avatar &&
            avatar.GetComponents<Component>().Any(c => c && c.GetType().Name == "VRCFuryTest");

        // Found by the base class VRCFury's builder tests with (a VF. namespace rename alone cannot fool this); the namespace check is a second
        // catcher. Package installed but no base type: a rename this deep would also move its built marker, so fail closed.
        internal static bool Present(GameObject avatar)
        {
            if (!avatar) return false;
            bool package = PackageInstalled;
            Type baseType = furyBase.Value;
            if (package && baseType == null) return true; // cannot see VRCFury's own gate: fail closed
            return avatar.GetComponentsInChildren<Component>(true).Any(c => c &&
                ((baseType != null && baseType.IsInstanceOfType(c)) ||
                 (c.GetType().Namespace ?? "").StartsWith("VF.", StringComparison.Ordinal)) &&
                c.GetType().Name != "VRCFuryDebugInfo");
        }
    }
}
