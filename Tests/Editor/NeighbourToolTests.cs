using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using nadena.dev.ndmf;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEngine;
using Object = UnityEngine.Object;

[assembly: ExportsPlugin(typeof(ResearchOutpost.AvatarTextureOptimizer.Tests.NeighbourToolTests.AtlasTool))]

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Tools in the same NDMF phase get the avatar as its creator made it, and Arclight handles what they made.
    internal sealed class NeighbourToolTests : AvatarTests
    {
        private const string Arclight = "dev.okarin.avatar-texture-optimizer", ModularAvatar = "nadena.dev.modular-avatar", AvatarOptimizer = "com.anatawa12.avatar-optimizer",
            TexTransTool = "net.rs64.tex-trans-tool", Compressor = "dev.limitex.avatar-compressor.texture", LilSimplifier = "jp.lilxyzw.ndmfmeshsimplifier.NDMF.NDMFPlugin",
            Meshia = "Meshia.MeshSimplification.Ndmf.Editor.NdmfPlugin", Mantis = "MantisLODEditor.ndmf", QuestTools = "com.github.kurotu.vrc-quest-tools", MeshOptimizer = "com.ryan6vrc.mesh-optimizer",
            Tuner = "dev.avatartuner.build-texture-application", MergeableToggle = "com.kie.kie-mergeable-toggle", LilycalInventory = "jp.lilxyzw.lilycalinventory", OverallSimplifier = "com.aoyon.overall-ndmf-mesh-simplifier", Obfuscator = "dev.avatar-tools.build-obfuscator";

        // A plugin with the name and order rules of a real one. Not exported, so NDMF meets it only in the test that asks.
        internal sealed class Tool : Plugin<Tool>
        {
            internal string Id;
            internal (string[] After, string[] Before)[] Sequences;
            public override string QualifiedName => Id;
            public override string DisplayName => Id;
            protected override void Configure()
            {
                foreach (var (after, before) in Sequences)
                {
                    var sequence = InPhase(BuildPhase.Optimizing);
                    foreach (string id in after) sequence.AfterPlugin(id);
                    foreach (string id in before) sequence.BeforePlugin(id);
                    sequence.Run("Work", _ => { });
                }
            }
        }

        private static Tool Of(string id, string[] after, string[] before) => new Tool { Id = id, Sequences = new[] { (after, before) } };

        // Rules the tools declare for this phase in their sources (December 2026).
        private static List<Tool> Tools()
        {
            var none = new string[0];
            var optimizer = new[] { AvatarOptimizer };
            return new List<Tool>
            {
                Of(ModularAvatar, none, none), Of(AvatarOptimizer, none, none),
                Of(TexTransTool, none, new[] { AvatarOptimizer, Mantis, Meshia, LilSimplifier, LilycalInventory }),
                Of(Compressor, new[] { ModularAvatar }, new[] { TexTransTool, AvatarOptimizer }),
                Of(LilSimplifier, none, optimizer), Of(Meshia, none, optimizer), Of(Mantis, none, optimizer), Of(OverallSimplifier, new[] { TexTransTool }, optimizer),
                new Tool { Id = QuestTools, Sequences = new[] { (new[] { TexTransTool, LilSimplifier, Meshia + " ", OverallSimplifier }, optimizer), (new[] { TexTransTool, AvatarOptimizer }, none) } },
                Of(MeshOptimizer, new[] { ModularAvatar }, new[] { AvatarOptimizer, Compressor, TexTransTool }),
                Of(Tuner, none, new[] { AvatarOptimizer, "jp.d4rk.avataroptimizer" }), Of(MergeableToggle, optimizer, none), Of(LilycalInventory, none, none),
                Of(Obfuscator, new[] { AvatarOptimizer, ModularAvatar, "com.vrcfury.vrcfury", TexTransTool, "dev.cocokoishi.avatar-obfuscator" }, none),
            };
        }

        // What NDMF's own solver makes of these plugins: the plugin of every step of the phase, in order. Throws on a loop.
        private static List<string> Order(IEnumerable<PluginBase> plugins)
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var ndmf = typeof(Plugin<>).Assembly;
            var plugin = ndmf.GetType("nadena.dev.ndmf.IPluginInternal", true);
            var list = plugins.ToArray();
            var typed = Array.CreateInstance(plugin, list.Length);
            Array.Copy(list, typed, list.Length);
            var resolver = ndmf.GetType("nadena.dev.ndmf.PluginResolver", true).GetConstructors(any)
                .Single(c => c.GetParameters().FirstOrDefault()?.ParameterType == typeof(IEnumerable<>).MakeGenericType(plugin)).Invoke(new object[] { typed, null, true });
            object Get(object from, string name) => from.GetType().GetProperty(name, any)?.GetValue(from) ?? from.GetType().GetField(name, any).GetValue(from);
            foreach (object phase in (IEnumerable)Get(resolver, "Passes"))
                if (Get(phase, "Item1").Equals(BuildPhase.Optimizing))
                    return ((IEnumerable)Get(phase, "Item2")).Cast<object>().Select(pass => ((PluginBase)Get(pass, "Plugin")).QualifiedName).ToList();
            throw new InvalidOperationException("NDMF has no such phase.");
        }

        private static void GoesAfterThemAll(List<Tool> tools)
        {
            // Without a rule the plugin that comes first in the list goes first.
            foreach (bool first in new[] { true, false })
            {
                var plugins = tools.Cast<PluginBase>().ToList();
                plugins.Insert(first ? 0 : plugins.Count, new TextureOptimizerPlugin());
                var order = Order(plugins);
                string all = string.Join(", ", order);
                int start = order.IndexOf(Arclight), end = order.LastIndexOf(Arclight);
                Assert.AreEqual(4, order.Count(id => id == Arclight), all);
                Assert.AreEqual(3, end - start, "Another tool runs between Arclight's steps: " + all);
                foreach (var tool in tools.Where(t => t.Id != Obfuscator && t.Id != AvatarOptimizer)) Assert.Less(order.LastIndexOf(tool.Id), start, all);
                if (tools.Any(t => t.Id == Obfuscator)) Assert.Greater(order.IndexOf(Obfuscator), end, all);
            }
        }

        [Test]
        public void ArclightRunsAfterEachToolAlone()
        {
            foreach (var tool in Tools().Where(t => t.Id != ModularAvatar && t.Id != AvatarOptimizer))
            {
                GoesAfterThemAll(new List<Tool> { tool });
                GoesAfterThemAll(Tools().Where(t => t.Id == tool.Id || t.Id == ModularAvatar || t.Id == AvatarOptimizer).ToList());
                if (tool.Id != TexTransTool) GoesAfterThemAll(Tools().Where(t => t.Id == tool.Id || t.Id == TexTransTool).ToList());
            }
        }

        [Test]
        public void ArclightRunsAfterAllToolsTogether() => GoesAfterThemAll(Tools());

        [Test]
        public void WithoutTheToolsNothingChanges() =>
            CollectionAssert.AreEqual(Enumerable.Repeat(Arclight, 4), Order(new PluginBase[] { new TextureOptimizerPlugin() }));

        // Stands in for TexTransTool; does nothing but in the test below. Waits for Modular Avatar like Arclight, so without a rule between the two
        // Arclight goes first, as with the real one. Exported under the real name: in a project with both TexTransTool and these tests NDMF meets it
        // twice.
        internal sealed class AtlasTool : Plugin<AtlasTool>
        {
            internal static Action<GameObject> Work;
            public override string QualifiedName => TexTransTool;
            public override string DisplayName => "An atlas tool";
            protected override void Configure() => InPhase(BuildPhase.Optimizing).AfterPlugin(ModularAvatar).Run("Make an atlas", ctx => Work?.Invoke(ctx.AvatarRootObject));
        }

        // Like that tool: another texture on a copy of the material, another mesh on the renderer, neither an asset, and no readable copy of the
        // texture.
        private static void Remake(GameObject root, List<Vector2> tilings)
        {
            foreach (var renderer in root.GetComponentsInChildren<MeshRenderer>(true))
            {
                var material = renderer.sharedMaterial = Object.Instantiate(renderer.sharedMaterial);
                tilings.Add(material.mainTextureScale);
                var source = (Texture2D)material.mainTexture;
                var made = new Texture2D(source.width, source.height, source.format, source.mipmapCount, false) { name = "Atlas", wrapMode = source.wrapMode, filterMode = source.filterMode, anisoLevel = source.anisoLevel };
                made.LoadRawTextureData(source.GetRawTextureData());
                made.Apply(false, true);
                material.mainTexture = made;
                var filter = renderer.GetComponent<MeshFilter>();
                filter.sharedMesh = Object.Instantiate(filter.sharedMesh);
            }
        }

        [TestCase(false)]
        [TestCase(true)] // Every option that makes textures again.
        public void AnAtlasToolGetsWholeTexturesAndWhatItMakesStaysRight(bool options)
        {
            var avatar = NewAvatar();
            if (options)
            {
                avatar.Settings.repackTextures = avatar.Settings.shrinkSmoothTextures = avatar.Settings.compactTextures = avatar.Settings.narrowOpaqueTextures = true;
                avatar.Settings.textureSizeCap = (TextureSizeCap)256;
            }
            avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0), uv: new Rect(.2f, .2f, .1f, .1f)), avatar.Root.transform, avatar.Material("Skin", avatar.Picture("Skin", 512)));
            var tilings = new List<Vector2>();
            AtlasTool.Work = root => Remake(root, tilings);
            try
            {
                var built = Same(avatar);
                CollectionAssert.AreEqual(new[] { Vector2.one, Vector2.one }, tilings, "The tool met a texture that Arclight had cut out."); // One build without Arclight, one with it.
                if (!options) Assert.AreEqual("Atlas", built.Materials.Single().mainTexture.name);
            }
            finally { AtlasTool.Work = null; }
        }

        // --- A component that is still there when Arclight runs and needs the renderer: Unity refuses to remove that ---

        private static SkinnedMeshRenderer Cloth(TestAvatar avatar, string name, float x, Material material) =>
            avatar.Skinned(name, avatar.Panel(name, new Vector3(x, 1, 0)), new[] { avatar.Hips, avatar.Head }, v => new BoneWeight { boneIndex0 = v.y > 1 ? 1 : 0, weight0 = 1 }, material);

        [TestCase(null, 1)]
        [TestCase("Coat", 2)] // The host: the tool would work on the whole merged mesh.
        [TestCase("Shirt", 2)]
        public void ASkinnedMeshAComponentNeedsStaysApart(string needed, int renderers)
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            foreach (var part in new[] { Cloth(avatar, "Coat", -.3f, skin), Cloth(avatar, "Shirt", .3f, skin) })
                if (part.name == needed) part.gameObject.AddComponent<StandInSimplifier>();
            var built = Same(avatar);
            Assert.AreEqual(renderers, built.All<Renderer>().Length);
            if (needed != null) built.Says("another component on its object needs the renderer (" + needed + ": StandInSimplifier)");
        }

        [TestCase(null, 0)]
        [TestCase(typeof(StandInSimplifier), 1)]
        [TestCase(typeof(StandInMeshReader), 1)] // Needs the mesh filter, which goes too.
        public void APlainMeshAComponentNeedsIsNotSkinned(Type needs, int plain)
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var cloth = avatar.Material("Cloth", null, Color.gray, "lilToon");
            Cloth(avatar, "Coat", -.3f, cloth);
            var hat = avatar.Plain("Hat", avatar.Panel("Hat", new Vector3(0, 1.5f, 0)), avatar.Head, cloth);
            if (needs != null) hat.gameObject.AddComponent(needs);
            var built = Same(avatar);
            Assert.AreEqual(plain, built.All<MeshRenderer>().Length);
            Assert.AreEqual(1, built.Skinned.Length);
        }

        [TestCase(null, 1)]
        [TestCase(typeof(StandInSimplifier), 2)]
        [TestCase(typeof(StandInMeshReader), 2)]
        public void PlainMeshesOneOfWhichAComponentNeedsStayApart(Type needs, int renderers)
        {
            var avatar = NewAvatar();
            var cloth = avatar.Material("Cloth", null, Color.gray, "lilToon");
            avatar.Plain("Belt", avatar.Panel("Belt", new Vector3(-.3f, 1, 0)), avatar.Root.transform, cloth).probeAnchor = avatar.Hips;
            var badge = avatar.Plain("Badge", avatar.Panel("Badge", new Vector3(.3f, 1, 0)), avatar.Root.transform, cloth);
            badge.probeAnchor = avatar.Hips;
            if (needs != null) badge.gameObject.AddComponent(needs);
            Assert.AreEqual(renderers, Same(avatar).All<Renderer>().Length);
        }

        [TestCase(false, 0)]
        [TestCase(true, 1)]
        public void ABellAComponentNeedsStaysSkinned(bool needed, int skinned)
        {
            var avatar = NewAvatar();
            var bell = avatar.Skinned("Bell", avatar.Panel("Bell", new Vector3(0, 1.1f, 0), .3f), avatar.Head, avatar.Material("Bell", avatar.Picture("Bell"), shader: "lilToon"));
            if (needed) bell.gameObject.AddComponent<StandInSimplifier>();
            var built = Same(avatar);
            Assert.AreEqual(skinned, built.Skinned.Length);
            Assert.AreEqual(1, built.All<Renderer>().Length);
        }
    }
}

// Stand-ins for a mesh simplifier's component, which goes once its tool has run.
[RequireComponent(typeof(Renderer))]
internal sealed class StandInSimplifier : MonoBehaviour { }

[RequireComponent(typeof(MeshFilter))]
internal sealed class StandInMeshReader : MonoBehaviour { }
