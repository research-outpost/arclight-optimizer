using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // A place in the build where a list of passes runs, and all that differs between the places: among NDMF's passes (TextureOptimizerPlugin), or
    // after the other optimizers, with the assets already saved (VRChat/PostOptimizerMerge). Each pass gets an avatar that is as it was or completely
    // changed, and a model of exactly that avatar.
    internal sealed class Stage
    {
        private readonly Func<AvatarAnalysis> read;
        private AvatarAnalysis avatar;
        private int changes; // How often the avatar changed.
        private readonly Dictionary<string, int> ran = new Dictionary<string, int>(); // The value of changes when a pass last started.

        internal Stage(Settings settings, Func<AvatarAnalysis> read) { Settings = settings; this.read = read; }

        internal readonly Settings Settings;
        internal bool MeshesFinal;                                     // No other optimizer rewrites the meshes after this stage.
        internal AnimationRewriter Clips = AnimationRewriter.For(Enumerable.Empty<(Transform, AnimationClip)>());
        internal Func<Mesh, bool> MayReplace = mesh => true;           // Whether a copy may take this mesh's place at all.
        internal Action<Object, Object> Keep = ReplacementRegistry.Register; // Records, or saves, what takes an object's place.
        internal Action<Pass, Edit> Finished = (pass, edit) => { };    // Its lines, reasons and savings are final.
        internal Action<Pass, Exception> Failed = (pass, e) => { };      // The list ended there.
        internal Action<Exception> Log = Debug.LogException;
        internal Action<string> Reached = point => { };                // Fault tests throw here; nothing else sets it.

        // The avatar as it is now: read whole on first use and again after every change.
        internal AvatarAnalysis Avatar => avatar ?? (avatar = read());

        internal void Run(IEnumerable<Pass> passes)
        {
            Changed(); // Whatever ran since the last list may have changed the avatar too.
            foreach (var pass in passes)
            {
                if (!pass.On(Settings) || ran.TryGetValue(pass.Name, out int then) && then == changes) continue;
                BuildTimings.Step(pass.Name); // First: the avatar may be read for the next line.
                if ((pass.Needs & Needs.FinalMeshes) != 0 && !MeshesFinal || (pass.Needs & Needs.Animation) != 0 && !Avatar.Complete) continue;
                ran[pass.Name] = changes;
                var edit = new Edit(this);
                try
                {
                    pass.Run(edit);
                    if (edit.CarryOut()) Changed();
                }
                catch (Exception e)
                {
                    Log(e);
                    Changed(); // Most likely nothing did, but a Direct, an animator commit or a removal cannot be taken back.
                    Failed(pass, e);
                    return;
                }
                edit.Conclude();
                Finished(pass, edit);
            }
        }

        private void Changed() { changes++; avatar = null; }
    }
}
