using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Animations;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // One thing on an avatar that does more than being drawn: PhysBone, contact, constraint, sound, light, particle system... Its named facts are its
    // place and every setting, so one nobody thought of is compared too. Object names are no facts: a pass may rename, move and merge them.
    internal sealed class Part
    {
        private readonly string kind, place;
        private readonly SortedDictionary<string, object> facts = new SortedDictionary<string, object>(StringComparer.Ordinal); // Numbers, text or a Heard.

        private Part(string kind, Transform at, Transform root)
        {
            this.kind = kind;
            place = root.InverseTransformPoint(at.position).ToString("0.000");
        }

        public override string ToString() => kind + " at " + place;

        // Tolerance for numbers: positions pass through a chain of matrices, everything else is copied.
        private const float Near = 1e-4f;

        // In words; empty when they do the same.
        private List<string> DifferencesTo(Part other, double? sound)
        {
            var list = new List<string>();
            foreach (string name in facts.Keys.Union(other.facts.Keys))
            {
                facts.TryGetValue(name, out var a); other.facts.TryGetValue(name, out var b);
                if (a is Heard heard && b is Heard now) { if (heard.DifferenceTo(now, sound) is string off) list.Add(name + " " + off); }
                else if (a is float[] x && b is float[] y ? x.Length != y.Length || x.Where((v, i) => v != y[i] && !(Math.Abs(v - y[i]) <= Near)).Any() : !Equals(a, b)) list.Add(name + " " + Text(a) + " -> " + Text(b));
            }
            return list;
        }

        private static string Text(object value) => value is float[] numbers ? string.Join(",", numbers.Take(12).Select(n => n.ToString("0.####"))) + (numbers.Length > 12 ? ",..." : "") : value?.ToString() ?? "nothing";

        // What only one avatar runs, in words; null when both run the same.
        public static string Compare(List<Part> a, List<Part> b, double? sound)
        {
            var left = b.ToList();
            var lost = new List<Part>();
            foreach (var part in a)
            {
                int same = left.FindIndex(o => o.kind == part.kind && part.DifferencesTo(o, sound).Count == 0);
                if (same >= 0) left.RemoveAt(same); else lost.Add(part);
            }
            var lines = new List<string>();
            foreach (var part in lost)
            {
                var changed = left.Where(o => o.kind == part.kind).OrderBy(o => part.DifferencesTo(o, sound).Count).FirstOrDefault();
                left.Remove(changed);
                lines.Add(changed == null ? "lost " + part : part + " changed: " + string.Join("; ", part.DifferencesTo(changed, sound).Take(6)));
            }
            lines.AddRange(left.Select(p => "new " + p));
            return lines.Count == 0 ? null : string.Join("\n  ", lines);
        }

        // --- Finding them ---

        // Everything that runs now and matters. drawn: transforms that move something visible. controller: what plays on the avatar.
        public static List<Part> Of(GameObject avatar, HashSet<Transform> drawn, RuntimeAnimatorController controller)
        {
            var root = avatar.transform;
            var parts = new List<Part>();
            var matters = new HashSet<Transform>(drawn); // Grows with what the parts below hang on.
            Part Add(string kind, Transform at)
            {
                var part = new Part(kind, at, root);
                part.facts["place"] = Pose(at, root);
                parts.Add(part);
                matters.Add(at);
                return part;
            }

            var played = Played(root, controller);
            foreach (var source in avatar.GetComponentsInChildren<AudioSource>(false))
            {
                // Only a Play Audio behaviour naming it starts a source that does not play by itself.
                if (!source.enabled || !source.clip || source.mute || source.volume == 0 || !source.playOnAwake && !played.Contains(source)) continue;
                var part = Add("sound", source.transform);
                part.facts["place"] = Numbers(root.InverseTransformPoint(source.transform.position));
                part.facts["clip"] = Heard.Of(source.clip);
                part.Settings(source, root, name => name != "m_audioClip");
                if (source.GetComponent<VRCSpatialAudioSource>() is VRCSpatialAudioSource space && space && space.enabled) part.Settings(space, root, prefix: "spatial.");
            }
            foreach (var light in avatar.GetComponentsInChildren<Light>(false).Where(l => l.enabled)) Add("light", light.transform).Settings(light, root);
            foreach (var trail in avatar.GetComponentsInChildren<TrailRenderer>(false).Where(t => t.enabled && t.emitting)) Add("trail", trail.transform).Settings(trail, root, name => name.StartsWith("m_Parameters") || name == "m_Time");
            foreach (var system in avatar.GetComponentsInChildren<ParticleSystem>(false)) Particles(system, Add);
            foreach (var contact in avatar.GetComponentsInChildren<ContactBase>(false).Where(c => c.enabled))
            {
                // A receiver must have somewhere to put what it senses, a sender a tag to be known by.
                bool counts = contact is VRCContactReceiver receiver ? !string.IsNullOrWhiteSpace(receiver.parameter) || receiver.writeToMaterials : contact.collisionTags.Any(t => !string.IsNullOrEmpty(t));
                if (counts) Add(contact is VRCContactReceiver ? "contact receiver" : "contact sender", contact.GetRootTransform()).Settings(contact, root, name => name != "rootTransform" && name != "shaderTargetRenderers");
            }
            // Colliders that push others' PhysBones too. The rest shows on the PhysBones that list them.
            foreach (var collider in avatar.GetComponentsInChildren<VRCPhysBoneCollider>(false).Where(c => c.enabled && c.globalCollision != VRCPhysBoneBase.AdvancedBool.False)) Add("global collider", collider.GetRootTransform()).Settings(collider, root, ColliderSetting);
            foreach (var other in avatar.GetComponentsInChildren<Component>(false))
            {
                bool runs = other is Collider touch ? touch.enabled : other is Cloth cloth ? cloth.enabled : other is Rigidbody || other is Joint ||
                    (other is VRCHeadChop || other is VRC.SDK3.Avatars.Components.VRCStation) && ((Behaviour)other).enabled ||
                    other is VRCRaycast ray && ray.enabled && (ray.ResultTransform || !string.IsNullOrEmpty(ray.Parameter));
                if (runs) Add(other.GetType().Name, other.transform).Settings(other, root);
            }

            bool Matters(Transform moved) => matters.Any(m => m.IsChildOf(moved));
            // Whether a constraint or PhysBone moves something that matters; it is listed then.
            bool Constraint(Behaviour behaviour)
            {
                // VRChat turns Unity's constraints into its own on load, so that is what is compared.
                var constraint = behaviour as VRCConstraintBase;
                if (behaviour is IConstraint) constraint = Converted(behaviour);
                if (!constraint) return false;
                var moved = constraint.TargetTransform ? constraint.TargetTransform : constraint.transform;
                bool counts = constraint.IsActive && Matters(moved);
                if (counts)
                {
                    var part = Add(constraint.GetType().Name, moved);
                    part.Settings(constraint, root, name => name != "TargetTransform" && name != "Sources" && !name.EndsWith("ExecutionGroupIndex"));
                    var up = constraint is VRCAimConstraint aim ? aim.WorldUpTransform : (constraint as VRCLookAtConstraint)?.WorldUpTransform;
                    if (up) matters.Add(up);
                    for (int i = 0; i < constraint.Sources.Count; i++)
                        if (constraint.Sources[i].SourceTransform is Transform source && source && constraint.Sources[i].Weight != 0)
                        {
                            matters.Add(source);
                            part.facts["source " + i] = Pose(source, root).Append(constraint.Sources[i].Weight).Concat(Numbers(constraint.Sources[i].ParentPositionOffset)).Concat(Numbers(constraint.Sources[i].ParentRotationOffset)).ToArray();
                        }
                }
                if (constraint != behaviour) Object.DestroyImmediate(constraint);
                return counts;
            }
            var animated = Animated(root, controller);
            bool Swings(VRCPhysBone bone)
            {
                var from = bone.GetRootTransform();
                var children = Children(bone, from).ToList();
                // The root turns only when it knows where to point.
                bool turns = children.Count <= 1 || bone.multiChildType != VRCPhysBoneBase.MultiChildType.Ignore;
                if (string.IsNullOrEmpty(bone.parameter) && !(turns ? Matters(from) : children.Any(Matters))) return false;
                var part = Add("physbone", from);
                part.Settings(bone, root, name => !name.StartsWith("foldout_") && !name.EndsWith("Opacity") && !new[] { "showGizmos", "isAnimated", "rootTransform", "ignoreTransforms", "ignoreOtherPhysBones", "endpointPosition", "colliders" }.Contains(name));
                part.facts["chain"] = Chain(bone, from, root, 0).ToArray();
                // Without it a PhysBone holds its bones where they were when it started, whatever a clip says.
                if (from.GetComponentsInChildren<Transform>(true).Any(animated.Contains)) part.facts["follows animation"] = bone.isAnimated.ToString();
                // Each entry pushes once, in list order; one listed twice pushes twice.
                int n = 0;
                foreach (var collider in bone.colliders.Where(c => c && c.isActiveAndEnabled))
                {
                    matters.Add(collider.GetRootTransform());
                    part.facts["collider " + n + " place"] = Pose(collider.GetRootTransform(), root);
                    part.Settings(collider, root, name => ColliderSetting(name) && !name.StartsWith("globalCollision"), "collider " + n++ + " ");
                }
                return true;
            }
            // What one follows or bumps into matters too, and another may move that: ask until none is added.
            var movers = avatar.GetComponentsInChildren<Component>(false).OfType<Behaviour>().Where(b => b.enabled).ToList(); // Asked for behaviours, Unity hands out Cloth too, which is none in C#.
            while (movers.RemoveAll(b => b is VRCPhysBone bone ? Swings(bone) : Constraint(b)) > 0) { }
            return parts;
        }

        // Made beside the Unity one by the SDK's own routine, which is not public.
        private static VRCConstraintBase Converted(Behaviour unity)
        {
            var arguments = new object[] { unity, null, null, false };
            typeof(VRCConstraintBase).Assembly.GetType("VRC.Dynamics.VRCConstraintManager", true).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => m.Name == "TryCreateSubstituteConstraint" && m.IsGenericMethod)
                .MakeGenericMethod(typeof(VRCPositionConstraint), typeof(VRCRotationConstraint), typeof(VRCScaleConstraint), typeof(VRCParentConstraint), typeof(VRCAimConstraint), typeof(VRCLookAtConstraint))
                .Invoke(null, arguments);
            return (VRCConstraintBase)arguments[1];
        }

        private static bool ColliderSetting(string name) => name != "rootTransform" && name != "globalIgnoredPhysBones" && name != "_globalCollisionSerializationVersion";

        private static IEnumerable<Transform> Children(VRCPhysBoneBase bone, Transform of)
        {
            var others = bone.ignoreOtherPhysBones ? of.root.GetComponentsInChildren<VRCPhysBoneBase>(true).Where(b => b != bone).Select(b => b.GetRootTransform()).ToList() : new List<Transform>();
            return of.Cast<Transform>().Where(c => !bone.ignoreTransforms.Contains(c) && !others.Contains(c));
        }

        // The points a PhysBone swings, each with its depth. A chain's last is only a point to aim at, whether a real bone or the Endpoint Position.
        private static IEnumerable<float> Chain(VRCPhysBoneBase bone, Transform at, Transform root, int depth)
        {
            var children = Children(bone, at).ToList();
            bool end = children.Count == 0 && bone.endpointPosition == Vector3.zero;
            foreach (float n in new float[] { depth }.Concat(end ? Numbers(root.InverseTransformPoint(at.position)) : Pose(at, root))) yield return n;
            if (children.Count == 0 && !end) foreach (float n in new float[] { depth + 1 }.Concat(Numbers(root.InverseTransformPoint(at.TransformPoint(bone.endpointPosition))))) yield return n;
            foreach (var child in children) foreach (float n in Chain(bone, child, root, depth + 1)) yield return n;
        }

        // Runs a system from its start with a fixed seed and notes what is in the air at a few moments. Leaves it at the last, for the pictures.
        private static void Particles(ParticleSystem system, Func<string, Transform, Part> add)
        {
            // Playing a system plays those below it too, so only the topmost is started.
            if (system.GetComponentsInParent<ParticleSystem>().Any(s => s != system && s.main.playOnAwake) || !system.main.playOnAwake) return;
            var all = system.GetComponentsInChildren<ParticleSystem>(false);
            system.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            foreach (var each in all) { each.useAutoRandomSeed = false; each.randomSeed = 1; }
            var seen = all.ToDictionary(s => s, s => new List<float>());
            foreach (float when in new[] { .5f, 2, 8, 1 }) // One second last: most effects are in full swing by then.
            {
                system.Simulate(when, true, true); // From the start each time: going on from the last moment leaves nothing in the air.
                foreach (var each in all)
                {
                    var alive = new ParticleSystem.Particle[each.particleCount];
                    each.GetParticles(alive);
                    seen[each].Add(alive.Length);
                    if (alive.Length == 0) continue;
                    var space = each.main.simulationSpace == ParticleSystemSimulationSpace.Local ? each.transform.localToWorldMatrix : Matrix4x4.identity;
                    Vector3 middle = Vector3.zero, size = Vector3.zero; Vector4 colour = Vector4.zero;
                    foreach (var p in alive) { middle += space.MultiplyPoint3x4(p.position); size += p.GetCurrentSize3D(each); colour += (Vector4)(Color)p.GetCurrentColor(each); }
                    seen[each].AddRange(Numbers(middle / alive.Length).Concat(Numbers(size / alive.Length)).Concat(Enumerable.Range(0, 4).Select(i => colour[i] / alive.Length)));
                }
            }
            foreach (var each in all.Where(s => seen[s].Any(n => n != 0) || s.emission.enabled && s.emission.rateOverDistance.constantMax > 0))
            {
                var part = add("particles", each.transform);
                part.facts["in the air"] = seen[each].ToArray();
                part.facts["per metre"] = Numbers(each.emission.enabled ? each.emission.rateOverDistance.constantMax : 0);
            }
        }

        private static HashSet<AudioSource> Played(Transform root, RuntimeAnimatorController controller)
        {
            var result = new HashSet<AudioSource>();
            void Read(AnimatorStateMachine machine)
            {
                foreach (var play in machine.states.SelectMany(s => s.state.behaviours).Concat(machine.behaviours).OfType<VRCAnimatorPlayAudio>())
                    if (play.SourcePath != null && root.Find(play.SourcePath) is Transform at && at && at.TryGetComponent(out AudioSource source)) result.Add(source);
                foreach (var child in machine.stateMachines) Read(child.stateMachine);
            }
            if (Plain(controller) is AnimatorController plain) foreach (var layer in plain.layers) Read(layer.stateMachine);
            return result;
        }

        private static AnimatorController Plain(RuntimeAnimatorController controller) => controller is AnimatorOverrideController over ? Plain(over.runtimeAnimatorController) : controller as AnimatorController;

        private static HashSet<Transform> Animated(Transform root, RuntimeAnimatorController controller) =>
            new HashSet<Transform>((controller ? controller.animationClips : Array.Empty<AnimationClip>()).Distinct().Where(c => c).SelectMany(AnimationUtility.GetCurveBindings)
                .Where(b => b.type == typeof(Transform)).Select(b => b.path).Distinct().Select(root.Find).Where(t => t));

        // --- Facts ---

        private static float[] Numbers(params float[] numbers) => numbers;
        private static float[] Numbers(Vector3 v) => new[] { v.x, v.y, v.z };

        // Position, rotation and scale, seen from the avatar.
        private static float[] Pose(Transform at, Transform root)
        {
            var m = root.worldToLocalMatrix * at.localToWorldMatrix;
            return Enumerable.Range(0, 12).Select(i => m[i % 3, i / 3]).ToArray();
        }

        private static readonly HashSet<string> Housekeeping = new HashSet<string> { "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_GameObject", "m_Enabled", "m_EditorHideFlags", "m_Script", "m_Name", "m_EditorClassIdentifier" };

        // Every serialized value whose top-level name the filter lets through.
        private void Settings(Component component, Transform root, Func<string, bool> filter = null, string prefix = "")
        {
            using (var serialized = new SerializedObject(component))
            {
                var it = serialized.GetIterator();
                bool into = true;
                while (it.Next(into))
                {
                    into = it.propertyType == SerializedPropertyType.Generic;
                    if (it.depth == 0 && (Housekeeping.Contains(it.name) || filter != null && !filter(it.name))) { into = false; continue; }
                    if (!into) facts[prefix + it.propertyPath] = Value(it, root);
                }
            }
        }

        private static object Value(SerializedProperty p, Transform root)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Float: return Numbers(p.floatValue);
                case SerializedPropertyType.String: return p.stringValue;
                case SerializedPropertyType.Boolean: return p.boolValue.ToString();
                case SerializedPropertyType.Color: return new[] { p.colorValue.r, p.colorValue.g, p.colorValue.b, p.colorValue.a };
                case SerializedPropertyType.Vector2: return new[] { p.vector2Value.x, p.vector2Value.y };
                case SerializedPropertyType.Vector3: return Numbers(p.vector3Value);
                case SerializedPropertyType.Vector4: return Enumerable.Range(0, 4).Select(i => p.vector4Value[i]).ToArray();
                case SerializedPropertyType.Quaternion: return Enumerable.Range(0, 4).Select(i => p.quaternionValue[i]).ToArray();
                case SerializedPropertyType.AnimationCurve: return p.animationCurveValue.keys.SelectMany(k => new[] { k.time, k.value, k.inTangent, k.outTangent }).ToArray();
                case SerializedPropertyType.Gradient: return p.gradientValue.colorKeys.SelectMany(k => new[] { k.time, k.color.r, k.color.g, k.color.b }).Concat(p.gradientValue.alphaKeys.SelectMany(k => new[] { k.time, k.alpha })).ToArray();
                case SerializedPropertyType.Bounds: return Numbers(p.boundsValue.center).Concat(Numbers(p.boundsValue.size)).ToArray();
                case SerializedPropertyType.Rect: return new[] { p.rectValue.x, p.rectValue.y, p.rectValue.width, p.rectValue.height };
                case SerializedPropertyType.ObjectReference:
                    var value = p.objectReferenceValue;
                    var at = value is GameObject g ? g.transform : (value as Component)?.transform;
                    return at ? at.IsChildOf(root) ? Pose(at, root) : (object)"outside the avatar" : value ? value.GetType().Name : "none"; // Assets are copied and merged; what they show is in the pictures.
                case SerializedPropertyType.Integer: case SerializedPropertyType.LayerMask: case SerializedPropertyType.Enum: case SerializedPropertyType.ArraySize: case SerializedPropertyType.Character: return p.longValue.ToString();
                default: return p.propertyType.ToString();
            }
        }
    }

    // What each ear gets for a clip at full volume. Unity plays a mono clip 3 dB quieter on each side than a stereo clip with that signal on both
    // (see AudioMonoConverter).
    internal sealed class Heard
    {
        private float[] left, right;
        private int rate;
        private bool compressed;

        // How far a clip may be off, as a part of its strength. Encoding a compressed clip again costs something: a stereo clip and its mono copy,
        // both Vorbis at the default import quality, are .0081 apart; at half that quality .021, so such a test needs its own limit. An uncompressed
        // clip's mono copy, uncompressed too, is .0001 apart.
        private const double Compressed = .01, Exact = .001;

        public static Heard Of(AudioClip clip)
        {
            var samples = new float[clip.samples * clip.channels];
            if (!clip.LoadAudioData() || !clip.GetData(samples, 0)) throw new InvalidOperationException("The samples of " + clip.name + " cannot be read: import it with Decompress On Load.");
            float[] Ear(int channel) => Enumerable.Range(0, clip.samples).Select(i => clip.channels == 1 ? samples[i] / Mathf.Sqrt(2) : samples[i * clip.channels + channel]).ToArray();
            return new Heard
            {
                left = Ear(0), right = Ear(1), rate = clip.frequency,
                compressed = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(clip)) is AudioImporter importer && importer.defaultSampleSettings.compressionFormat != AudioCompressionFormat.PCM,
            };
        }

        public string DifferenceTo(Heard other, double? limit)
        {
            if (rate != other.rate || left.Length != other.left.Length) return left.Length + " samples at " + rate + " Hz -> " + other.left.Length + " at " + other.rate;
            double off = Off(other);
            return off <= (limit ?? (compressed ? Compressed : Exact)) ? null : "off by " + (off * 100).ToString("0.##") + "% of its strength";
        }

        internal double Off(Heard other)
        {
            double off = 0, strength = 0;
            foreach (var (a, b) in new[] { (left, other.left), (right, other.right) })
                for (int i = 0; i < a.Length; i++) { off += (a[i] - b[i]) * (double)(a[i] - b[i]); strength += a[i] * (double)a[i]; }
            return off == 0 ? 0 : Math.Sqrt(off / Math.Max(strength, 1e-12));
        }
    }
}
