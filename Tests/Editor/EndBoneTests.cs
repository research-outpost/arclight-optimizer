using System.Linq;
using NUnit.Framework;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.PhysBone.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // A chain's last bone is only a point to aim at; an Endpoint Position is that point without an object.
    internal sealed class EndBoneTests : AvatarTests
    {
        private static readonly Vector3 Down = new Vector3(0, -.1f, 0);

        // Three bones: the mesh hangs on the first two, the PhysBone on its own object.
        private static VRCPhysBone Tail(TestAvatar avatar, out Transform end, out SkinnedMeshRenderer mesh)
        {
            var tail = avatar.Bone("Tail", avatar.Hips, new Vector3(0, 0, -.1f));
            var middle = avatar.Bone("Tail middle", tail, Down);
            end = avatar.Bone("Tail end", middle, Down);
            mesh = avatar.Skinned("Tail mesh", avatar.Panel("Tail", new Vector3(0, .7f, -.1f), .2f), new[] { tail, middle },
                v => new BoneWeight { boneIndex0 = v.y < .7f ? 1 : 0, weight0 = 1 }, avatar.Material("Fur", avatar.Picture("Fur")));
            var bone = avatar.PhysBone(avatar.Bone("PhysBones", avatar.Root.transform, Vector3.zero));
            bone.rootTransform = tail;
            return bone;
        }

        // A second end beside the tail's, level with it when same.
        private static void Fin(TestAvatar avatar, bool same)
        {
            var fin = avatar.Bone("Fin", avatar.Hips.Find("Tail"), new Vector3(.1f, 0, 0));
            avatar.Bone("Fin end", fin, same ? Down : Down * 2);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AnEndBecomesAnEndpoint(bool twoBranches)
        {
            var avatar = NewAvatar();
            var bone = Tail(avatar, out _, out _);
            if (twoBranches)
            {
                Fin(avatar, same: true);
                bone.allowGrabbing = bone.allowPosing = VRCPhysBoneBase.AdvancedBool.False; // See AnEndStaysWhen.
            }
            var built = Same(avatar);
            Assert.AreEqual(Down, built.All<VRCPhysBone>().Single().endpointPosition);
            Assert.IsNull(built.Find("Tail end"));
            Assert.IsNull(built.Find("Fin end"));
            built.Says("Replaced " + (twoBranches ? "2 PhysBone end bones" : "1 PhysBone end bone") + " on 1 PhysBone");
        }

        // The charm is not part of the chain, so no end of it either.
        [Test]
        public void AnIgnoredBoneIsNoEnd()
        {
            var avatar = NewAvatar();
            var bone = Tail(avatar, out _, out _);
            var charm = avatar.Bone("Charm", avatar.Hips.Find("Tail"), new Vector3(.1f, 0, 0));
            charm.gameObject.AddComponent<Light>();
            bone.ignoreTransforms.Add(charm);
            var built = Same(avatar);
            Assert.AreEqual(Down, built.All<VRCPhysBone>().Single().endpointPosition);
            Assert.IsNull(built.Find("Tail end"));
            Assert.IsNotNull(built.Find("Charm"));
        }

        [TestCase("The chain has an endpoint")]
        [TestCase("A clip moves the endpoint")]
        [TestCase("A clip gives the chain another root")]
        [TestCase("The PhysBone is excluded")]
        [TestCase("Another PhysBone swings a part of the chain")]
        [TestCase("The chain forks at the end")]
        [TestCase("Another branch ends elsewhere")]
        [TestCase("Of two branches, all can be grabbed")]
        [TestCase("Of two branches, all can be posed")]
        [TestCase("Of two branches, some players can grab")]
        [TestCase("Of two branches, a clip lets players grab")]
        [TestCase("It is off")]
        [TestCase("It is turned")]
        [TestCase("It is stretched")]
        [TestCase("It is where its parent is")]
        [TestCase("It is below an excluded bone")]
        [TestCase("A light sits on it")]
        [TestCase("Something follows it")]
        [TestCase("A clip moves it")]
        [TestCase("A clip switches it")]
        [TestCase("The mesh hangs on it")]
        public void AnEndStaysWhen(string reason)
        {
            var avatar = NewAvatar();
            var bone = Tail(avatar, out var end, out var mesh);
            void Move(Component target, string property, float from, float to) => avatar.Toggle("Switch",
                avatar.Clip("Off", (target.transform, target.GetType(), property, TestAvatar.Still(from))), avatar.Clip("On", (target.transform, target.GetType(), property, TestAvatar.Still(to))));
            void Grab(VRCPhysBoneBase.AdvancedBool grab, VRCPhysBoneBase.AdvancedBool pose) { Fin(avatar, same: true); bone.allowGrabbing = grab; bone.allowPosing = pose; }
            switch (reason)
            {
                case "The chain has an endpoint": bone.endpointPosition = Down / 2; break;
                case "A clip moves the endpoint": Move(bone, "endpointPosition.y", 0, -.05f); break;
                // Without a root it starts at the PhysBone's own object, which has no end, so an endpoint would be one more bone.
                case "A clip gives the chain another root": avatar.Toggle("Switch", avatar.Clip("Off"), BoneMergerTests.Swap(avatar, bone, "rootTransform", null)); break;
                case "The PhysBone is excluded": avatar.Settings.exclude.Add(bone.transform); break;
                case "Another PhysBone swings a part of the chain":
                    bone.ignoreOtherPhysBones = false;
                    avatar.PhysBone(avatar.Bone("More PhysBones", avatar.Root.transform, Vector3.zero)).rootTransform = end.parent;
                    break;
                case "The chain forks at the end": avatar.Bone("Tail end 2", end.parent, Down); break;
                case "Another branch ends elsewhere": Fin(avatar, same: false); break;
                // A grab names a bone by its place in the chain, and the second branch comes after the first one's end.
                case "Of two branches, all can be grabbed": Grab(VRCPhysBoneBase.AdvancedBool.True, VRCPhysBoneBase.AdvancedBool.False); break;
                case "Of two branches, all can be posed": Grab(VRCPhysBoneBase.AdvancedBool.False, VRCPhysBoneBase.AdvancedBool.True); break;
                case "Of two branches, some players can grab": Grab(VRCPhysBoneBase.AdvancedBool.Other, VRCPhysBoneBase.AdvancedBool.False); break;
                case "Of two branches, a clip lets players grab": Grab(VRCPhysBoneBase.AdvancedBool.False, VRCPhysBoneBase.AdvancedBool.False); Move(bone, "allowGrabbing", 0, 1); break;
                case "It is off": end.gameObject.SetActive(false); break;
                case "It is turned": end.localRotation = Quaternion.Euler(10, 0, 0); break;
                case "It is stretched": end.localScale = Vector3.one * 2; break;
                case "It is where its parent is": end.localPosition = Vector3.zero; break;
                case "It is below an excluded bone": avatar.Settings.exclude.Add(end.parent); break; // The list names the parent, so nothing else keeps the end.
                case "A light sits on it": end.gameObject.AddComponent<Light>(); break;
                case "Something follows it": BoneMergerTests.Follower(avatar, end); break;
                case "A clip moves it": Move(end, "m_LocalPosition.y", -.1f, -.2f); break;
                case "A clip switches it": avatar.ToggleObject("Switch", end.gameObject, start: true); break;
                case "The mesh hangs on it": mesh.bones = new[] { mesh.bones[0], end }; mesh.sharedMesh.bindposes = mesh.bones.Select(b => b.worldToLocalMatrix).ToArray(); break;
                default: Assert.Fail(reason); break;
            }
            var endpoint = bone.endpointPosition;
            var built = Same(avatar);
            Assert.IsNotNull(built.Find("Tail end"));
            Assert.AreEqual(endpoint, built.Find("PhysBones").GetComponent<VRCPhysBone>().endpointPosition);
        }
    }
}
