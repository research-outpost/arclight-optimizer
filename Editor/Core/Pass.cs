using System;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Preconditions of a pass, checked by the stage, not the pass.
    [Flags]
    internal enum Needs
    {
        Nothing = 0,
        Animation = 1,   // Every clip and reference could be read, and no tool will still add some (AvatarAnalysis.Complete).
        FinalMeshes = 2, // No other optimizer rewrites the meshes after this stage.
    }

    // One rule that makes the avatar smaller or lighter; each header says why nobody can tell. Keeps no state between runs: reads edit.Avatar and
    // asks the edit for changes, none of which happens before Run has returned.
    internal abstract class Pass
    {
        // Shown in the report's timings. A pass listed twice under one name only runs again when something changed since the first.
        internal virtual string Name => GetType().Name;
        internal virtual Needs Needs => Needs.Animation;
        internal virtual bool On(Settings settings) => settings.Meshes;
        internal abstract void Run(Edit edit);
    }

    // Changes the avatar itself, at once: the SDK's constraint converter, edits of the animator graph (which NDMF cannot give back), and passes not
    // converted yet. Cannot be undone, so when it throws the stage's list ends there.
    internal sealed class Direct : Pass
    {
        private readonly Func<Edit, bool> change;
        private readonly Func<Settings, bool> on;

        // change returns whether it changed the avatar. What it asks the edit for is carried out after it.
        internal Direct(string name, Func<Edit, bool> change, Needs needs = Needs.Animation, Func<Settings, bool> on = null)
        {
            Name = name; Needs = needs;
            this.change = change; this.on = on;
        }

        internal override string Name { get; }
        internal override Needs Needs { get; }
        internal override bool On(Settings settings) => on == null ? base.On(settings) : on(settings);
        internal override void Run(Edit edit) => edit.ChangedDirectly = change(edit);
    }
}
