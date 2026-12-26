using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer
{
    // Builds the avatar twice as an upload would, once with Arclight off, and compares pictures pixel by pixel from the same cameras in the same
    // states (start, every menu control, hand gesture, mouth shape). Shader time stands still. Not covered: movement (PhysBones, walking, particles,
    // audio), other lighting, blinking, states only reached through several controls together.
    internal static class Proof
    {
        internal sealed class Difference { public string State, View; public int Worst, Pixels; public Texture2D Picture; }

        internal sealed class Result
        {
            public int States, Pictures, Changing, Size;
            public int Skipped; // Menu states past MaxStates, not compared.
            public string StoodDown, Warning; // Why Arclight did less than it could on the copy, or null: VRCFury, or something else.
            public int Noise; // Largest difference between two pictures of the same copy.
            public readonly List<Difference> Differences = new List<Difference>(); // Worst first.
            internal void DestroyPictures() { foreach (var d in Differences) if (d.Picture) Object.DestroyImmediate(d.Picture); }
        }

        internal const int Size = 768;
        internal const int Visible = 8; // Of 255: a smaller difference is not counted as a changed pixel.
        internal const int MaxStates = 150;
        private const int Kept = 12;

        // One copy after the other: a later optimizer can empty its output folder at every build, taking the first copy's meshes away.
        internal static Result Run(GameObject avatar, Func<string, float, bool> progress = null)
        {
            var without = AvatarAnalyzer.WithBuilt(avatar, clone => { foreach (var c in clone.GetComponentsInChildren<AvatarTextureOptimizer>(true)) c.enabled = false; }, clone => Record(clone, progress));
            return AvatarAnalyzer.WithBuilt(avatar, null, clone =>
            {
                if (AnalyzerBuildNotes.Cancelled) throw new OperationCanceledException(); // Pressed while it built: only part of Arclight's work is done.
                if (!AnalyzerBuildNotes.Ran) throw new InvalidOperationException(AnalyzerBuildNotes.Warning ?? "Arclight didn't run on the copy, so there is nothing to compare. Turn on Tools > NDM Framework > Apply on Build.");
                var result = Compare(without, clone, progress);
                if (AnalyzerBuildNotes.VrcfuryStoodDown) result.StoodDown = VrcfuryInterop.StoodDown;
                else result.Warning = AnalyzerBuildNotes.Warning;
                return result;
            });
        }

        // Pictures of one copy, compressed: raw, a large menu would take over a gigabyte.
        internal sealed class Recording
        {
            public List<View> Views;
            public List<(string Name, Dictionary<string, float> Values, int Mouth)> States;
            public readonly List<byte[][]> Pictures = new List<byte[][]>();
            public int Changing, Noise, Skipped;
        }

        internal static Recording Record(GameObject root, Func<string, float, bool> progress = null)
        {
            var record = new Recording { Views = Views(root) };
            (record.States, record.Skipped) = States(root);
            using (var subject = new Subject(root))
            {
                byte[][] start = null;
                for (int s = 0; s < record.States.Count; s++)
                {
                    if (progress != null && progress("Without Arclight: " + record.States[s].Name, .5f * s / record.States.Count)) throw new OperationCanceledException();
                    subject.Set(record.States[s].Values, record.States[s].Mouth);
                    var pictures = record.Views.Select(subject.Draw).ToArray();
                    if (s == 0)
                    {
                        start = pictures;
                        record.Noise = record.Views.Select((view, v) => Measure(pictures[v], subject.Draw(view)).Worst).Max();
                    }
                    else if (pictures.Where((picture, v) => Measure(picture, start[v]).Pixels > 0).Any()) record.Changing++;
                    record.Pictures.Add(pictures.Select(Compress).ToArray());
                }
            }
            return record;
        }

        internal static Result Compare(Recording without, GameObject with, Func<string, float, bool> progress = null)
        {
            var result = new Result { Size = Size, States = without.States.Count, Pictures = without.States.Count * without.Views.Count, Changing = without.Changing, Noise = without.Noise, Skipped = without.Skipped };
            try
            {
                using (var subject = new Subject(with))
                    for (int s = 0; s < without.States.Count; s++)
                    {
                        if (progress != null && progress("With Arclight: " + without.States[s].Name, .5f + .5f * s / without.States.Count)) throw new OperationCanceledException();
                        subject.Set(without.States[s].Values, without.States[s].Mouth);
                        for (int v = 0; v < without.Views.Count; v++)
                        {
                            byte[] before = Expand(without.Pictures[s][v]), after = subject.Draw(without.Views[v]);
                            var (worst, pixels) = Measure(before, after);
                            if (worst == 0) continue;
                            var found = new Difference { State = without.States[s].Name, View = without.Views[v].Name, Worst = worst, Pixels = pixels };
                            result.Differences.Add(found);
                            result.Differences.Sort((x, y) => x.Pixels != y.Pixels ? y.Pixels.CompareTo(x.Pixels) : y.Worst.CompareTo(x.Worst));
                            if (result.Differences.IndexOf(found) < Kept) found.Picture = SideBySide(before, after);
                            foreach (var rest in result.Differences.Skip(Kept).Where(d => d.Picture)) { Object.DestroyImmediate(rest.Picture); rest.Picture = null; }
                        }
                    }
            }
            catch { result.DestroyPictures(); throw; } // Cancelled, or a picture failed: nobody else knows of them.
            return result;
        }

        private static byte[] Compress(byte[] data)
        {
            using (var stream = new MemoryStream())
            {
                using (var deflate = new DeflateStream(stream, System.IO.Compression.CompressionLevel.Fastest)) deflate.Write(data, 0, data.Length);
                return stream.ToArray();
            }
        }

        private static byte[] Expand(byte[] data)
        {
            using (var deflate = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress))
            using (var stream = new MemoryStream(Size * Size * 4))
            {
                deflate.CopyTo(stream);
                return stream.ToArray();
            }
        }

        // Per state the parameter values, from the unoptimized copy's menu, same for both copies. Skipped: how many did not fit, the menu's last
        // ones, sliders at half before any other (a slider's ends show most of what it moves).
        internal static (List<(string Name, Dictionary<string, float> Values, int Mouth)> States, int Skipped) States(GameObject root)
        {
            var avatar = AvatarAnalyzer.Read(root);
            var basis = new Dictionary<string, float>(AvatarAnalyzer.AtLoad);
            foreach (var p in avatar.Expressions) basis[p.Name] = p.Default;
            Dictionary<string, float> With(params (string, float)[] changes)
            {
                var values = new Dictionary<string, float>(basis);
                foreach (var (name, value) in changes) values[name] = value;
                return values;
            }
            var states = new List<(string, Dictionary<string, float>, int)> { ("As it starts", basis, -1) };
            string[] gestures = { "Fist", "Open hand", "Point", "Victory", "Rock'n'roll", "Finger gun", "Thumbs up" };
            foreach (string hand in new[] { "Left", "Right" })
                for (int g = 1; g <= gestures.Length; g++) states.Add((hand + " hand: " + gestures[g - 1], With(("Gesture" + hand, g), ("Gesture" + hand + "Weight", 1)), -1));
            var seen = new HashSet<(string, float)>();
            void Add(AvatarAnalyzer.MenuControl control, float value)
            {
                if (seen.Add((control.Parameter, value))) states.Add((control.Path + " (" + control.Parameter + " = " + value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + ")", With((control.Parameter, value)), -1));
            }
            var sliders = avatar.Controls.Where(c => c.Type == "Sub").ToList();
            float Start(AvatarAnalyzer.MenuControl control) => basis.TryGetValue(control.Parameter, out float now) ? now : 0;
            foreach (var control in avatar.Controls)
                if (control.Type != "Sub") Add(control, Start(control) == control.Value ? 0 : control.Value); // A toggle that starts on is tested off.
                else foreach (float end in new[] { 1, control.Value }.Where(v => v != Start(control))) Add(control, end);
            foreach (var slider in sliders.Where(s => Start(s) != .5f)) Add(slider, .5f);
            int mouths = Mouths(root).Shapes.Length;
            return (states.Take(MaxStates).Concat(Enumerable.Range(0, mouths).Select(m => ("Mouth shape " + (m + 1), basis, m))).ToList(), Math.Max(0, states.Count - MaxStates));
        }

        // Blend shapes VRChat's lip sync moves, by mouth shape. The build can rename or merge them, so each copy has its own.
        private static (SkinnedMeshRenderer Face, int[] Shapes) Mouths(GameObject root)
        {
            var descriptor = Descriptor.Of(root);
            if (!descriptor) return (null, new int[0]);
            using (var serialized = new SerializedObject(descriptor))
            {
                var face = serialized.FindProperty("VisemeSkinnedMesh")?.objectReferenceValue as SkinnedMeshRenderer;
                var names = serialized.FindProperty("VisemeBlendShapes");
                if (!face || !face.sharedMesh || names == null || serialized.FindProperty("lipSync")?.intValue != 3) return (null, new int[0]); // 3: viseme blend shapes.
                return (face, Enumerable.Range(0, names.arraySize).Select(i => face.sharedMesh.GetBlendShapeIndex(names.GetArrayElementAtIndex(i).stringValue)).ToArray());
            }
        }

        internal readonly struct View
        {
            internal readonly string Name; internal readonly Vector3 Centre, From; internal readonly float Height;
            internal View(string name, Vector3 centre, Vector3 from, float height) { Name = name; Centre = centre; From = from; Height = height; }
        }

        private static List<View> Views(GameObject root)
        {
            var forward = root.transform.forward;
            var right = root.transform.right;
            Vector3 eyes;
            using (var serialized = new SerializedObject(Descriptor.Of(root))) eyes = serialized.FindProperty("ViewPosition")?.vector3Value ?? new Vector3(0, 1.5f, 0);
            float height = Mathf.Max(.1f, eyes.y * 1.15f);
            var middle = root.transform.position + Vector3.up * height * .5f;
            var face = root.transform.position + root.transform.rotation * eyes - forward * eyes.z;
            return new List<View>
            {
                new View("front", middle, forward, height * 1.15f), new View("back", middle, -forward, height * 1.15f),
                new View("left", middle, -right, height * 1.15f), new View("right", middle, right, height * 1.15f),
                new View("far away", middle, forward, height * 8),
                new View("face", face, forward, height * .22f), new View("face from the side", face, (forward + right).normalized, height * .22f),
            };
        }

        private sealed class Subject : IDisposable
        {
            private readonly GameObject rig;
            private readonly Camera camera;
            private readonly Animator animator;
            private readonly RenderTexture target;
            private readonly Texture2D read;
            private readonly UnityEngine.Rendering.CommandBuffer still;
            private readonly SkinnedMeshRenderer face;
            private readonly int[] mouths;
            private int mouth = -1;
            private float closed;

            internal Subject(GameObject root)
            {
                rig = new GameObject("Arclight Proof") { hideFlags = HideFlags.HideAndDontSave };
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(rig, root.scene);
                var light = new GameObject("Light").AddComponent<Light>();
                light.transform.SetParent(rig.transform);
                light.transform.rotation = Quaternion.LookRotation(root.transform.rotation * new Vector3(-.4f, -.6f, -1));
                light.type = LightType.Directional;
                light.shadows = LightShadows.Soft;
                camera = new GameObject("Camera").AddComponent<Camera>();
                camera.transform.SetParent(rig.transform);
                camera.enabled = false;
                camera.scene = root.scene;
                camera.cameraType = CameraType.Game;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = new Color(.35f, .4f, .45f, 1);
                camera.allowHDR = false;
                camera.allowMSAA = false;
                camera.renderingPath = RenderingPath.Forward;
                camera.fieldOfView = 20;
                // Drawn at four times the size and averaged: otherwise a rounding of a millionth flips whole pixels at edges. With MSAA two pictures
                // of the same copy differed.
                target = new RenderTexture(Size * 4, Size * 4, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
                read = new Texture2D(Size, Size, TextureFormat.RGBA32, false);
                camera.targetTexture = target;
                // Same shader time in every picture, so what shaders animate cannot differ.
                still = new UnityEngine.Rendering.CommandBuffer { name = "Arclight Proof" };
                still.SetGlobalVector("_Time", new Vector4(.5f, 10, 20, 30));
                still.SetGlobalVector("_SinTime", new Vector4(Mathf.Sin(1.25f), Mathf.Sin(2.5f), Mathf.Sin(5), Mathf.Sin(10)));
                still.SetGlobalVector("_CosTime", new Vector4(Mathf.Cos(1.25f), Mathf.Cos(2.5f), Mathf.Cos(5), Mathf.Cos(10)));
                foreach (var when in new[] { UnityEngine.Rendering.CameraEvent.BeforeDepthTexture, UnityEngine.Rendering.CameraEvent.BeforeForwardOpaque, UnityEngine.Rendering.CameraEvent.BeforeForwardAlpha }) camera.AddCommandBuffer(when, still);
                light.AddCommandBuffer(UnityEngine.Rendering.LightEvent.BeforeShadowMapPass, still);
                // Several pictures are drawn in one editor frame; without this a mesh keeps the pose of the first.
                foreach (var skin in root.GetComponentsInChildren<SkinnedMeshRenderer>(true)) { skin.forceMatrixRecalculationPerRender = true; skin.updateWhenOffscreen = true; }
                (face, mouths) = Mouths(root);
                var fx = AvatarAnalyzer.Read(root).Playables.FirstOrDefault(p => p.Name == "FX")?.Runtime;
                animator = root.GetComponent<Animator>();
                if (!animator || !fx) { animator = null; return; }
                // A humanoid Animator without a body layer would curl the avatar up; FX only moves objects by path.
                animator.avatar = null;
                animator.applyRootMotion = false;
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                animator.runtimeAnimatorController = fx;
                animator.Rebind();
            }

            internal void Set(Dictionary<string, float> values, int shape)
            {
                if (mouth >= 0) face.SetBlendShapeWeight(mouth, closed);
                mouth = -1;
                if (animator) Animate(values);
                if (shape < 0 || shape >= mouths.Length || mouths[shape] < 0) return;
                mouth = mouths[shape];
                closed = face.GetBlendShapeWeight(mouth);
                face.SetBlendShapeWeight(mouth, 100);
            }

            private void Animate(Dictionary<string, float> values)
            {
                foreach (var p in animator.parameters)
                {
                    if (!values.TryGetValue(p.name, out float value)) value = p.type == AnimatorControllerParameterType.Float ? p.defaultFloat : p.type == AnimatorControllerParameterType.Int ? p.defaultInt : p.defaultBool ? 1 : 0;
                    if (animator.IsParameterControlledByCurve(p.name)) continue;
                    if (p.type == AnimatorControllerParameterType.Float) animator.SetFloat(p.nameHash, value);
                    else if (p.type == AnimatorControllerParameterType.Int) animator.SetInteger(p.nameHash, Mathf.RoundToInt(value));
                    else if (p.type == AnimatorControllerParameterType.Bool) animator.SetBool(p.nameHash, value != 0);
                }
                for (int i = 0; i < 40; i++) animator.Update(.1f); // Enough for toggles and expressions to settle.
            }

            internal byte[] Draw(View view)
            {
                float distance = view.Height * .5f / Mathf.Tan(camera.fieldOfView * .5f * Mathf.Deg2Rad);
                camera.transform.position = view.Centre + view.From * distance;
                camera.transform.rotation = Quaternion.LookRotation(-view.From);
                camera.nearClipPlane = Mathf.Max(.01f, distance * .2f);
                camera.farClipPlane = distance * 4;
                camera.Render();
                var previous = RenderTexture.active;
                RenderTexture half = RenderTexture.GetTemporary(Size * 2, Size * 2, 0, RenderTextureFormat.ARGB32), small = RenderTexture.GetTemporary(Size, Size, 0, RenderTextureFormat.ARGB32);
                Graphics.Blit(target, half);
                Graphics.Blit(half, small);
                RenderTexture.active = small;
                read.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(half);
                RenderTexture.ReleaseTemporary(small);
                return read.GetRawTextureData();
            }

            public void Dispose()
            {
                if (camera) camera.targetTexture = null;
                Object.DestroyImmediate(rig);
                still.Dispose();
                Object.DestroyImmediate(target);
                Object.DestroyImmediate(read);
            }
        }

        // Pixels: how many differ by more than Visible.
        internal static (int Worst, int Pixels) Measure(byte[] a, byte[] b)
        {
            int worst = 0, pixels = 0;
            var gate = new object();
            Parallel.For(0, Size, () => (Worst: 0, Pixels: 0), (y, _, found) =>
            {
                for (int i = y * Size * 4, end = i + Size * 4; i < end; i += 4)
                {
                    int off = Math.Max(Math.Abs(a[i] - b[i]), Math.Max(Math.Abs(a[i + 1] - b[i + 1]), Math.Abs(a[i + 2] - b[i + 2])));
                    if (off > found.Worst) found.Worst = off;
                    if (off > Visible) found.Pixels++;
                }
                return found;
            }, found => { lock (gate) { worst = Math.Max(worst, found.Worst); pixels += found.Pixels; } });
            return (worst, pixels);
        }

        // Without Arclight, with it, and the difference (eight times as strong).
        private static Texture2D SideBySide(byte[] a, byte[] b)
        {
            var picture = new Texture2D(Size * 3, Size, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            var data = new byte[Size * Size * 12];
            for (int y = 0; y < Size; y++)
            {
                Buffer.BlockCopy(a, y * Size * 4, data, y * Size * 12, Size * 4);
                Buffer.BlockCopy(b, y * Size * 4, data, y * Size * 12 + Size * 4, Size * 4);
                for (int x = 0; x < Size * 4; x++) data[y * Size * 12 + Size * 8 + x] = (byte)Math.Min(255, Math.Abs(a[y * Size * 4 + x] - b[y * Size * 4 + x]) * 8);
            }
            for (int i = 3; i < data.Length; i += 4) data[i] = 255;
            picture.LoadRawTextureData(data);
            picture.Apply(false);
            return picture;
        }
    }

    internal sealed class ProofWindow : EditorWindow
    {
        private GameObject avatar;
        private Proof.Result result;
        private string checkedName, error;
        private Vector2 scroll;

        [MenuItem("Tools/Arclight/Proof")]
        private static void Open() => GetWindow<ProofWindow>("Arclight Proof").Show();

        private void OnEnable()
        {
            for (var t = avatar || !Selection.activeGameObject ? null : Selection.activeGameObject.transform; t && !avatar; t = t.parent)
                if (Descriptor.Of(t.gameObject)) avatar = t.gameObject;
        }

        private void OnDisable() => Clear();

        private void Clear()
        {
            result?.DestroyPictures();
            result = null;
            error = null;
        }

        private void OnGUI()
        {
            EditorGUILayout.Space();
            avatar = (GameObject)EditorGUILayout.ObjectField("Avatar", avatar, typeof(GameObject), true);
            EditorGUILayout.LabelField("Builds the avatar with and without Arclight on hidden copies, then compares pictures of both in every menu state, hand gesture and mouth shape. " +
                "Your avatar isn't changed. Movement, particles, sound and other lighting aren't compared. Thin differences along seams and edges are usually Arclight's edge repair, which removes padding colour that bled in.", EditorStyles.wordWrappedMiniLabel);
            var component = avatar ? avatar.GetComponent<AvatarTextureOptimizer>() : null;
            if (avatar && !Descriptor.Of(avatar)) EditorGUILayout.HelpBox("Pick the avatar's root object (the one with the VRC Avatar Descriptor).", MessageType.Info);
            else if (avatar && !(component && component.enabled)) EditorGUILayout.HelpBox("This avatar has no enabled Arclight Optimizer component, so there is nothing to compare.", MessageType.Info);
            using (new EditorGUI.DisabledScope(!component || !component.enabled || EditorApplication.isPlayingOrWillChangePlaymode))
                if (GUILayout.Button("Compare", GUILayout.Height(32))) { Compare(); GUIUtility.ExitGUI(); }
            if (error != null) EditorGUILayout.HelpBox(error, MessageType.Warning);
            if (result != null) Draw();
        }

        private void Compare()
        {
            Clear();
            checkedName = avatar.name;
            try { result = Proof.Run(avatar, (state, done) => EditorUtility.DisplayCancelableProgressBar("Arclight Proof", state, done)); }
            catch (OperationCanceledException) { error = "Cancelled."; }
            catch (Exception e) { Debug.LogException(e); error = "The avatar couldn't be compared: " + e.GetBaseException().Message; }
            finally { EditorUtility.ClearProgressBar(); }
        }

        internal static string Verdict(Proof.Result result)
        {
            int visible = result.Differences.Count(d => d.Pixels > 0), worst = result.Differences.Select(d => d.Worst).DefaultIfEmpty().Max();
            string compared = result.States + " states, " + result.Pictures + " pictures of each version; " + result.Changing + " states change how the avatar looks. ";
            return (result.StoodDown != null ? result.StoodDown + "\n\n" : "") + compared + (worst == 0 ? "Every pixel is identical."
                : visible == 0 ? "No visible difference: no pixel is off by more than " + worst + " of 255."
                : visible + " pictures have pixels that differ by more than " + Proof.Visible + " of 255. The worst are below.") +
                (result.Skipped > 0 ? " " + result.Skipped + " more menu states were not compared (the limit is " + Proof.MaxStates + ")." : "") +
                (result.Noise > 0 ? " Two pictures of the same copy already differ by up to " + result.Noise + " of 255 (an animated shader, for example), so differences that small say nothing." : "") +
                (result.Warning != null ? " Arclight did not do all its work on this copy: " + result.Warning + "." : "");
        }

        private void Draw()
        {
            EditorGUILayout.HelpBox(checkedName + ": " + Verdict(result), (result.StoodDown ?? result.Warning) != null || result.Differences.Any(d => d.Pixels > 0) ? MessageType.Warning : MessageType.Info);
            scroll = EditorGUILayout.BeginScrollView(scroll);
            foreach (var d in result.Differences.Where(d => d.Picture))
            {
                EditorGUILayout.LabelField(d.State + ", " + d.View + ": " + d.Pixels + " pixels, up to " + d.Worst + " of 255", EditorStyles.boldLabel);
                EditorGUILayout.LabelField("Without Arclight  |  with Arclight  |  difference x8", EditorStyles.miniLabel);
                GUI.DrawTexture(GUILayoutUtility.GetAspectRect(3), d.Picture, ScaleMode.ScaleToFit, false);
            }
            EditorGUILayout.EndScrollView();
        }
    }
}
