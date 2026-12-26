using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // What one pass wants changed and says about it. Asking changes nothing: after Run the stage carries the edit out, whole or not at all, so a pass
    // reads the same avatar throughout and cannot leave it half changed. Order: components as asked for, clips, removals.
    internal sealed class Edit
    {
        private readonly Stage stage;
        internal Edit(Stage stage) { this.stage = stage; }

        // ---- What a pass reads ----

        internal AvatarAnalysis Avatar => stage.Avatar;
        internal Settings Settings => stage.Settings;
        internal bool MeshesFinal => stage.MeshesFinal;

        // Meshes whose renderers can all take a rebuilt copy (MeshUsers.WhyKept). harmless: ties this pass's change does not break.
        internal IEnumerable<IGrouping<Mesh, Renderer>> Meshes(Tie harmless = Tie.None) =>
            MeshUsers.All(Avatar.Root).Where(users => MeshUsers.WhyKept(users, Avatar, stage.MayReplace, harmless) == null);

        // ---- What a pass changes ----

        private readonly List<Action> steps = new List<Action>();
        private readonly List<(Object Original, Object Copy)> kept = new List<(Object, Object)>();
        private readonly List<Object> gone = new List<Object>();
        private readonly Dictionary<Object, Object> values = new Dictionary<Object, Object>();
        private Func<Transform, string, string> paths;
        // Curves by what they drive, in every clip that has them. To: bindings afterwards, besides their own if it Stays.
        private sealed class NewCurve { public bool Stays = true; public readonly List<EditorCurveBinding> To = new List<EditorCurveBinding>(); }
        private readonly Dictionary<(Transform Owner, string Path, Type Type, string Property), NewCurve> curves =
            new Dictionary<(Transform, string, Type, string), NewCurve>();

        // Left out: stays as it is. weights: blend shape weights, numbered as in the new mesh.
        internal void Draw(Renderer renderer, Mesh mesh = null, Transform[] bones = null, Material[] slots = null, float[] weights = null)
        {
            NotExcluded(renderer);
            var old = mesh ? MeshUsers.Of(renderer) : null;
            if (old && !stage.MayReplace(old)) throw new InvalidOperationException(old.name + " must stay as it is.");
            if (old) Replaced(old, mesh);
            var next = new Look { Mesh = mesh, Bones = bones, Slots = slots, Weights = weights };
            steps.Add(() => next.On(renderer, journal));
        }

        internal void Draw(IEnumerable<Renderer> users, Mesh mesh) { foreach (var renderer in users) Draw(renderer, mesh); }

        // Everything that names from then names to: components, renderer slots, object curve values, except on excluded objects. Not for what a clip
        // a component plays itself holds (see AvatarAnalysis.HeldByAnimator).
        internal void Repoint(Object from, Object to)
        {
            Replaced(from, to);
            values[from] = to;
            foreach (var holder in Avatar.ReferencesTo(from).Where(c => c && !Exclusions.Excluded(c)))
                if (from is Material && holder is Renderer renderer)
                    steps.Add(() =>
                    {
                        var before = renderer.sharedMaterials;
                        journal.Do(() => renderer.sharedMaterials = before.Select(m => m == from ? (Material)to : m).ToArray(), () => renderer.sharedMaterials = before);
                    });
                else
                    Write(holder, now =>
                    {
                        var value = now.GetIterator();
                        while (value.Next(true))
                            if (value.propertyType == SerializedPropertyType.ObjectReference && value.objectReferenceValue == from) value.objectReferenceValue = to;
                    });
        }

        // By the component's own properties or by serialized names.
        internal void Change(Component component, Action change)
        {
            NotExcluded(component);
            steps.Add(() => journal.Do(change, AsNow(component)));
        }

        // Restores every setting the component has at this call.
        internal static Action AsNow(Component component)
        {
            // Keeps the values it was made with. JSON would lose references to objects only in memory, which a build is full of.
            var before = new SerializedObject(component);
            return () => Serialized(component, now =>
            {
                var value = before.GetIterator();
                for (bool more = value.Next(true); more; more = value.Next(false)) now.CopyFromSerializedProperty(value);
            });
        }

        internal void Write(Component component, Action<SerializedObject> change) => Change(component, () => Serialized(component, change));

        // Any other change on or below this object. undo must be safe after any part of change.
        internal void Do(Component on, Action change, Action undo) { NotExcluded(on); steps.Add(() => journal.Do(change, undo)); }

        // Only for curves that are not Fixed. to: a changed copy of the curve's own binding (a new one would not say it carries objects).
        internal void MoveCurve(AvatarAnalysis.Binding curve, EditorCurveBinding to) { var next = Curve(curve); next.Stays = false; next.To.Add(to); }
        internal void CopyCurve(AvatarAnalysis.Binding curve, EditorCurveBinding to) => Curve(curve).To.Add(to);
        internal void DropCurve(AvatarAnalysis.Binding curve) => Curve(curve).Stays = false;

        // For a pass that reparents: maps each path a curve or avatar mask names, from the object its clip or controller plays on, to its path
        // afterwards. Null: a mask drops the entry.
        internal void MovePaths(Func<Transform, string, string> to)
        {
            if (paths != null) throw new InvalidOperationException("One rule for paths per edit.");
            if (Avatar.Bindings.Any(b => b.Fixed && to(b.Owner, b.Curve.path) != b.Curve.path)) throw new InvalidOperationException("A clip that must stay as it is names a path that moves.");
            paths = to;
        }

        // Done last, in the order asked for: a component another one requires goes after that one.
        internal void Remove(Component component) { NotExcluded(component); gone.Add(component); }
        internal void Remove(GameObject gameObject)
        {
            foreach (var below in gameObject.GetComponentsInChildren<Transform>(true)) NotExcluded(below);
            gone.Add(gameObject);
        }

        // by takes over the work of original: tools that follow references through the build are told, and the late stage saves by beside original,
        // or the upload would lose it. Draw and Repoint call this themselves.
        internal void Replaced(Object original, Object by) => kept.Add((original, by));

        private NewCurve Curve(AvatarAnalysis.Binding curve)
        {
            var key = Key(curve.Owner, curve.Curve);
            if (Avatar.BindingsOn(curve.Target).Any(b => b.Fixed && Key(b.Owner, b.Curve).Equals(key)))
                throw new InvalidOperationException("This curve must stay as it is: " + curve.Curve.path + " " + curve.Property);
            return curves.At(key);
        }

        private static (Transform, string, Type, string) Key(Transform owner, EditorCurveBinding binding) => (owner, binding.path, binding.type, binding.propertyName);

        // Safety net below every pass's own check: nothing excluded is ever changed.
        private static void NotExcluded(Component component)
        {
            if (Exclusions.Excluded(component)) throw new InvalidOperationException(component.name + " is excluded from Arclight.");
        }

        // ---- What a pass says; it counts once the change is done ----

        internal readonly List<(string Line, bool Console)> Lines = new List<(string, bool)>();
        internal readonly List<(string Category, long Bytes, string Detail, int Unmeasured)> Savings = new List<(string, long, string, int)>();
        private readonly List<Action> then = new List<Action>();

        internal void Say(string line) => Lines.Add((line, true));
        internal void Note(string line) => Lines.Add((line, false)); // For the report only.
        // An option that is on and did nothing says so, or it looks as if it did not run.
        internal void Nothing(string option, string why = null) => Note(option + " is on and changed nothing." + (why == null ? "" : " " + why));
        // What the pass could have changed and did not, by reason (what follows "because"). one, many: singular and plural name.
        internal void WhyNot(string one, string many, Dictionary<string, List<string>> reasons)
        {
            int count = reasons.Values.Sum(names => names.Count);
            if (count > 0) Note(PassReport.WhyNot(count == 1 ? one : many, reasons));
        }
        // unmeasured: how many things the figure does not cover.
        internal void Saved(string category, long bytes, string detail, int unmeasured = 0) => Savings.Add((category, bytes, detail, unmeasured));
        // For a step that catches its own failure, so later passes still run. left: what the avatar has then.
        internal void Stopped(string title, string left, Exception e)
        {
            string text = title + " stopped (" + e.GetType().Name + "); " + left + ".";
            BuildWarnings.Stopped(Avatar.Root, title + " stopped", text, e);
            Note(ReportStops.Prefix + text);
        }
        // For a figure that needs the result: runs when the change is done and Avatar shows it.
        internal void Then(Action measure) => then.Add(measure);

        // ---- How it is carried out ----

        private readonly Journal journal = new Journal();
        internal bool ChangedDirectly; // Set by Direct.

        // What can fail without touching the avatar comes first: saving new objects, opening clips, working out writes.
        internal bool CarryOut()
        {
            bool clips = curves.Count + values.Count > 0 || paths != null;
            if (!clips && steps.Count + gone.Count + kept.Count == 0) return ChangedDirectly;
            foreach (var (original, copy) in kept.Distinct()) { stage.Reached("keep"); stage.Keep(original, copy); }
            bool whole = false;
            try
            {
                // Components change while the clips are open, so animators bound again afterwards see the new values.
                if (clips) stage.Clips.Open((open, masks) => { var writes = Writes(open, masks); Whole(steps.Concat(writes)); whole = true; });
                else { Whole(steps); whole = true; }
            }
            finally // Also when writing the animators back fails, or what goes would stay beside its replacement.
            {
                foreach (var what in gone.Where(g => whole && g)) { stage.Reached("remove"); Object.DestroyImmediate(what); }
            }
            return true;
        }

        private void Whole(IEnumerable<Action> all)
        {
            try { foreach (var step in all) { stage.Reached("change"); step(); } }
            catch
            {
                foreach (var e in journal.TakeBack()) stage.Log(e);
                throw;
            }
        }

        // Drops before sets: a curve moving onto a binding that itself moves away is never overwritten.
        private List<Action> Writes(IReadOnlyList<AnimationRewriter.Clip> clips, IReadOnlyList<AnimationRewriter.Mask> masks)
        {
            var drops = new List<Action>();
            var sets = new List<Action>();
            var found = new HashSet<NewCurve>();
            Action Write(AnimationRewriter.Clip clip, EditorCurveBinding binding, object curve) => () =>
            {
                object before = clip.Get(binding);
                journal.Do(() => clip.Set(binding, curve), () => clip.Set(binding, before));
            };
            foreach (var clip in clips)
                // A missing script's curve has no Unity type: it animates nothing, and NDMF throws on writing it.
                foreach (var binding in clip.Bindings.Where(b => typeof(Object).IsAssignableFrom(b.type)))
                {
                    NewCurve next = null;
                    if (clip.Owner && curves.TryGetValue(Key(clip.Owner, binding), out next)) found.Add(next);
                    string path = clip.Owner && paths != null ? paths(clip.Owner, binding.path) ?? binding.path : binding.path;
                    object curve = clip.Get(binding), changed = binding.isPPtrCurve ? NewValues(clip, binding, curve as ObjectReferenceKeyframe[]) : null;
                    if (next == null && changed == null && path == binding.path) continue;
                    bool stays = next == null || next.Stays;
                    if (!stays || path != binding.path) drops.Add(Write(clip, binding, null));
                    if (stays && (changed != null || path != binding.path)) sets.Add(Write(clip, At(binding, path), changed ?? curve));
                    foreach (var to in next?.To.Distinct() ?? Enumerable.Empty<EditorCurveBinding>()) sets.Add(Write(clip, to, changed ?? curve));
                }
            if (found.Count < curves.Count) throw new InvalidOperationException("No clip holds a curve this pass wants to change.");
            foreach (var mask in masks.Where(m => paths != null))
            {
                var before = mask.Elements;
                List<(string Path, float Weight)> From(Transform owner) =>
                    before.Select(e => (Path: e.Path.Length == 0 ? e.Path : paths(owner, e.Path), e.Weight)).Where(e => e.Path != null).ToList();
                var after = From(mask.Owners[0]);
                if (mask.Owners.Skip(1).Any(owner => !From(owner).SequenceEqual(after))) throw new InvalidOperationException("Several objects use one avatar mask, and a path in it moves for some of them.");
                if (!after.SequenceEqual(before)) sets.Add(() => journal.Do(() => mask.Elements = after, () => mask.Elements = before));
            }
            return drops.Concat(sets).ToList();
        }

        // Null: no value changes, or an object that shows them is excluded.
        private ObjectReferenceKeyframe[] NewValues(AnimationRewriter.Clip clip, EditorCurveBinding binding, ObjectReferenceKeyframe[] keys)
        {
            if (keys == null || !keys.Any(k => k.value && values.ContainsKey(k.value))) return null;
            if (clip.Owners.Any(owner => Avatar.Resolved(owner, binding.path).Any(t => Exclusions.Excluded(t)))) return null;
            return keys.Select(k => k.value && values.TryGetValue(k.value, out var to) ? new ObjectReferenceKeyframe { time = k.time, value = to } : k).ToArray();
        }

        // A new binding would lose its flags (isPPtrCurve for a material or mesh swap).
        private static EditorCurveBinding At(EditorCurveBinding binding, string path) { binding.path = path; return binding; }

        internal void Conclude()
        {
            foreach (var measure in then)
                try { measure(); }
                catch (Exception e) { stage.Log(e); } // The change is done; only a figure is missing.
        }

        private static void Serialized(Component component, Action<SerializedObject> change)
        {
            using (var now = new SerializedObject(component)) { change(now); now.ApplyModifiedPropertiesWithoutUndo(); }
        }

        // Null: not said.
        internal sealed class Look
        {
            public Mesh Mesh;
            public Transform[] Bones;
            public Material[] Slots;
            public float[] Weights;
            public Bounds? Bounds;

            internal void On(Renderer renderer, Journal journal) { var before = Of(renderer, this); journal.Do(() => Show(renderer), () => before.Show(renderer)); }

            // Present values of everything next changes. Unity drops shape weights when a mesh has fewer shapes, so they come with the mesh.
            private static Look Of(Renderer renderer, Look next)
            {
                var skinned = renderer as SkinnedMeshRenderer;
                return new Look
                {
                    Mesh = next.Mesh ? MeshUsers.Of(renderer) : null, Bones = next.Bones == null ? null : skinned.bones, Slots = next.Slots == null ? null : renderer.sharedMaterials,
                    Bounds = next.Bounds == null ? (Bounds?)null : skinned.localBounds,
                    Weights = !skinned || !next.Mesh && next.Weights == null ? null : Enumerable.Range(0, skinned.sharedMesh ? skinned.sharedMesh.blendShapeCount : 0).Select(skinned.GetBlendShapeWeight).ToArray(),
                };
            }

            private void Show(Renderer renderer)
            {
                var skinned = renderer as SkinnedMeshRenderer;
                void Set()
                {
                    if (Bones != null) skinned.bones = Bones;
                    if (Mesh && skinned) skinned.sharedMesh = Mesh;
                    else if (Mesh) renderer.GetComponent<MeshFilter>().sharedMesh = Mesh;
                    if (Slots != null) renderer.sharedMaterials = Slots;
                    if (Bounds != null) skinned.localBounds = Bounds.Value;
                    for (int i = 0; Weights != null && i < Weights.Length; i++) skinned.SetBlendShapeWeight(i, Weights[i]);
                }
                if (skinned && (Mesh || Weights != null)) MeshUsers.Rebind(skinned, Set); else Set();
            }
        }
    }
}
