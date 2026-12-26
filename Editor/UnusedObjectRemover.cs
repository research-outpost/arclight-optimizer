using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Animations;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Mark and sweep: removes objects and components that can never have a visible, audible or behavioural effect.
    // - Roots: every component of a type this pass does not understand (most VRChat SDK components, scripts, anything unknown), wherever it is; and
    //   understood ones that can run: their object can ever be active (it and every ancestor is, or its activation is animated) and renderers, lights
    //   and audio are enabled or have it animated. A renderer also needs a mesh (or a mesh swap).
    // - Kept for something kept: every object it references (bones, root bones, probe anchors, PhysBone colliders, constraint sources, descriptor
    //   fields...), its GameObject and parents, humanoid bones of an Animator, the MeshFilter of a MeshRenderer, required components.
    // - Understood: Transform, MeshFilter, MeshRenderer, SkinnedMeshRenderer, ParticleSystem(+Renderer), TrailRenderer, LineRenderer, Light,
    //   AudioSource, Cloth, Unity constraints (kept with their transform), colliders, rigidbodies, joints, cameras, Animators and the SDK
    //   components in UnderstoodVrc. An AudioSource with Play On Awake off (and not animated) that no VRC Animator Play Audio behaviour names can never be heard.
    // Swept: GameObjects with nothing kept below them, and understood components not kept. Animation of a swept object is left as is: it showed
    // nothing, and Unity ignores missing paths. Of several objects sharing a path Unity animates only the first, so that one stays: else the next
    // would take over the animation. Nothing is removed when the animation cannot be read.
    internal sealed class UnusedObjectRemover : Pass
    {
        internal sealed class Result { public int GameObjects, Components; public readonly List<string> Names = new List<string>(); }

        internal Action<Edit, Result> Tell;
        // why: the words after what was removed.
        internal UnusedObjectRemover(string why = null) => Tell = (edit, done) => edit.Say("Removed " + OptimizationLog.Plural(done.GameObjects, "object") + " and " +
            OptimizationLog.Plural(done.Components, "component") + " " + why + ": " + OptimizationLog.FirstNames(done.Names, 20) + ".");

        private static readonly Type[] Understood =
        {
            typeof(Transform), typeof(MeshFilter), typeof(MeshRenderer), typeof(SkinnedMeshRenderer), typeof(ParticleSystem),
            typeof(ParticleSystemRenderer), typeof(TrailRenderer), typeof(LineRenderer), typeof(Light), typeof(AudioSource), typeof(Cloth)
        };

        // Understood by type name (no SDK reference): each acts only while its object is active and it is enabled; a PhysBone collider only through
        // the PhysBones that list it, unless it has Global Collision.
        private static readonly HashSet<string> UnderstoodVrc = new HashSet<string>(StringComparer.Ordinal)
        {
            "VRCPhysBone", "VRCPhysBoneCollider", "VRCContactReceiver", "VRCContactSender", "VRCParentConstraint",
            "VRCPositionConstraint", "VRCRotationConstraint", "VRCScaleConstraint", "VRCAimConstraint", "VRCLookAtConstraint",
            // Shapes how its AudioSource is heard; without that source it does nothing (it requires one, so they go together).
            "VRCSpatialAudioSource",
        };

        // Act only while their object is active (and, where they have it, enabled).
        private static bool IsUnderstood(Component component) =>
            component is IConstraint || Understood.Any(t => t == component.GetType()) || UnderstoodVrc.Contains(component.GetType().Name) ||
            component is Collider || component is Rigidbody || component is Joint || component is Camera || component is Animator;

        internal override void Run(Edit edit)
        {
            var result = new Result();
            var analysis = edit.Avatar;
            var root = analysis.Root;
            var components = root.GetComponentsInChildren<Component>(true).Where(c => c).ToArray();
            var physBones = analysis.PhysBones;
            var kept = new HashSet<Component>();
            var pending = new Stack<Component>();
            void Keep(Component component)
            {
                if (component && kept.Add(component)) pending.Push(component);
            }
            void KeepObject(Object value)
            {
                if (value is Component c) Keep(c);
                else if (value is GameObject g) Keep(g.transform);
            }

            foreach (var component in components)
            {
                // VRCFury's debug info is an editor-only note (stripped before upload) nothing reads in game: keeps nothing alive.
                if (RivalState.IsEditorNote(component.GetType()) && !Exclusions.Excluded(component)) continue;
                if (!IsUnderstood(component) || CanRun(component, analysis) || Exclusions.Excluded(component) ||
                    PhysBones.Is(component) && physBones.NeedsExcludedWrite(component)) Keep(component);
            }
            Keep(root.transform);
            // An object-reference key can hand an object to a component later (an AimConstraint's world-up object, say).
            foreach (var value in analysis.AnimatedObjectValues)
                if (((value as Component)?.transform ?? (value as GameObject)?.transform) is Transform held && held.IsChildOf(root.transform)) KeepObject(value);
            foreach (var first in analysis.FirstNamesakes()) Keep(first);

            while (pending.Count > 0)
            {
                var component = pending.Pop();
                Keep(component.transform);
                if (component is Transform transform && transform.parent && transform != root.transform) Keep(transform.parent);
                if (component is Transform keptTransform && analysis.CanBeActive(keptTransform.gameObject))
                    foreach (var constraint in keptTransform.GetComponents<Component>().Where(c => c is IConstraint))
                        if (((Behaviour)constraint).enabled || analysis.IsAnimated(constraint, p => p == "m_Enabled")) Keep(constraint);
                foreach (var value in analysis.ReferencesFrom(component)) KeepObject(value);
                // A PhysBone simulates every transform below its root; end bones shape how those above swing. So the whole chain stays.
                if (PhysBones.Is(component))
                    foreach (var chain in physBones.Chain(component)) Keep(chain);
                if (component is MeshRenderer) Keep(component.GetComponent<MeshFilter>());
                if (component is ParticleSystem) Keep(component.GetComponent<ParticleSystemRenderer>());
                if (component is ParticleSystemRenderer) Keep(component.GetComponent<ParticleSystem>());
                if (component is Animator animator)
                    foreach (var bone in AvatarAnalysis.HumanBones(animator)) Keep(bone);
                foreach (var required in RequiredBy(component)) Keep(required);
            }

            // Topmost GameObjects with nothing kept below, then unkept understood components.
            var keptTransforms = new HashSet<Transform>(kept.OfType<Transform>());
            foreach (var transform in root.GetComponentsInChildren<Transform>(true))
            {
                if (transform == root.transform || keptTransforms.Contains(transform)) continue;
                if (transform.parent && !keptTransforms.Contains(transform.parent)) continue; // An ancestor goes instead.
                result.GameObjects++;
                result.Names.Add(transform.name);
                foreach (var physBone in transform.GetComponentsInChildren<Component>(true).Where(PhysBones.Is))
                    physBones.KeepIgnoredByOthers(physBone, edit);
                edit.Remove(transform.gameObject);
            }
            var gone = new HashSet<Component>();
            foreach (var component in components)
            {
                // Root components stay: VRChat reads the root's Animator (its rig) even when disabled.
                if (gone.Contains(component) || !keptTransforms.Contains(component.transform) || kept.Contains(component) || component is Transform || !IsUnderstood(component) || component.transform == root.transform) continue;
                // Dependents first (a ParticleSystemRenderer before its ParticleSystem).
                foreach (var dependent in component.GetComponents<Component>().Where(c => c && c != component && !kept.Contains(c) && !gone.Contains(c) && Requires(c, component)))
                { edit.Remove(dependent); gone.Add(dependent); }
                result.Names.Add(component.name + " (" + component.GetType().Name + ")");
                if (PhysBones.Is(component)) physBones.KeepIgnoredByOthers(component, edit);
                edit.Remove(component);
                gone.Add(component);
            }
            result.Components = gone.Count;
            if (result.GameObjects + result.Components > 0) Tell(edit, result);
        }

        private static bool CanRun(Component component, AvatarAnalysis analysis)
        {
            if (component is Transform) return false; // Kept only when something needs it.
            if (component is MeshFilter) return false; // Only through its renderer.
            if (component is ParticleSystemRenderer) return false; // With its system.
            if (component is IConstraint) return false; // Kept with its transform below.
            // The avatar's own Animator plays what VRChat gives it, whatever its controller and checkbox say: it keeps its human bones.
            if (component is Animator && component.gameObject == analysis.Root) return true;
            if (!analysis.CanBeActive(component.gameObject)) return false;
            // Kept through the PhysBones that use it. With Global Collision it can also push PhysBones that never list it (other players' included).
            if (component.GetType().Name == "VRCPhysBoneCollider")
                return GlobalCollision(component, analysis) && (((Behaviour)component).enabled || analysis.IsAnimated(component, p => p == "m_Enabled"));
            // Acts through its AudioSource only.
            if (component.GetType().Name == "VRCSpatialAudioSource") return component.GetComponent<AudioSource>() is AudioSource source && source && CanRun(source, analysis);
            if (component is Renderer renderer)
            {
                if (!renderer.enabled && !analysis.IsAnimated(renderer, p => p == "m_Enabled")) return false;
                // Even without a mesh it can keep an Animator above it running: that stops while none of its renderers is in view.
                if (SkinnedMeshMerger.CulledAnimators(renderer, analysis.Root.transform) != "") return true;
                if (renderer is SkinnedMeshRenderer skinned) return skinned.sharedMesh || analysis.IsAnimated(skinned, p => p == "m_Mesh");
                if (renderer is MeshRenderer)
                {
                    var filter = renderer.GetComponent<MeshFilter>();
                    return filter && (filter.sharedMesh || analysis.IsAnimated(filter, p => p == "m_Mesh"));
                }
                return true;
            }
            // With Play On Awake off, showing or enabling the source does not start it; only a VRC Animator Play Audio behaviour naming it can.
            if (component is AudioSource audio && !audio.playOnAwake && !analysis.IsAnimated(audio, p => p == "m_PlayOnAwake") && !analysis.CanStartAudio(audio))
                return false;
            // No clip, muted or volume 0, and no animation or Play Audio behaviour to change that: always silent.
            if (component is AudioSource silent && (!silent.clip || silent.mute || silent.volume == 0) && !analysis.IsAnimated(silent) && !analysis.CanStartAudio(silent))
                return false;
            // Without a controller an Animator plays nothing and writes no pose. Outfit roots merged into the avatar keep one, and its humanoid map
            // then pins and "moves" the whole outfit armature. Goes unless an animation could give it a controller or switch it.
            if (component is Animator idle && !idle.runtimeAnimatorController && !analysis.IsAnimated(idle)) return false;
            // Contacts meet only on a shared tag: a sender with none matches no receiver, here or on anyone else.
            if (component.GetType().Name == "VRCContactSender" && NoTags(component, analysis)) return false;
            if (component is Behaviour behaviour) return behaviour.enabled || analysis.IsAnimated(behaviour, p => p == "m_Enabled");
            if (component is Cloth cloth) return cloth.enabled || analysis.IsAnimated(cloth, p => p == "m_Enabled");
            if (component is Collider collider) return collider.enabled || analysis.IsAnimated(collider, p => p == "m_Enabled");
            return true; // ParticleSystem: plays whenever its object is active.
        }

        private static bool NoTags(Component contact, AvatarAnalysis analysis)
        {
            if (analysis.IsAnimated(contact)) return false;
            using (var serialized = new UnityEditor.SerializedObject(contact))
            {
                var tags = serialized.FindProperty("collisionTags");
                if (tags == null || !tags.isArray) return false;
                for (int i = 0; i < tags.arraySize; i++) if (!string.IsNullOrEmpty(tags.GetArrayElementAtIndex(i).stringValue)) return false;
                return true;
            }
        }

        internal static bool GlobalCollision(Component collider, AvatarAnalysis analysis)
        {
            if (analysis.IsAnimated(collider, p => p.StartsWith("globalCollision", StringComparison.Ordinal))) return true;
            using (var serialized = new UnityEditor.SerializedObject(collider))
            {
                var global = serialized.FindProperty("globalCollision");
                return global != null && (global.propertyType == UnityEditor.SerializedPropertyType.Boolean ? global.boolValue : global.intValue != 0);
            }
        }

        private static IEnumerable<Component> RequiredBy(Component component) =>
            component.GetComponents<Component>().Where(other => other && other != component && Requires(component, other));

        // The component here that requires this one (RequireComponent), or null. Unity then refuses to remove this one: a merged or converted
        // renderer would stay and be drawn twice.
        internal static Component NeededBy(Component component) =>
            component.GetComponents<Component>().FirstOrDefault(other => other && other != component && Requires(other, component));

        private static bool Requires(Component component, Component other) =>
            component.GetType().GetCustomAttributes(typeof(RequireComponent), true).Cast<RequireComponent>()
                .Any(r => new[] { r.m_Type0, r.m_Type1, r.m_Type2 }.Any(t => t != null && t.IsInstanceOfType(other)));
    }
}
