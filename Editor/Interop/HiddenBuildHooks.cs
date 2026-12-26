using System;
using System.Collections.Generic;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Upload hooks the Analyzer's and Proof's hidden build leaves out. A hidden copy shares materials and shaders with the project, so Poiyomi's
    // material lock and lilToon's shader rewrite would change the user's own files. VRCFury's builder is left out while its menu says not to build
    // uploads, as the upload does.
    internal static class HiddenBuildHooks
    {
        internal static IDisposable LeaveOut() => new Scope();

        private static bool Skipped(object hook) => hook != null && (hook.GetType().Name == "LockMaterialsOnUpload" || hook.GetType().Name == "VRChatModule" ||
            hook.GetType().FullName == "VF.Hooks.VrcPreuploadHook" && VrcfuryInterop.OffForUploads);

        private sealed class Scope : IDisposable
        {
            private readonly System.Collections.IList hooks = D4rkOrdering.PreprocessCallbacks();
            private readonly List<(int Index, object Hook)> removed = new List<(int, object)>();

            internal Scope()
            {
                for (int i = 0; hooks != null && i < hooks.Count; i++) if (Skipped(hooks[i])) removed.Add((i, hooks[i]));
                foreach (var (_, hook) in removed) hooks.Remove(hook);
            }

            // Lowest place first, so each lands where it stood.
            public void Dispose()
            {
                foreach (var (index, hook) in removed) hooks.Insert(Math.Min(index, hooks.Count), hook);
                removed.Clear();
            }
        }
    }
}
