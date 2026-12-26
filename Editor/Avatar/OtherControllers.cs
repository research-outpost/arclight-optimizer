using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Controllers held by neither an Animator nor the descriptor. VRChat plays a station's on whoever sits in it, replacing the Sitting layer, so its
    // paths start at the avatar and it shares the avatar's parameters. Other components are assumed to do the same. NDMF does not open these:
    // Arclight only reads them.
    internal static class OtherControllers
    {
        internal static List<RuntimeAnimatorController> Of(GameObject root)
        {
            var rivals = RivalState.Of(root);
            return root.GetComponentsInChildren<Component>(true)
                .Where(c => c is MonoBehaviour && c && !(Descriptor.Is(c) || rivals.Spent(c.GetType()) || AnimationSnapshot.IsStrippedBeforeUpload(c)))
                .SelectMany(c => References.In(c).Select(field => field.objectReferenceValue).OfType<RuntimeAnimatorController>()).Distinct().ToList();
        }

        // Whether this curve puts a controller into such a component. Nobody reads that one, so the avatar's animation is not all known.
        internal static bool Swaps(EditorCurveBinding curve, IEnumerable<Object> values) =>
            typeof(MonoBehaviour).IsAssignableFrom(curve.type) && values != null && values.Any(v => v is RuntimeAnimatorController);

        internal static bool Swaps(AnimationClip clip) => AnimationUtility.GetObjectReferenceCurveBindings(clip)
            .Any(b => Swaps(b, AnimationUtility.GetObjectReferenceCurve(clip, b)?.Select(k => k.value)));

        // Below any overrides: the one that has the layers.
        internal static AnimatorController Base(RuntimeAnimatorController controller)
        {
            for (int depth = 0; controller is AnimatorOverrideController over && depth < 16; depth++) controller = over.runtimeAnimatorController;
            return controller as AnimatorController;
        }

        internal static IEnumerable<StateMachineBehaviour> Behaviours(AnimatorController controller) => controller.layers
            .SelectMany(l => ControllerWalk.Machines(l.stateMachine).SelectMany(m => m.behaviours))
            .Concat(ControllerWalk.Motions(controller).SelectMany(m => m.Override ? controller.layers[m.Layer].GetOverrideBehaviours(m.State) : m.State.behaviours)).Where(b => b);

        // All declared parameters and every string in behaviours.
        internal static void Names(GameObject root, HashSet<string> into)
        {
            foreach (var controller in Of(root).Select(Base).Where(c => c))
            {
                into.UnionWith(controller.parameters.Select(p => p.name));
                foreach (var behaviour in Behaviours(controller)) ParameterCleaner.Strings(behaviour, into);
            }
        }
    }
}
