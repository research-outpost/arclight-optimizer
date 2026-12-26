using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Dynamics.PhysBone.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // A PhysBone on the avatar's own bones rests while the outfit it swings is hidden. The observer asks for it only while something it
    // moves is shown.
    internal sealed class HiddenPhysBoneTests : AvatarTests
    {
        private static VRCPhysBone Skirt(TestAvatar avatar, out SkinnedMeshRenderer mesh, string name = "Skirt", float x = 0)
        {
            var root = avatar.Bone(name, avatar.Hips, new Vector3(x, -.1f, .1f));
            var tip = avatar.Bone(name + " tip", root, new Vector3(0, -.1f, 0));
            mesh = avatar.Skinned(name + " mesh", avatar.Panel(name, new Vector3(x, .6f, .1f), .2f), new[] { root, tip },
                v => new BoneWeight { boneIndex0 = v.y < .6f ? 1 : 0, weight0 = 1 }, avatar.Material(name, avatar.Picture(name)));
            return avatar.PhysBone(root);
        }

        private static AnimationClip Clip(TestAvatar avatar, string name, Component target, string property, AnimationCurve curve) =>
            avatar.Clip(name, (target.transform, property == "m_IsActive" ? typeof(GameObject) : target.GetType(), property, curve));

        private static float[] Written(Built built) => built.Fx.animationClips.Distinct()
            .SelectMany(c => AnimationUtility.GetCurveBindings(c).Where(b => b.type == typeof(VRCPhysBone) && b.propertyName == "m_Enabled").Select(b => AnimationUtility.GetEditorCurve(c, b)[0].value))
            .Distinct().OrderBy(v => v).ToArray();

        [TestCase("m_IsActive", false)]
        [TestCase("m_IsActive", true)]
        [TestCase("m_Enabled", false)]
        [TestCase("m_Enabled", true)]
        public void APhysBoneRestsWithWhatItSwings(string property, bool start)
        {
            var avatar = NewAvatar();
            Skirt(avatar, out var mesh);
            if (property == "m_IsActive") mesh.gameObject.SetActive(start); else mesh.enabled = start;
            avatar.Toggle("Skirt", Clip(avatar, "Off", mesh, property, TestAvatar.Still(0)), Clip(avatar, "On", mesh, property, TestAvatar.Still(1)), start);
            var built = Same(avatar);
            Assert.AreEqual(start, built.All<VRCPhysBone>().Single().enabled);
            CollectionAssert.AreEqual(new[] { 0f, 1f }, Written(built));
            built.Says("Turned off 1 PhysBone while");
        }

        // Two meshes on one switch: they are on and off together, or each by itself.
        [TestCase(true)]
        [TestCase(false)]
        public void TwoRenderersCountAsOneOnlyOnOneSwitch(bool together)
        {
            var avatar = NewAvatar();
            var bone = Skirt(avatar, out var mesh);
            var lace = avatar.Skinned("Lace", avatar.Panel("Lace", new Vector3(0, .5f, .12f), .1f), bone.transform.GetChild(0), avatar.Material("Lace", null, Color.white, "Unlit/Transparent")); // Never one mesh with the skirt.
            mesh.enabled = lace.enabled = false;
            (Transform, System.Type, string, AnimationCurve) Enabled(Component c, float value) => (c.transform, typeof(SkinnedMeshRenderer), "m_Enabled", TestAvatar.Still(value));
            if (together) avatar.Toggle("Skirt", avatar.Clip("Off", Enabled(mesh, 0), Enabled(lace, 0)), avatar.Clip("On", Enabled(mesh, 1), Enabled(lace, 1)));
            else
            {
                avatar.Toggle("Skirt", avatar.Clip("Off", Enabled(mesh, 0)), avatar.Clip("On", Enabled(mesh, 1)));
                avatar.Toggle("Lace", avatar.Clip("Lace off", Enabled(lace, 0)), avatar.Clip("Lace on", Enabled(lace, 1)));
            }
            Assert.AreEqual(!together, Same(avatar).All<VRCPhysBone>().Single().enabled);
        }

        [TestCase("It tells the animator how it moves")]
        [TestCase("A clip switches it")]
        [TestCase("A light swings with it")]
        [TestCase("Something follows it")]
        [TestCase("Another mesh swings with it")]
        [TestCase("It is part of the outfit")]
        [TestCase("The switch fades")]
        [TestCase("Its object has another PhysBone")]
        [TestCase("Its path names another object first")]
        [TestCase("It is excluded")]
        [TestCase("An Udon gadget may switch it")]
        [TestCase("Its gravity fades at rest")]
        [TestCase("Its upward pull fades at rest")]
        [TestCase("A clip gives it gravity")]
        [TestCase("A clip gives it falloff")]
        public void APhysBoneNeverRestsWhen(string reason)
        {
            var avatar = NewAvatar();
            if (reason == "Its path names another object first") avatar.Bone("Skirt", avatar.Hips, Vector3.zero).gameObject.AddComponent<Light>();
            var bone = Skirt(avatar, out var mesh);
            var tip = bone.transform.GetChild(0);
            switch (reason)
            {
                case "It tells the animator how it moves": bone.parameter = "Skirt bone"; avatar.Parameter("Skirt bone_Angle", AnimatorControllerParameterType.Float); break;
                case "A clip switches it": avatar.Toggle("Stiff", Clip(avatar, "Loose", bone, "m_Enabled", TestAvatar.Still(1)), Clip(avatar, "Stiff", bone, "m_Enabled", TestAvatar.Still(0))); break;
                case "A light swings with it": tip.gameObject.AddComponent<Light>(); break;
                case "Something follows it": BoneMergerTests.Follower(avatar, tip); break;
                case "Another mesh swings with it": avatar.Skinned("Keys", avatar.Panel("Keys", new Vector3(.3f, .6f, .1f), .1f), tip, avatar.Material("Keys", null, Color.yellow)); break;
                case "It is part of the outfit":
                    var inside = avatar.PhysBone(avatar.Bone("PhysBones", mesh.transform, Vector3.zero));
                    inside.rootTransform = bone.transform;
                    Object.DestroyImmediate(bone);
                    break;
                case "Its object has another PhysBone":
                    // In the outfit's place: each swings a skirt of its own, and a curve reaches only the first.
                    var second = Skirt(avatar, out var other, "Apron", .3f);
                    avatar.PhysBone(bone.transform).rootTransform = second.transform;
                    Object.DestroyImmediate(second);
                    avatar.ToggleObject("Apron", other.gameObject);
                    break;
                case "It is excluded": avatar.Settings.exclude.Add(bone.transform); break;
                case "Its gravity fades at rest": bone.gravity = .3f; bone.gravityFalloff = .5f; break;
                case "Its upward pull fades at rest": bone.gravity = -.3f; bone.gravityFalloff = 1; break;
                case "A clip gives it gravity": bone.gravityFalloff = 1; avatar.Toggle("Heavy", Clip(avatar, "Light", bone, "gravity", TestAvatar.Still(0)), Clip(avatar, "Heavy", bone, "gravity", TestAvatar.Still(.3f))); break;
                case "A clip gives it falloff": bone.gravity = .3f; avatar.Toggle("Soft", Clip(avatar, "Hard", bone, "gravityFalloff", TestAvatar.Still(0)), Clip(avatar, "Soft", bone, "gravityFalloff", TestAvatar.Still(1))); break;
                case "An Udon gadget may switch it": avatar.Head.gameObject.AddComponent<UdonGadget>(); break;
            }
            mesh.gameObject.SetActive(false);
            avatar.Toggle("Skirt", Clip(avatar, "Off", mesh, "m_IsActive", TestAvatar.Still(0)),
                Clip(avatar, "On", mesh, "m_IsActive", reason == "The switch fades" ? AnimationCurve.Linear(0, 0, 1 / 60f, 1) : TestAvatar.Still(1)));
            var built = Same(avatar);
            Assert.IsTrue(built.All<VRCPhysBone>().All(b => b.enabled));
            built.DoesNotSay("while the");
        }

        // The rest direction counts only where gravity and its falloff meet.
        [TestCase(.3f, 0)]
        [TestCase(0, 1)]
        public void APhysBoneWithOnlyOneOfGravityAndFalloffRests(float gravity, float falloff)
        {
            var avatar = NewAvatar();
            var bone = Skirt(avatar, out var mesh);
            bone.gravity = gravity;
            bone.gravityFalloff = falloff;
            avatar.ToggleObject("Skirt", mesh.gameObject);
            mesh.gameObject.SetActive(false);
            Build(avatar).Says("Turned off 1 PhysBone while");
        }

        // Known by its name, as the real ones are.
        internal sealed class UdonGadget : MonoBehaviour { }

        // Particles start from a hidden mesh too, so its chain has to swing on.
        [TestCase("m_IsActive", false, true)]
        [TestCase("m_Enabled", false, true)]
        [TestCase("m_IsActive", true, false)] // These are hidden with it.
        public void AMeshThatEmitsParticlesKeepsItsPhysBone(string property, bool inside, bool enabled)
        {
            var avatar = NewAvatar();
            Skirt(avatar, out var mesh);
            if (property == "m_IsActive") mesh.gameObject.SetActive(false); else mesh.enabled = false;
            avatar.Toggle("Skirt", Clip(avatar, "Off", mesh, property, TestAvatar.Still(0)), Clip(avatar, "On", mesh, property, TestAvatar.Still(1)), false);
            var sparks = avatar.Bone("Sparks", inside ? mesh.transform : avatar.Root.transform, Vector3.zero).gameObject.AddComponent<ParticleSystem>();
            sparks.GetComponent<ParticleSystemRenderer>().sharedMaterial = avatar.Material("Spark", null, Color.yellow);
            var shape = sparks.shape;
            shape.shapeType = ParticleSystemShapeType.SkinnedMeshRenderer;
            shape.skinnedMeshRenderer = mesh;
            Assert.AreEqual(enabled, Build(avatar).All<VRCPhysBone>().Single().enabled);
        }
    }
}
