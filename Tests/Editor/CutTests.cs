using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Each pass alone, on an avatar that gives it work, stopped before each of its changes: the avatar is as it was. Not UnusedObjectRemover: it only
    // removes, and that is not taken back.
    internal sealed class CutTests : AvatarTests
    {
        private static readonly Dictionary<string, Func<Pass>> Passes = new Func<Pass>[]
        {
            () => new ProbeAnchorUnifier(), () => new StaleTextureCleaner(), () => new BlendShapeFreezer(), () => new BoundsUnifier(), () => new BlendShapeMerger(),
            () => new BoneCleaner(), () => new UnseenPhysBones(), () => new BoneMerger(), () => new EndBoneReplacer(), () => new ContainerFlattener(),
            () => new RigidAccessoryConverter(), () => new StaticMeshMerger(), () => new HiddenPhysBones(), () => new SubmeshCleaner(), () => new ParticleUpperBound(),
            () => new UnusedVertexRemover(), () => new DegenerateTriangleRemover(), () => new TransparentTriangleRemover(), () => new VertexStreamStripper(),
            () => new BlendShapeDeltaStripper(), () => new BlendShapeSharer(), () => new MeshPrecisionTrimmer(), () => new CookieMerger(),
        }.ToDictionary(make => make().GetType().Name);
        private static IEnumerable<string> Names => Passes.Keys;

        [TestCaseSource(nameof(Names))]
        public void ACutLeavesTheAvatarAsItWas(string name)
        {
            var avatar = Dress();
            Waste(avatar, name);
            avatar.Root.GetComponent<Animator>().runtimeAnimatorController = avatar.Fx;
            if (name == nameof(BoundsUnifier)) foreach (var renderer in avatar.Root.GetComponentsInChildren<Renderer>(true)) renderer.probeAnchor = avatar.Head;
            var context = new BuildContext(avatar.Root, null);
            AvatarAnalysis.Build(context);
            var before = Look(avatar.Root, context);
            CollectionAssert.AreEqual(before, Look(avatar.Root, context), "Looking alone changes it.");
            for (int changes = 0; ; changes++)
            {
                int at = 0;
                var failed = new List<string>();
                var stage = new Stage(new Settings { Meshes = true, UnifiedBounds = true, KeepMmdShapes = true, RemoveTransparentTriangles = true, TrimMeshPrecision = true }, () => AvatarAnalysis.Build(context))
                {
                    MeshesFinal = true, Clips = AnimationRewriter.For(context), Log = e => { }, Failed = (pass, e) => failed.Add(e.Message),
                    Reached = point => { if (point == "change" && at++ == changes) throw new Exception("cut"); },
                };
                stage.Run(new[] { Passes[name]() });
                if (failed.Count == 0)
                {
                    Assert.Greater(changes, 0, "It had nothing to do.");
                    CollectionAssert.AreNotEqual(before, Look(avatar.Root, context));
                    return;
                }
                CollectionAssert.AreEqual(new[] { "cut" }, failed);
                CollectionAssert.AreEqual(before, Look(avatar.Root, context), "Cut before change " + changes);
            }
        }

        // What only one pass finds work in.
        private static void Waste(TestAvatar avatar, string name)
        {
            var at = new Vector3(0, .5f, -.3f);
            var plain = avatar.Material("Plain", null, Color.gray, "Unlit/Color"); // Reads positions alone.
            void Wear(Mesh mesh, Material material) { EditorUtility.SetDirty(mesh); avatar.Skinned("Waste", mesh, avatar.Hips, material); }
            switch (name)
            {
                case nameof(UnusedVertexRemover): Wear(VertexDataTests.Untidy(avatar, "Waste", at), plain); break;
                case nameof(DegenerateTriangleRemover):
                    var flat = avatar.Panel("Waste", at);
                    flat.triangles = flat.triangles.Concat(new[] { 0, 0, 1 }).ToArray();
                    Wear(flat, plain);
                    break;
                case nameof(TransparentTriangleRemover):
                    var holes = avatar.Texture("Lace", 256, (x, y) => new Color32(200, 180, 160, (byte)(x < 128 ? 0 : 255)), i => { i.textureCompression = TextureImporterCompression.CompressedHQ; i.alphaIsTransparency = false; });
                    Wear(avatar.Panel("Waste", at, cells: 8), avatar.Material("Lace", holes, shader: "Hidden/lilToonCutout"));
                    break;
                case nameof(BlendShapeDeltaStripper):
                    var bare = avatar.Panel("Waste", at);
                    bare.tangents = null;
                    var up = bare.vertices.Select(v => Vector3.up * .1f).ToArray();
                    bare.AddBlendShapeFrame("Up", 100, up, null, up);
                    Wear(bare, plain);
                    break;
                case nameof(BlendShapeSharer):
                    var face = avatar.Panel("Waste", at, cells: 50);
                    foreach (string shape in new[] { "Smile", "Grin" }) TestAvatar.AddShape(face, shape, Vector3.back * .05f);
                    Wear(face, plain);
                    break;
                case nameof(CookieMerger):
                    foreach (string lamp in new[] { "Left lamp", "Right lamp" })
                    {
                        var light = avatar.Bone(lamp, avatar.Head, Vector3.up).gameObject.AddComponent<Light>();
                        light.type = LightType.Spot;
                        light.cookie = avatar.Texture(lamp, 64, (x, y) => TestAvatar.Picture(x, y, 64), i => { i.textureType = TextureImporterType.Cookie; i.wrapMode = TextureWrapMode.Clamp; });
                    }
                    break;
            }
        }

        private TestAvatar Dress()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            Material Paint(string name, string shader = "Standard") => avatar.Material(name, null, Color.gray, shader);
            // One shape that never moves, two that move together; a bone that never moves, one without weight; a value the shader never reads.
            var mesh = avatar.Panel("Body", new Vector3(0, 1, 0));
            foreach (string shape in new[] { "Still", "First", "Second" }) TestAvatar.AddShape(mesh, shape, (shape == "Second" ? Vector3.right : Vector3.up) * .1f);
            var ribbon = avatar.Bone("Ribbon", avatar.Head, new Vector3(.1f, .05f, 0));
            var stale = Paint("Stale");
            using (var saved = new SerializedObject(stale))
            {
                var values = saved.FindProperty("m_SavedProperties.m_Floats");
                values.arraySize++;
                values.GetArrayElementAtIndex(values.arraySize - 1).FindPropertyRelative("first").stringValue = "_NothingReadsThis";
                saved.ApplyModifiedPropertiesWithoutUndo();
            }
            var body = avatar.Skinned("Torso", mesh, new[] { avatar.Hips, ribbon, avatar.Bone("Dead", avatar.Head, new Vector3(.2f, .05f, 0)) },
                v => new BoneWeight { boneIndex0 = v.x > .1f ? 1 : 0, weight0 = 1 }, stale);
            body.SetBlendShapeWeight(0, 30);
            var up = AnimationCurve.Linear(0, 0, 1, 100);
            avatar.Slider("Both", (body.transform, typeof(SkinnedMeshRenderer), "blendShape.First", up), (body.transform, typeof(SkinnedMeshRenderer), "blendShape.Second", up));
            // A skirt that can be hidden.
            var skirt = avatar.Bone("Skirt", avatar.Hips, new Vector3(.2f, -.1f, .1f));
            var tip = avatar.Bone("Skirt tip", skirt, new Vector3(0, -.1f, 0));
            avatar.Bone("Skirt end", tip, new Vector3(0, -.1f, 0));
            var cloth = avatar.Skinned("Skirt mesh", avatar.Panel("Skirt", new Vector3(.2f, .6f, .1f), .2f), new[] { skirt, tip }, v => new BoneWeight { boneIndex0 = v.y < .6f ? 1 : 0, weight0 = 1 }, Paint("Skirt"));
            avatar.PhysBone(skirt);
            avatar.ToggleObject("Skirt", cloth.gameObject);
            // An unseen chain inside one with a lamp, whose PhysBone must ignore it once the inner PhysBone is gone.
            var lantern = avatar.Bone("Lantern", avatar.Hips, new Vector3(-.2f, 0, 0));
            avatar.Bone("Lamp", lantern, Vector3.down * .1f).gameObject.AddComponent<Light>();
            avatar.PhysBone(lantern);
            var lost = avatar.Bone("Lost", lantern, new Vector3(-.1f, 0, 0));
            avatar.Bone("Lost tip", lost, Vector3.down * .1f);
            avatar.PhysBone(lost);
            // Nested containers among objects that stay, and a mask that names them.
            var outer = avatar.Bone("Outer", avatar.Root.transform, Vector3.zero);
            avatar.Bone("Before", outer, Vector3.one * .1f).gameObject.AddComponent<Light>();
            var jacket = avatar.Plain("Jacket", avatar.Panel("Jacket", new Vector3(0, .7f, .3f)), avatar.Bone("Inner", outer, Vector3.zero), Paint("Cloth"));
            avatar.Bone("After", outer, Vector3.one * .2f).gameObject.AddComponent<Light>();
            avatar.ToggleObject("Jacket", jacket.gameObject);
            var paths = new[] { "Outer", "Outer/Inner", "Outer/Inner/Jacket" };
            var mask = new AvatarMask { transformCount = paths.Length };
            for (int i = 0; i < paths.Length; i++) { mask.SetTransformPath(i, paths[i]); mask.SetTransformActive(i, true); }
            avatar.Asset(mask, "Mask");
            var layers = avatar.Fx.layers;
            layers[layers.Length - 1].avatarMask = mask;
            avatar.Fx.layers = layers;
            // A bell on one bone, two studs that can be one mesh, and sparks.
            avatar.Skinned("Bell", avatar.Panel("Bell", new Vector3(0, 1.6f, 0), .3f), avatar.Head, Paint("Bell", "lilToon"));
            foreach (float x in new[] { -.5f, .5f }) avatar.Plain("Stud " + x, avatar.Panel("Stud " + x, new Vector3(x, .3f, 0), .1f), avatar.Root.transform, Paint("Stud", "lilToon"));
            // Two slots with one material below one a clip swaps, whose curve then gets another number.
            var felt = Paint("Felt");
            var hat = avatar.Plain("Hat", avatar.Join("Hat", avatar.Panel("Brim", new Vector3(0, 1.8f, 0), .1f), avatar.Panel("Band", new Vector3(0, 1.9f, 0), .1f), avatar.Panel("Top", new Vector3(0, 2, 0), .1f)),
                avatar.Root.transform, felt, felt, Paint("Red"));
            AnimationClip Top(string colour)
            {
                var clip = avatar.Clip("Top " + colour);
                AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve("Hat", typeof(MeshRenderer), "m_Materials.Array.data[2]"), new[] { new ObjectReferenceKeyframe { value = Paint(colour) } });
                return clip;
            }
            avatar.Toggle("Top", Top("Red"), Top("Blue"));
            foreach (var renderer in avatar.Root.GetComponentsInChildren<MeshRenderer>(true)) { renderer.lightProbeUsage = LightProbeUsage.Off; renderer.reflectionProbeUsage = ReflectionProbeUsage.Off; }
            avatar.Bone("Sparks", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<ParticleSystem>().GetComponent<ParticleSystemRenderer>().sharedMaterial = stale;
            return avatar;
        }

        // Every object, every value of its components, every curve and every path in a mask.
        private static List<string> Look(GameObject root, BuildContext context)
        {
            var look = new List<string>();
            foreach (var transform in root.GetComponentsInChildren<Transform>(true))
            {
                look.Add(transform.name + " " + transform.GetSiblingIndex() + " " + transform.gameObject.activeSelf);
                foreach (var component in transform.GetComponents<Component>()) look.AddRange(Values(component).Select(value => transform.name + " " + component.GetType().Name + component.GetInstanceID() + " " + value));
            }
            var now = AvatarAnalysis.Build(context);
            look.AddRange(now.Bindings.Select(b => "curve " + b.Curve.path + " " + b.Curve.type.Name + " " + b.Property + " " +
                (b.Values != null ? string.Join(",", b.Values.Select(v => v ? v.GetInstanceID() : 0)) : string.Join(",", b.FloatCurve.keys.Select(k => k.time + ":" + k.value)))).OrderBy(line => line, StringComparer.Ordinal));
            look.AddRange(now.MaskPaths.Select(m => "mask " + m.Path).OrderBy(line => line, StringComparer.Ordinal));
            return look;
        }

        // As saved: JSON leaves some out (a renderer's probe anchor). The controllers are written anew each time.
        private static IEnumerable<string> Values(Component component)
        {
            using (var serialized = new SerializedObject(component))
            {
                var field = serialized.GetIterator();
                while (field.Next(true))
                    if (!field.propertyPath.Contains("ontroller") && Value(field) is string value) yield return field.propertyPath + "=" + value;
            }
        }

        private static string Value(SerializedProperty field)
        {
            switch (field.propertyType)
            {
                case SerializedPropertyType.ObjectReference: return field.objectReferenceInstanceIDValue.ToString();
                case SerializedPropertyType.Float: return field.floatValue.ToString("R");
                case SerializedPropertyType.Integer:
                case SerializedPropertyType.ArraySize: return field.longValue.ToString();
                case SerializedPropertyType.Boolean: return field.boolValue.ToString();
                case SerializedPropertyType.String: return field.stringValue;
                case SerializedPropertyType.Enum: return field.intValue.ToString();
                default: return null;
            }
        }
    }
}
