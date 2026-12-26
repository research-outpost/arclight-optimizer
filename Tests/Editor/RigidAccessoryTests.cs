using System;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.Constraint.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // A mesh that follows one bone becomes a plain mesh under it, but only where a new object under a bone is harmless and the shader draws the same
    // from there.
    internal sealed class RigidAccessoryTests : AvatarTests
    {
        private static readonly Vector3 Place = new Vector3(0, 1.1f, 0);

        private static SkinnedMeshRenderer Bell(TestAvatar avatar, Transform bone, Vector3? place = null, params (string Name, Vector4 Value)[] settings)
        {
            var material = avatar.Material("Bell", avatar.Picture("Bell"), shader: "lilToon");
            foreach (var (name, value) in settings)
                if (material.shader.GetPropertyType(material.shader.FindPropertyIndex(name)) == UnityEngine.Rendering.ShaderPropertyType.Vector) material.SetVector(name, value);
                else material.SetFloat(name, value.x);
            EditorUtility.SetDirty(material);
            return avatar.Skinned("Bell", avatar.Panel("Bell", place ?? Place, .3f), bone, material);
        }

        [TestCase(true)]
        [TestCase(false)] // An avatar that is switched off in the scene.
        public void ABellOnABoneNeedsNoSkinning(bool active)
        {
            var avatar = NewAvatar();
            Bell(avatar, avatar.Head);
            Assert.IsEmpty(Same(avatar, active: active).Skinned);
        }

        // An impostor leaves out what is listed; under the bone the bell would be another object.
        [TestCase("Bell", 1)]
        [TestCase("Head", 1)]
        [TestCase("Hat", 0)]
        public void ABellLeftOutOfTheImpostorStaysWhereItIs(string listed, int skinned)
        {
            var avatar = NewAvatar();
            var bell = Bell(avatar, avatar.Head);
            avatar.Root.AddComponent<VRCImpostorSettings>().transformsToIgnore = new[] { listed == "Bell" ? bell.transform : listed == "Head" ? avatar.Head : avatar.Bone("Hat", avatar.Head, Vector3.zero) };
            Assert.AreEqual(skinned, Same(avatar).Skinned.Length);
        }

        // An impostor's list references objects, so what it names stays, even a bone that never moves.
        [Test]
        public void ABoneTheImpostorSettingsNameStays()
        {
            var avatar = NewAvatar();
            var tip = avatar.Bone("Tip", avatar.Head, Vector3.up * .1f);
            avatar.Skinned("Hood", avatar.Panel("Hood", Place), new[] { avatar.Head, tip }, v => new BoneWeight { boneIndex0 = v.y > 1.1f ? 1 : 0, weight0 = 1 }, avatar.Material("Hood"));
            var empty = avatar.Bone("Empty", avatar.Root.transform, Vector3.zero);
            avatar.Root.AddComponent<VRCImpostorSettings>().transformsToIgnore = new[] { tip, empty };
            CollectionAssert.AreEqual(new[] { "Tip", "Empty" }, Same(avatar).All<VRCImpostorSettings>().Single().transformsToIgnore.Select(t => t ? t.name : null));
        }

        // In the bone's space Mesh Compression would round it anew.
        [TestCase(true)]
        [TestCase(false)] // The bone's space is the mesh's own.
        public void ACompressedBellIsNotRoundedAgain(bool moved)
        {
            var avatar = NewAvatar();
            var bell = Bell(avatar, moved ? avatar.Head : avatar.Bone("Middle", avatar.Root.transform, Vector3.zero));
            bell.sharedMesh = VertexDataTests.Compressed(bell.sharedMesh);
            var built = Same(avatar);
            Assert.IsEmpty(built.Skinned);
            Assert.AreEqual(ModelImporterMeshCompression.Off, MeshUtility.GetMeshCompression(built.Meshes.Single()));
        }

        // A PhysBone counts the children of every bone in its chain: with one child a bone swings, with two it stands still.
        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void ABoneThatSwingsGetsNoNewChild(int at)
        {
            var avatar = NewAvatar();
            var chain = Tail(avatar);
            Bell(avatar, chain[at]);
            var built = Same(avatar);
            foreach (var bone in chain) Assert.AreEqual(bone.childCount, built.Find(bone.name).childCount, bone.name);
        }

        // The new object under the root bone would only hold the place where the light is measured.
        [Test]
        public void ARootBoneThatSwingsGetsNoNewChild()
        {
            var avatar = NewAvatar();
            var chain = Tail(avatar);
            Bell(avatar, avatar.Head).rootBone = chain[1];
            Assert.AreEqual(1, Same(avatar).Find(chain[1].name).childCount);
        }

        private static Transform[] Tail(TestAvatar avatar)
        {
            var tail = avatar.Bone("Tail", avatar.Hips, new Vector3(0, .1f, -.1f));
            var middle = avatar.Bone("Tail middle", tail, new Vector3(0, .1f, -.1f));
            var tip = avatar.Bone("Tail tip", middle, new Vector3(0, .1f, -.1f));
            tip.localRotation = Quaternion.Euler(10, 0, 0); // So that no endpoint takes its place.
            avatar.PhysBone(tail);
            return new[] { tail, middle, tip };
        }

        // Its only toggle is in a layer that never plays, which goes; so does the empty "Outfits" object, and with it what the passes knew about that
        // toggle.
        [Test]
        public void AMeshThatNeverShowsStaysHidden()
        {
            var avatar = NewAvatar();
            avatar.Settings.keepMmdShapes = false; // It would keep the first three FX layers, also one that never plays.
            avatar.ToggleObject("Bell", Bell(avatar, avatar.Head).gameObject);
            var layers = avatar.Fx.layers;
            layers[layers.Length - 1].defaultWeight = 0;
            avatar.Fx.layers = layers;
            var outfits = avatar.Bone("Outfits", avatar.Root.transform, Vector3.zero);
            avatar.Plain("Jacket", avatar.Panel("Jacket", new Vector3(0, .7f, 0)), outfits, avatar.Material("Cloth", avatar.Picture("Cloth")));
            Assert.IsNull(Same(avatar).Find("Outfits"), "The container stayed, so this proves nothing.");
        }

        // lilToon settings that read the object's place and facing, on a bone that turns away from the root bone.
        [TestCase("light direction")]
        [TestCase("moving vertices")]
        [TestCase("distance")]
        public void AShaderThatReadsTheObjectKeepsItsObject(string setting)
        {
            var avatar = NewAvatar();
            var place = new Vector3(0, 1.1f, -.5f);
            var bone = avatar.Bone("Charm", avatar.Head, new Vector3(0, -.3f, -.6f));
            var settings =
                setting == "light direction" ? new[] { ("_UseShadow", Vector4.one), ("_LightDirectionOverride", new Vector4(-100, 0, 20, 1)) }
                : setting == "moving vertices" ? new[] { ("_UseAudioLink", Vector4.one), ("_AudioLink2Vertex", Vector4.one), ("_AudioLinkVertexStrength", new Vector4(.2f, 0, 0, 0)), ("_AudioLinkDefaultValue", new Vector4(1, 0, 0, 0)) }
                : new[] { ("_DistanceFadeMode", Vector4.one), ("_DistanceFade", new Vector4(5.2f, 5.5f, 1, 0)) };
            Bell(avatar, bone, place, settings);
            avatar.Slider("Turn", (bone, typeof(Transform), "localEulerAnglesRaw.y", AnimationCurve.Linear(0, 0, 1, 40)));
            Same(avatar);
        }

        // Plain and skinned meshes light differently once their bone is stretched.
        [Test]
        public void ABoneAConstraintElsewhereStretchesKeepsItsMesh()
        {
            var avatar = NewAvatar();
            var bone = avatar.Bone("Charm", avatar.Head, Vector3.zero);
            Bell(avatar, bone);
            var constraint = avatar.Bone("Constraints", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<VRCScaleConstraint>();
            constraint.TargetTransform = bone;
            constraint.Sources.Add(new VRCConstraintSource(avatar.Hips, 1));
            Assert.AreEqual(1, Same(avatar).Skinned.Length);
        }

        // Unity flips the faces of a skinned mesh when its root bone is mirrored; a plain mesh only knows its own bone.
        [TestCase(-1, 1)]
        [TestCase(1, 0)] // The same root bone, not mirrored.
        public void AMirroredRootBoneKeepsItsMesh(float x, int skinned)
        {
            var avatar = NewAvatar();
            var mirror = avatar.Bone("Mirror", avatar.Hips, Vector3.zero);
            mirror.localScale = new Vector3(x, 1, 1);
            var bell = Bell(avatar, avatar.Head);
            bell.rootBone = mirror;
            bell.probeAnchor = avatar.Head; // Without one the light is measured below the root bone, which must not be scaled then.
            Assert.AreEqual(skinned, Same(avatar).Skinned.Length);
        }

        [TestCase(-1, 1)]
        [TestCase(.2f, 0)] // Only smaller.
        public void AClipThatMirrorsTheRootBoneKeepsTheMesh(float end, int skinned)
        {
            var avatar = NewAvatar();
            var mirror = avatar.Bone("Mirror", avatar.Hips, Vector3.zero);
            var bell = Bell(avatar, avatar.Head);
            bell.rootBone = mirror;
            bell.probeAnchor = avatar.Head;
            avatar.Slider("Flip", (mirror, typeof(Transform), "m_LocalScale.x", AnimationCurve.Linear(0, 1, 1, end)),
                (mirror, typeof(Transform), "m_LocalScale.y", AnimationCurve.Constant(0, 1, 1)), (mirror, typeof(Transform), "m_LocalScale.z", AnimationCurve.Constant(0, 1, 1)));
            Assert.AreEqual(skinned, Same(avatar).Skinned.Length);
        }

        // An optimizer that merges skinned meshes later leaves plain ones apart, unless told otherwise.
        [Test]
        public void AMeshALaterMergeCanTakeStaysSkinned()
        {
            var optimizer = TypeCache.GetTypesDerivedFrom<MonoBehaviour>().FirstOrDefault(t => t.Name == "d4rkAvatarOptimizer");
            if (optimizer == null) Assert.Ignore("No other optimizer is installed.");
            var avatar = NewAvatar();
            Bell(avatar, avatar.Head);
            avatar.Root.AddComponent(optimizer);
            Assert.AreEqual(1, Build(avatar).Skinned.Length);
        }
    }
}
