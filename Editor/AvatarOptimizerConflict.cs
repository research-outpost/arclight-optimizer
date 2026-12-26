using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.localization;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Arclight does not run alongside Avatar Optimizer (AAO). NDMF cannot declare plugins incompatible, so any AAO component on the avatar gives a
    // blocking build error and no Arclight pass runs. The package alone is fine: AAO only processes avatars with its components.
    internal static class AvatarOptimizerConflict
    {
        private const string Key = "arclight.aao-conflict";

        private static readonly Dictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Key] = "Arclight Optimizer cannot run with Avatar Optimizer",
            [Key + ":description"] = "This avatar has Avatar Optimizer's {0} component on {1}. Arclight Optimizer doesn't work alongside Avatar Optimizer, so none of its optimizations ran.",
            [Key + ":hint"] = "Remove Avatar Optimizer's components from this avatar, or disable or remove the Arclight Optimizer component. To remove parts of a mesh, as Avatar Optimizer's Remove Mesh components did, use Modular Avatar's Mesh Cutter.",
        };

        private static readonly Localizer Localizer = new Localizer("en-US", () =>
            new List<(string, Func<string, string>)> { ("en-US", key => English.TryGetValue(key, out var value) ? value : null) });

        internal static Component Find(GameObject root) => root.GetComponentsInChildren<Component>(true)
            .FirstOrDefault(c => c && (c.GetType().Namespace ?? "").StartsWith("Anatawa12.AvatarOptimizer", StringComparison.Ordinal));

        internal static bool Report(GameObject root)
        {
            var component = Find(root);
            if (!component) return false;
            ErrorReport.ReportError(Localizer, ErrorSeverity.Error, Key, component.GetType().Name, component.gameObject.name, component);
            Debug.LogError("Arclight Optimizer: " + string.Format(English[Key + ":description"], component.GetType().Name, component.gameObject.name) + " (" + root.name + ")");
            return true;
        }
    }
}
