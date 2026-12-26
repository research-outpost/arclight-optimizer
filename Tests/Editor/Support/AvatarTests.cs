using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using VRC.SDK3.Avatars.Components;
using Object = UnityEngine.Object;
using Stage = ResearchOutpost.AvatarTextureOptimizer.Editor.Stage;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Base of every test that builds an avatar. Build runs the real NDMF build on a copy; Same proves the copy looks, sounds and moves like the
    // original and no source asset was touched. A step that gives up leaves the avatar unchanged, which looks perfect, so a build whose report or log
    // says so fails too (see Stopped).
    internal abstract class AvatarTests
    {
        protected string Folder { get; private set; }
        private SourceAssets sources;

        [SetUp]
        public void OpenFixture()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(.45f, .45f, .45f);
            string name = "__TextureOptimizerTest_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            AssetDatabase.CreateFolder("Assets", name);
            Folder = "Assets/" + name;
            SessionState.SetString(AutomaticTextureOptimizer.TestCacheFolderKey, Folder + "/Cache");
            BundleSizeEstimator.MeasureOverride = Measure;
            // What earlier tests, also of other code, refused must not decide this one.
            if (File.Exists(NotUniform.FileName)) File.Delete(NotUniform.FileName);
            NotUniform.known = null;
            sources = null;
        }

        [TearDown]
        public void CloseFixture()
        {
            BundleSizeEstimator.MeasureOverride = null;
            SessionState.EraseString(AutomaticTextureOptimizer.TestCacheFolderKey);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
        }

        // Replaces the throwaway bundle build that measures a texture, thousands of times faster: deflated size of its decoded pixels, scaled to its
        // format's bits per pixel. Tests of the measuring itself switch it off.
        private static long Measure(string path)
        {
            if (string.IsNullOrEmpty(path)) return 1;
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            if (!(asset is Texture2D texture)) return File.Exists(path) ? new FileInfo(path).Length : 0;
            var target = RenderTexture.GetTemporary(texture.width, texture.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var active = RenderTexture.active;
            var pixels = new Texture2D(texture.width, texture.height, TextureFormat.RGBA32, false, true);
            try
            {
                Graphics.Blit(texture, target);
                RenderTexture.active = target;
                pixels.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0);
                byte[] bytes = pixels.GetRawTextureData();
                using (var stream = new MemoryStream())
                {
                    using (var deflate = new DeflateStream(stream, System.IO.Compression.CompressionLevel.Fastest, true)) deflate.Write(bytes, 0, bytes.Length);
                    float stored = GraphicsFormatUtility.GetBlockSize(texture.graphicsFormat) / (float)(GraphicsFormatUtility.GetBlockWidth(texture.graphicsFormat) * GraphicsFormatUtility.GetBlockHeight(texture.graphicsFormat));
                    return 128 + (long)(stream.Length * stored / 4);
                }
            }
            finally
            {
                RenderTexture.active = active;
                RenderTexture.ReleaseTemporary(target);
                Object.DestroyImmediate(pixels);
            }
        }

        protected TestAvatar NewAvatar(string name = "Test Avatar") => new TestAvatar(Folder, name);

        // Builds a copy as NDMF does for an upload. stops: for a test that makes a step fail, part of every line that says so (or several, split by
        // |).
        protected Built Build(TestAvatar avatar, bool arclight = true, bool active = true, string stops = null)
        {
            sources ??= new SourceAssets(Folder);
            avatar.Root.SetActive(active);
            var copy = Object.Instantiate(avatar.Root);
            copy.name = avatar.Root.name + "(Clone)";
            // Non-serialized settings are not copied by Instantiate.
            var from = avatar.Settings; var to = copy.GetComponent<AvatarTextureOptimizer>();
            to.optimizeTextures = from.optimizeTextures; to.mergeDuplicates = from.mergeDuplicates; to.optimizeMeshes = from.optimizeMeshes; to.optimizeAudio = from.optimizeAudio; to.optimizeAnimations = from.optimizeAnimations;
            to.enabled = arclight;
            avatar.Root.SetActive(false);
            var started = DateTime.UtcNow;
            var stopped = new List<string>();
            void Listen(string text, string stack, LogType type) { if (Stopped(text, type)) stopped.Add(text); }
            Application.logMessageReceived += Listen;
            try { AvatarProcessor.ProcessAvatar(copy); }
            finally { Application.logMessageReceived -= Listen; }
            var built = new Built(avatar, copy, Folder, started);
            if (!arclight) return built;
            Assert.IsNotEmpty(built.Report, "The build wrote no report.");
            stopped.AddRange(built.Report.Split('\n').Where(line => Stopped(line)).Concat(ReportStops.Read(built.Report)));
            if (stops != null) Assert.IsNotEmpty(stopped, "No step says that it stopped.");
            Assert.IsEmpty(stopped.Where(line => stops == null || !stops.Split('|').Any(line.Contains)), "A step of the build stopped.");
            return built;
        }

        // Whether a report or log line says a step gave up. Every warning does. A texture kept because of an unplanned exception shows only that
        // exception's words.
        internal static bool Stopped(string line, LogType? logged = null) =>
            logged.HasValue && !line.StartsWith("Arclight Optimizer:", StringComparison.Ordinal) ? false : logged == LogType.Warning || System.Text.RegularExpressions.Regex.IsMatch(line, @"\b[Ss]topped\b|\b[Cc]ancelled\b|every optimization that depends on them was skipped|" +
                "so no texture was cleaned|could not be put on the avatar|because of an error in Arclight|ource (importer )?(settings|metadata|image) could not be |texture crop skipped for |one-colour texture kept for |one-colour crop kept as a crop for |" +
                "Object reference not set|Index was out|outside the bounds|given key|Sequence contains|annot be null|Specified cast|Collection was modified|divide by zero|has been destroyed|annot access the file|Could not find (file|a part)|Access to the path");

        // Fails unless the builds with and without Arclight are the same to anyone looking. Limits are those of Observation.DifferenceTo; a test of
        // an option that costs something names the one it goes beyond.
        protected Built Same(TestAvatar avatar, float tolerance = 2e-6f, int shade = 6, int strayPixels = 6, bool active = true, int changedPixels = 184, double? sound = null)
        {
            var before = Build(avatar, arclight: false);
            var expected = before.Observe(); // At once: the next build empties NDMF's folder of generated assets.
            Object.DestroyImmediate(before.Root);
            var after = Build(avatar, active: active);
            string difference = expected.DifferenceTo(after.Observe(), tolerance, shade, strayPixels, changedPixels, sound);
            Assert.IsNull(difference, "The built avatar is not the same as the original.\n" + difference + "\n--- report ---\n" + after.Report);
            Assert.IsNull(sources.Changed(), "The build changed a source asset.");
            return after;
        }

        // Runs one step on the avatar itself, whose controllers share clips and masks. NDMF copies those per controller, but another tool can put a
        // sharing one there.
        protected static void RunShared(TestAvatar avatar, Pass pass)
        {
            var clones = new CloneContext(GenericPlatformAnimatorBindings.Instance);
            var players = avatar.Root.GetComponentsInChildren<Animator>(true).Where(a => a.gameObject != avatar.Root && a.runtimeAnimatorController)
                .Select(a => new KeyValuePair<object, VirtualAnimatorController>(a, clones.Clone(a.runtimeAnimatorController)))
                .Append(new KeyValuePair<object, VirtualAnimatorController>(VRCAvatarDescriptor.AnimLayerType.FX, clones.Clone(avatar.Fx))).ToList();
            var masks = players.SelectMany(p => p.Value.Layers.Where(l => l.AvatarMask != null).Select(l => (Mask: l.AvatarMask, Owner: p.Key is Animator a ? a.transform : avatar.Root.transform)))
                .GroupBy(m => m.Mask, m => m.Owner).Select(m => new AnimationRewriter.Mask { Virtual = m.Key, Owners = m.Distinct().ToArray() }).ToArray();
            Exception failed = null;
            new Stage(new Settings { Meshes = true }, () => AvatarAnalysis.Build(avatar.Root, players))
            {
                Clips = new AnimationRewriter(use => use(new AnimationRewriter.Clip[0], masks)), Log = e => { }, Failed = (_, e) => failed = e,
            }.Run(new[] { pass });
            Assert.IsNull(failed);
        }

        // In words; null when nothing changed.
        protected string ChangedSources() => sources?.Changed();

        internal sealed class Built
        {
            private readonly TestAvatar avatar;
            public readonly GameObject Root;
            public readonly string Report;

            public Built(TestAvatar avatar, GameObject root, string folder, DateTime started)
            {
                this.avatar = avatar;
                Root = root;
                string cache = folder + "/Cache";
                var newest = Directory.Exists(cache) ? new DirectoryInfo(cache).GetFiles("ArclightTextureOptimizer_*.txt").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault() : null;
                Report = newest != null && newest.LastWriteTimeUtc >= started.AddSeconds(-1) ? File.ReadAllText(newest.FullName) : "";
            }

            // On a copy: looking leaves the avatar in the last state. Every state twice: what was switched on must go off again, and on again.
            public Observation Observe()
            {
                var copy = Object.Instantiate(Root);
                foreach (var other in Root.scene.GetRootGameObjects().Where(o => o != copy)) other.SetActive(false);
                try { return Observation.Of(copy, avatar.StatesTwice); }
                finally { Object.DestroyImmediate(copy); }
            }

            public Transform Find(string name) => Root.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == name);
            public T[] All<T>() => Root.GetComponentsInChildren<T>(true);
            public SkinnedMeshRenderer[] Skinned => All<SkinnedMeshRenderer>();
            public IEnumerable<Mesh> Meshes => Skinned.Select(s => s.sharedMesh).Concat(All<MeshFilter>().Select(f => f.sharedMesh)).Where(m => m).Distinct();
            public IEnumerable<Material> Materials => All<Renderer>().SelectMany(r => r.sharedMaterials).Where(m => m).Distinct();
            public UnityEditor.Animations.AnimatorController Fx => (UnityEditor.Animations.AnimatorController)Root.GetComponent<VRC.SDK3.Avatars.Components.VRCAvatarDescriptor>().baseAnimationLayers.First(l => l.type == VRC.SDK3.Avatars.Components.VRCAvatarDescriptor.AnimLayerType.FX).animatorController;

            public void Says(string text) => StringAssert.Contains(text, Report);
            public void DoesNotSay(string text) => StringAssert.DoesNotContain(text, Report);
        }

        // Bytes and in-memory content of everything in the fixture that a creator would have made.
        private sealed class SourceAssets
        {
            private readonly string folder;
            private readonly Dictionary<string, string> before;

            public SourceAssets(string folder) { this.folder = folder; before = Read(); }

            private Dictionary<string, string> Read()
            {
                AssetDatabase.SaveAssets(); // What a test itself set up must not count as a change.
                var result = new Dictionary<string, string>();
                foreach (string file in Directory.GetFiles(folder).Where(f => !f.EndsWith(".meta", StringComparison.Ordinal)).Select(f => f.Replace('\\', '/')))
                {
                    result[file] = Hash128.Compute(File.ReadAllBytes(file)).ToString(); // Not its date: other tools save unchanged assets again.
                    result[file + ".meta"] = File.ReadAllText(file + ".meta");
                    foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(file).Where(a => a)) result[file + "/" + asset.GetType().Name + "/" + asset.name + "/" + asset.GetInstanceID()] = EditorJsonUtility.ToJson(asset);
                }
                return result;
            }

            public string Changed()
            {
                // Before saving: a change made only in memory shows as a dirty asset.
                var dirty = Directory.GetFiles(folder).Where(f => !f.EndsWith(".meta", StringComparison.Ordinal)).SelectMany(f => AssetDatabase.LoadAllAssetsAtPath(f.Replace('\\', '/'))).Where(a => a && EditorUtility.IsDirty(a)).Select(a => a.name).ToList();
                if (dirty.Count > 0) return "changed in memory: " + string.Join(", ", dirty);
                var now = Read();
                var changed = before.Where(p => !now.TryGetValue(p.Key, out string value) || value != p.Value).Select(p => p.Key).Concat(now.Keys.Except(before.Keys)).ToList();
                return changed.Count == 0 ? null : string.Join(", ", changed);
            }
        }
    }
}
