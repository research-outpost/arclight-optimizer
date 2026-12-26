using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // One open of the controllers for all animator passes: committing them takes longer than the passes.
    internal static class AnimatorCleanup
    {
        internal static Pass Step(BuildContext ctx) => new Direct("ParameterDrivers", e =>
        {
            int deadDrivers = 0;
            AnimatorLayerMerger.Result layers = null;
            PhysicsCleaner.Result physics = null;
            ParameterCleaner.Result parameters = null;
            var avatar = e.Avatar;
            var root = avatar.Root;
            ControllerCommit.Around(ctx, open =>
            {
                // Before folding: a toggle layer with only a dead driver can then fold.
                deadDrivers = ParameterCleaner.RemoveDeadDrivers(root, open.Controllers.Values, avatar, e.Settings.KeepOscParameters);
                BuildTimings.Step(nameof(AnimatorLayerMerger));
                layers = AnimatorLayerMerger.Run(ControllerCommit.PlayedInGame(root, open.Controllers.ToList()).Select(p => (p.Owner, p.Controller)), AnimatorLayerMerger.WholeValues(root), removeInert: true,
                    playables: open.Controllers.Where(c => c.Value != null && c.Key is Enum).GroupBy(c => c.Value).ToDictionary(g => g.Key, g => g.First().Key.ToString()),
                    unwritten: AnimatorLayerMerger.Unwritten(root), keepMmdLayers: e.Settings.KeepMmdShapes, root: root);
                BuildTimings.Step(nameof(PhysicsCleaner));
                physics = PhysicsCleaner.Run(avatar, e.Settings.KeepOscParameters ? null : ParameterCleaner.Readers(root, open.Controllers.Values, avatar));
                BuildTimings.Step(nameof(ParameterCleaner));
                parameters = ParameterCleaner.Run(root, open.Controllers.Values, avatar);
            });
            if (physics.Receivers + physics.Colliders + physics.NotAnimated + physics.MergedColliders > 0)
                e.Say(string.Join(" ", new[]
                {
                    physics.Receivers > 0 ? "Removed " + OptimizationLog.Plural(physics.Receivers, "contact receiver") + " with no parameter." : null,
                    physics.MergedColliders > 0 ? "Merged " + OptimizationLog.Plural(physics.MergedColliders, "duplicate PhysBone collider") + "." : null,
                    physics.Colliders > 0 ? "Removed " + OptimizationLog.Plural(physics.Colliders, "collider entry that does nothing", "collider entries that do nothing") + "." : null,
                    physics.NotAnimated > 0 ? "Turned off Is Animated on " + OptimizationLog.Plural(physics.NotAnimated, "PhysBone") + " nothing else moves." : null,
                }.Where(part => part != null)));
            if (physics.Unread + physics.Parameters > 0)
                e.Say("Removed " + string.Join(" and ", new[] { (physics.Unread, "contact receiver"), (physics.Parameters, "PhysBone parameter") }.Where(p => p.Item1 > 0).Select(p => OptimizationLog.Plural(p.Item1, p.Item2))) +
                    " that nothing on the avatar uses. If an app reads them over OSC, turn on Keep Parameters for OSC Apps.");
            e.WhyNot("animator layer not merged", "animator layers not merged", layers.WhyNot);
            if (layers.Inert > 0)
                e.Say("Removed or emptied " + OptimizationLog.Plural(layers.Inert, "animator layer") + " that can change nothing (weight 0 with nothing shared, or animating only objects the avatar does not have).");
            if (layers.FrozenTime > 0)
                e.Say("Set " + OptimizationLog.Plural(layers.FrozenTime, "animator state that never moves", "animator states that never move") + " past the first frame to that frame.");
            if (layers.Merged > 0)
                e.Say((layers.Toggles > 0 ? "Converted " + OptimizationLog.Plural(layers.Toggles, "toggle state machine") + " to blend trees that switch in the same frame. " : "") +
                    "Merged " + OptimizationLog.Plural(layers.Merged + layers.Hosts, "animator layer") + " into " + (layers.Hosts == 1 ? "one" : layers.Hosts.ToString()) +
                    (layers.Removed == layers.Merged ? "" : layers.Removed > 0 ? "; left " + (layers.Merged - layers.Removed) + " empty (a Layer Control refers to them by number)" : " (left empty: a Layer Control refers to them by number)") + "." +
                    (layers.MergedClips > 0 ? " Merged " + OptimizationLog.Plural(layers.MergedClips, "single-clip layer") + " into " + (layers.HostClips == 1 ? "one clip." : layers.HostClips + " clips.") : ""));
            if (deadDrivers > 0) e.Say("Removed " + OptimizationLog.Plural(deadDrivers, "parameter driver write") + " into parameters nothing reads (not expression or built-in parameters).");
            if (parameters.Names.Count > 0)
                e.Say("Removed " + OptimizationLog.Plural(parameters.Names.Count, "animator parameter") + " that nothing reads: " + OptimizationLog.FirstNames(parameters.Names, 20) + ".");
            if (parameters.IdleBuiltIns > 0)
                e.Say("Removed " + OptimizationLog.Plural(parameters.IdleBuiltIns, "declaration") + " of VRChat's own parameters from animators that do not read them.");
            e.Saved(OptimizationLog.AnimatorCategory, 0,
                OptimizationLog.Count(layers.Merged, "layer folded", "layers folded") + OptimizationLog.Count(layers.Inert, "inert layer removed or emptied", "inert layers removed or emptied") +
                OptimizationLog.Count(parameters.Names.Count, "unread parameter removed", "unread parameters removed") + OptimizationLog.Count(deadDrivers, "dead driver write removed", "dead driver writes removed"));
            return layers.Inert + layers.FrozenTime + layers.Merged + physics.Receivers + physics.Unread + physics.Parameters + physics.Colliders + physics.NotAnimated + physics.MergedColliders + deadDrivers + parameters.Names.Count + parameters.IdleBuiltIns > 0;
        });
    }
}
