using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Without Modular Avatar, d4rkAvatarOptimizer's upload hook and NDMF's Optimizing hook (where this tool runs) share callbackOrder -1025. The SDK
    // sorts with a stable OrderBy(callbackOrder), so type discovery order decides and d4rk can run first; this tool then retains the materials d4rk
    // rebuilt with its generated shaders. With Modular Avatar, d4rk moves to -15, after NDMF; moving NDMF's hook ahead in the SDK's list gives the
    // same order without it. Reflection only: neither package is required; if the SDK list changes shape, the scan warns when d4rk has already run.
    internal static class D4rkOrdering
    {
        private const string D4rkHook = "d4rkpl4y3r.AvatarOptimizer.AvatarBuildHook";
        private const string NdmfOptimizeHook = "nadena.dev.ndmf.VRChat.BuildFrameworkOptimizeHook";

        [InitializeOnLoadMethod]
        private static void Schedule()
        {
            // At load: a build can start before the first delayCall (first build of a session, batch mode). Again on the next editor tick, for
            // callbacks registered later.
            EnsureNdmfFirst();
            EditorApplication.delayCall += () => EnsureNdmfFirst();
        }

        // Null: the SDK or its private list is not found.
        internal static IList PreprocessCallbacks() => AppDomain.CurrentDomain.GetAssemblies()
            .Select(assembly => assembly.GetType("VRC.SDKBase.Editor.BuildPipeline.VRCBuildPipelineCallbacks"))
            .FirstOrDefault(type => type != null)
            ?.GetField("_preprocessAvatarCallbacks", BindingFlags.Static | BindingFlags.NonPublic)
            ?.GetValue(null) as IList;

        // True: NDMF's Optimizing hook runs before d4rk's; false: cannot be arranged; null: d4rk's hook is not registered.
        internal static bool? EnsureNdmfFirst()
        {
            var callbacks = PreprocessCallbacks();
            if (callbacks == null) return D4rkType() == null ? (bool?)null : false;
            var d4rk = callbacks.Cast<object>().FirstOrDefault(c => c?.GetType().FullName == D4rkHook);
            if (d4rk == null) return null;
            var ndmf = callbacks.Cast<object>().FirstOrDefault(c => c?.GetType().FullName == NdmfOptimizeHook);
            if (!(ndmf is UnityEditor.Build.IOrderedCallback ndmfOrder) || !(d4rk is UnityEditor.Build.IOrderedCallback d4rkOrder))
                return false;
            if (ndmfOrder.callbackOrder != d4rkOrder.callbackOrder) return ndmfOrder.callbackOrder < d4rkOrder.callbackOrder;
            int ndmfIndex = callbacks.IndexOf(ndmf), d4rkIndex = callbacks.IndexOf(d4rk);
            if (ndmfIndex > d4rkIndex)
            {
                callbacks.RemoveAt(ndmfIndex);
                callbacks.Insert(d4rkIndex, ndmf);
            }
            return true;
        }

        internal const string RanBefore = "d4rkAvatarOptimizer ran before this tool, so materials it rebuilt keep their original textures. Installing Modular Avatar moves d4rk after NDMF.";

        // d4rk writes rebuilt materials into <its package or Assets/d4rkAvatarOptimizer>/TrashBin/; any on the avatar at scan time means it ran
        // before this tool. Matched by path, as d4rk's own GetTrashBinLocation can create a folder.
        internal static string RanBeforeWarning(IEnumerable<Renderer> renderers)
        {
            if (D4rkType() == null) return null;
            bool ran = renderers.SelectMany(renderer => renderer.sharedMaterials).Any(material => IsD4rkOutput(material));
            return ran ? RanBefore : null;
        }

        internal static bool IsD4rkOutput(UnityEngine.Object asset) => IsD4rkOutputPath(asset ? AssetDatabase.GetAssetPath(asset) : "");

        internal static bool IsD4rkOutputPath(string path) =>
            TrashBin != null && !string.IsNullOrEmpty(path) && path.StartsWith(TrashBin, StringComparison.Ordinal);

        // Same result as d4rkAvatarOptimizer.GetTrashBinLocation (an embedded package's folder, the package folder under Assets, else
        // Assets/d4rkAvatarOptimizer), not called because it creates that last folder. Null without d4rk.
        internal static string TrashBin => trashBin.Value;
        private static readonly Lazy<string> trashBin = new Lazy<string>(() =>
        {
            var assembly = D4rkType()?.Assembly;
            if (assembly == null) return null;
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(assembly);
            if (package?.source == UnityEditor.PackageManager.PackageSource.Embedded && !string.IsNullOrEmpty(package.assetPath)) return package.assetPath + "/TrashBin/";
            const string inPackage = "/Editor/d4rkpl4y3r.d4rkavataroptimizer.Editor.asmdef";
            string asmdef = UnityEditor.Compilation.CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(assembly.GetName().FullName) ?? "";
            if (asmdef.StartsWith("Assets", StringComparison.Ordinal) && asmdef.EndsWith(inPackage, StringComparison.Ordinal))
                return asmdef.Substring(0, asmdef.Length - inPackage.Length) + "/TrashBin/";
            return "Assets/d4rkAvatarOptimizer/TrashBin/";
        });

        // As a package or a folder under Assets.
        private static bool Installed => D4rkType() != null || RivalState.Packages.Contains("d4rkpl4y3r.d4rkavataroptimizer") ||
            AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == "d4rkpl4y3r.d4rkavataroptimizer.Editor");

        // Installed, but its component or that component's exclusion list has an unknown name: it may run, and what the user told it to leave alone
        // cannot be read.
        internal static bool Unrecognised(GameObject root) => Installed &&
            (Active(root) is var optimizers && optimizers.Count == 0 ? D4rkType() == null : optimizers.Any(c => c.GetType().GetField("ExcludeTransforms") == null));

        // d4rk Fighting Actions adds its parameters at the SDK stage, after NDMF, through a component in the global namespace. Matched by type name
        // so a namespace rename alone cannot hide it (fail closed).
        internal static bool ReadsParameters(Type type)
        {
            string full = type.FullName ?? string.Empty;
            return full.IndexOf("d4rk", StringComparison.OrdinalIgnoreCase) >= 0 &&
                   type.Name.IndexOf("Action", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // Exclusions of d4rk's component. Each takes its children along unless its own switch says not to; d4rk before 4.6 has no such switch.
        internal static HashSet<Transform> Excluded(GameObject root)
        {
            var excluded = new HashSet<Transform>();
            foreach (var optimizer in root.GetComponentsInChildren<Component>(true).Where(c => c && c.GetType().Name == ComponentName))
            {
                var children = optimizer.GetType().GetField("ExcludeTransformChildren")?.GetValue(optimizer) as IList<bool>;
                int index = -1;
                foreach (var t in optimizer.GetType().GetField("ExcludeTransforms")?.GetValue(optimizer) as IEnumerable<Transform> ?? Enumerable.Empty<Transform>())
                {
                    index++;
                    if (!t) continue;
                    if (children == null || index >= children.Count || children[index]) excluded.UnionWith(t.GetComponentsInChildren<Transform>(true));
                    else excluded.Add(t);
                }
            }
            return excluded;
        }

        // Whether d4rkAvatarOptimizer will optimize this avatar on upload. Mirrors its AvatarBuildHook (4.7.x): a component on an active object with
        // Apply On Upload set runs, whatever its own enabled flag (includeInactive: false reads the object only); with none there, the global "Always
        // Optimize on Upload" makes d4rk add one at callback -15; in Play Mode "Optimize in Play Mode" decides. A component on an inactive object, or
        // with Apply On Upload unset, does nothing on upload; standing down for it would only lose savings. Unreadable answers "will run": that costs
        // bytes, the other changes what d4rk merges.
        internal static bool MayRun(GameObject root)
        {
            var optimizers = Active(root);
            if (optimizers.Count == 0 && D4rkType() == null) return Installed;
            // Two active components abort d4rk's build; answer as if it runs so nothing is skipped in vain.
            if (optimizers.Count > 1) return true;
            if (Application.isPlaying && !OptimizesInPlayMode()) return false;
            return optimizers.Count == 1 ? ApplyOnUpload(optimizers[0]) : GlobalOptimizeSetting();
        }

        private static List<Component> Active(GameObject root) =>
            root.GetComponentsInChildren<Component>(false).Where(c => c && c.GetType().Name == ComponentName).ToList();

        // d4rk's "Merge Same Dimension Textures", which counts only while different materials may merge (its property says so). No component, or an
        // unreadable one: "on".
        internal static bool MergesTextures(GameObject root)
        {
            if (!MayRun(root)) return false;
            try { if (Active(root).FirstOrDefault() is Component optimizer && optimizer.GetType().GetProperty("MergeSameDimensionTextures")?.GetValue(optimizer) is bool merges) return merges; }
            catch (Exception) { }
            return true;
        }

        // d4rk's own verdict; it keeps the parse for its run. Unreadable: "yes".
        internal static bool MergesTexturesOf(Shader shader)
        {
            try
            {
                var parsed = D4rkType()?.Assembly.GetType("d4rkpl4y3r.AvatarOptimizer.ShaderAnalyzer")?.GetMethod("Parse", new[] { typeof(Shader) })?.Invoke(null, new object[] { shader });
                if (parsed?.GetType().GetMethod("CanMergeTextures")?.Invoke(parsed, null) is bool can) return can;
            }
            catch (Exception) { }
            return true;
        }

        // d4rk's own switch (a public property forwarding to its settings). A renamed member or a throw answers "set": d4rk is assumed to run.
        private static bool ApplyOnUpload(Component optimizer)
        {
            try
            {
                var type = optimizer.GetType();
                if (type.GetProperty("ApplyOnUpload")?.GetValue(optimizer) is bool fromProperty) return fromProperty;
                if (type.GetField("ApplyOnUpload")?.GetValue(optimizer) is bool fromField) return fromField;
            }
            catch (Exception) { }
            return true;
        }

        // d4rk's Play Mode switch (static, on its settings type). Unreadable: "on", d4rk is assumed to run.
        internal static bool OptimizesInPlayMode()
        {
            try
            {
                if (SettingsType()?.GetProperty("DoOptimizeInPlayMode")?.GetValue(null) is bool value) return value;
            }
            catch (Exception) { }
            return true;
        }

        // d4rk's "Always Optimize on Upload", from its public property, which every version with the setting has: a renamed EditorPrefs key would
        // read as "off". Unreadable: "on", d4rk is assumed to run. d4rk 2 has no such setting and runs only for its component, which keeps its
        // settings loose: the class Settings in it came with d4rk 3.
        private static bool GlobalOptimizeSetting()
        {
            try
            {
                if (SettingsType()?.GetProperty("DoOptimizeWithDefaultSettingsWhenNoComponent")?.GetValue(null) is bool value) return value;
                if (D4rkType() is Type component && component.GetField("ExcludeTransforms") != null && component.GetNestedType("Settings") == null) return false;
            }
            catch (Exception) { }
            return true;
        }

        // No namespace before d4rk 4.1. Asked of d4rk's own assembly, as anyone could name a class this way.
        private static Type SettingsType()
        {
            var assembly = D4rkType()?.Assembly;
            return assembly?.GetType("d4rkpl4y3r.AvatarOptimizer.AvatarOptimizerSettings") ?? assembly?.GetType("AvatarOptimizerSettings");
        }

        // d4rk's component; a test puts a stand-in's name here.
        internal static string ComponentName = "d4rkAvatarOptimizer";
        private static (string Name, Type Type) found;
        private static Type D4rkType()
        {
            if (found.Name != ComponentName)
                found = (ComponentName, AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetType(ComponentName)).FirstOrDefault(type => type != null));
            return found.Type;
        }
    }
}
