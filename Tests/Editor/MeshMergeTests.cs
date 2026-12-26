using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using nadena.dev.ndmf;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Rendering;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDKBase.Validation.Performance;
using VRC.SDKBase.Validation.Performance.Stats;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Which meshes become one, without a visible difference. Every test counts the renderers: one that merges nothing proves nothing.
    internal sealed class MeshMergeTests : AvatarTests
    {
        private static readonly Vector3 Left = new Vector3(-.3f, 1, 0), Right = new Vector3(.3f, 1, 0), Top = new Vector3(0, 1.5f, 0);

        // Needs two bones, so it stays skinned.
        private static SkinnedMeshRenderer Cloth(TestAvatar avatar, string name, Vector3 at, Material material, Transform root = null, Mesh mesh = null)
        {
            var renderer = avatar.Skinned(name, mesh ? mesh : avatar.Panel(name, at), new[] { avatar.Hips, avatar.Head },
                v => v.y > at.y ? new BoneWeight { boneIndex0 = 1, weight0 = 1 } : new BoneWeight { boneIndex0 = 0, weight0 = 1 }, material);
            if (root) renderer.rootBone = root;
            return renderer;
        }

        private static void Shape(SkinnedMeshRenderer renderer, string name, Vector3 move)
        {
            TestAvatar.AddShape(renderer.sharedMesh, name, move);
            EditorUtility.SetDirty(renderer.sharedMesh);
        }

        private static AnimationClip Swap(TestAvatar avatar, string name, Renderer target, int slot, Material material)
        {
            var clip = new AnimationClip();
            AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve(avatar.PathOf(target.transform), target.GetType(), "m_Materials.Array.data[" + slot + "]"),
                new[] { new ObjectReferenceKeyframe { time = 0, value = material } });
            return avatar.Asset(clip, name);
        }

        private static int Renderers(Built built) => built.All<Renderer>().Length;

        private static Renderer Drawing(Built built, string material) => built.All<Renderer>().Single(r => r.sharedMaterials.Any(m => m.name.StartsWith(material, StringComparison.Ordinal)));

        // --- What the merged mesh keeps ---

        [Test]
        public void AMeshThatFollowsNoBoneStaysApart()
        {
            var avatar = NewAvatar();
            avatar.Humanoid(); // Gives the meshes a shared lighting point, without which they stay apart anyway.
            var skin = avatar.Material("Skin", null, Color.gray);
            Cloth(avatar, "Coat", Left, skin);
            var pin = avatar.Skinned("Pin", avatar.Panel("Pin", Right), avatar.Hips, skin);
            pin.sharedMesh.boneWeights = null;
            pin.sharedMesh.bindposes = Array.Empty<Matrix4x4>();
            pin.bones = Array.Empty<Transform>();
            pin.rootBone = null;
            Shape(pin, "Size", new Vector3(0, .1f, 0));
            avatar.Slider("Size", (pin.transform, typeof(SkinnedMeshRenderer), "blendShape.Size", AnimationCurve.Linear(0, 0, 1, 100)));
            Assert.AreEqual(2, Renderers(Same(avatar)));
        }

        // An empty entry in the bone list is harmless when no vertex follows it.
        [TestCase(false, 1)]
        [TestCase(true, 2)]
        public void ADeletedBoneKeepsAMeshApartOnlyWhenAVertexUsesIt(bool used, int renderers)
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            Cloth(avatar, "Coat", Left, skin);
            var gone = avatar.Bone("Gone", avatar.Hips, Vector3.zero);
            avatar.Skinned("Shirt", avatar.Panel("Shirt", Right), new[] { gone, avatar.Hips, avatar.Head },
                v => new BoneWeight { boneIndex0 = v.y > 1 ? 2 : 1, weight0 = used ? .75f : 1, boneIndex1 = 0, weight1 = used ? .25f : 0 }, skin);
            UnityEngine.Object.DestroyImmediate(gone.gameObject);
            Assert.AreEqual(renderers, Renderers(used ? Build(avatar) : Same(avatar)));
        }

        // A Materials list shortened by hand hides the last part of a mesh.
        [Test]
        public void APartWithoutAMaterialStaysHiddenAfterAMerge()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            Cloth(avatar, "Coat", Left, skin);
            Cloth(avatar, "Shirt", Right, skin, mesh: avatar.Join("Shirt", avatar.Panel("Shown", Right), avatar.Panel("Hidden", Top)));
            Assert.AreEqual(1, Renderers(Same(avatar)));
        }

        // Unity reads the value an animated property returns to from slot 0 only: its mesh must keep that slot.
        [Test]
        public void AnAnimatedPropertyReturnsToItsMaterialsValue()
        {
            var avatar = NewAvatar();
            Cloth(avatar, "Coat", Left, avatar.Material("Plain", avatar.Picture("Plain"), shader: "Unlit/Texture"));
            var shirt = Cloth(avatar, "Shirt", Right, avatar.Material("Dyed", null, Color.red));
            var kind = typeof(SkinnedMeshRenderer);
            avatar.Toggle("Dye", avatar.Clip("Off"), avatar.Clip("On",
                (shirt.transform, kind, "material._Color.r", TestAvatar.Still(0)), (shirt.transform, kind, "material._Color.g", TestAvatar.Still(0)),
                (shirt.transform, kind, "material._Color.b", TestAvatar.Still(1)), (shirt.transform, kind, "material._Color.a", TestAvatar.Still(1))), writeDefaults: true);
            Assert.AreEqual(1, Renderers(Same(avatar)));
        }

        // Both materials have a tiling, and a curve on a renderer reaches every material it draws.
        [Test]
        public void AnAnimatedTilingReachesNoOtherMesh()
        {
            var avatar = NewAvatar();
            var picture = avatar.Picture("Cloth");
            Cloth(avatar, "Coat", Left, avatar.Material("Coat", picture));
            var shirt = Cloth(avatar, "Shirt", Right, avatar.Material("Shirt", picture, Color.gray));
            avatar.Slider("Scroll", (shirt.transform, typeof(SkinnedMeshRenderer), "material._MainTex_ST.z", AnimationCurve.Linear(0, 0, 1, .5f)));
            Same(avatar);
        }

        // A clip left from an older version of the outfit swaps a slot the coat does not have.
        [Test]
        public void ASwapOfASlotTheMeshDoesNotHaveStillDoesNothing()
        {
            var avatar = NewAvatar();
            Material skin = avatar.Material("Skin", null, Color.gray), red = avatar.Material("Red", null, Color.red);
            var coat = Cloth(avatar, "Coat", Left, skin);
            Cloth(avatar, "Shirt", Right, avatar.Material("Blue", null, Color.blue));
            avatar.Toggle("Dye", Swap(avatar, "Off", coat, 1, skin), Swap(avatar, "On", coat, 1, red));
            Same(avatar);
        }

        // Unity plays a path on the first object of that name, here a coat that is no part of the merge.
        [Test]
        public void ACurveDoesNotMoveToAPathOfTwoObjects()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            Cloth(avatar, "Coat", Top, avatar.Material("Glass", avatar.Picture("Glass"), shader: "Unlit/Transparent"));
            Cloth(avatar, "Coat", Left, skin);
            var shirt = Cloth(avatar, "Shirt", Right, skin);
            Shape(shirt, "Long", new Vector3(0, -.2f, 0));
            avatar.Slider("Long", (shirt.transform, typeof(SkinnedMeshRenderer), "blendShape.Long", AnimationCurve.Linear(0, 0, 1, 100)));
            Same(avatar);
        }

        // VRChat finds the shapes by name on the meshes the descriptor lists.
        [Test]
        public void AFaceTrackingMeshKeepsItsPlaceAndItsShapes()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            var beard = Cloth(avatar, "Beard", Left, skin);
            Shape(beard, "JawOpen", new Vector3(0, .05f, 0));
            avatar.Slider("Beard", (beard.transform, typeof(SkinnedMeshRenderer), "blendShape.JawOpen", AnimationCurve.Linear(0, 0, 1, 100)));
            var face = Cloth(avatar, "Face", Right, skin);
            Shape(face, "JawOpen", new Vector3(0, -.1f, 0));
            avatar.Descriptor.enableFaceTracking = true;
            avatar.Descriptor.faceTrackingMeshes = new List<SkinnedMeshRenderer> { face };
            var behaviour = new VRCAvatarDescriptor.FaceTrackingParameterBehavior { targetMode = VRCAvatarDescriptor.ParameterBehaviorTargetMode.ApplyToBlendshape, targetBlendshapeName = "JawOpen" };
            avatar.Descriptor.faceTrackingParameterBehaviors = new List<VRCAvatarDescriptor.FaceTrackingParameterBehavior> { behaviour };

            var built = Same(avatar);

            Assert.AreEqual(1, Renderers(built));
            var listed = built.Root.GetComponent<VRCAvatarDescriptor>().faceTrackingMeshes.Single();
            Assert.IsTrue(listed, "The listed mesh is gone.");
            var mesh = listed.sharedMesh;
            var deltas = new Vector3[mesh.vertexCount];
            mesh.GetBlendShapeFrameVertices(mesh.GetBlendShapeIndex("JawOpen"), 0, deltas, null, null);
            var positions = mesh.vertices;
            Assert.IsTrue(Enumerable.Range(0, deltas.Length).All(i => deltas[i].y < 0 == positions[i].x > 0 && deltas[i].y <= 0), "JawOpen moves something other than the face.");
        }

        // The lip sync names a shape its mesh lacks and the mesh it merges with has. The root "Body" always hosts.
        [TestCase("Body", "Coat")]
        [TestCase("Coat", "Body")]
        public void AShapeOfAnotherMeshDoesNotStartToSpeak(string speaks, string has)
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var skin = avatar.Material("Skin", null, Color.gray);
            var both = new[] { Cloth(avatar, "Body", Left, skin), Cloth(avatar, "Coat", Right, skin) };
            var other = both.Single(r => r.name == has);
            Shape(other, "Speak", new Vector3(0, .1f, 0));
            avatar.Slider("Move", (other.transform, typeof(SkinnedMeshRenderer), "blendShape.Speak", AnimationCurve.Linear(0, 0, 1, 100)));
            avatar.Descriptor.lipSync = VRC.SDKBase.VRC_AvatarDescriptor.LipSyncStyle.VisemeBlendShape;
            avatar.Descriptor.VisemeSkinnedMesh = both.Single(r => r.name == speaks);
            avatar.Descriptor.VisemeBlendShapes = Enumerable.Repeat("Speak", 15).ToArray();

            var built = Same(avatar);

            Assert.AreEqual(1, Renderers(built));
            var descriptor = built.Root.GetComponent<VRCAvatarDescriptor>();
            Assert.AreEqual(1, descriptor.VisemeSkinnedMesh.sharedMesh.blendShapeCount);
            Assert.AreEqual(-1, descriptor.VisemeSkinnedMesh.sharedMesh.GetBlendShapeIndex(descriptor.VisemeBlendShapes[0]));
        }

        // --- Different root bones ---

        // A mesh's culling box hangs on its root bone. In first person VRChat shrinks the wearer's head away, and with it every box under it; when
        // the wearer bends, a head and what is on it leave a box on the Hips.
        [TestCase("Accessory")]
        [TestCase("Necklace")]
        public void ClothesMergedWithAMeshOnTheHeadStayVisible(string name)
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var skin = avatar.Material("Skin", null, Color.gray);
            var hair = Cloth(avatar, name, Top, skin, avatar.Head);
            hair.localBounds = new Bounds(new Vector3(0, .1f, 0), Vector3.one * .4f);
            Cloth(avatar, "Jacket", Left, skin).localBounds = new Bounds(new Vector3(0, .2f, 0), Vector3.one * .8f);
            var built = Same(avatar);
            var merged = built.Skinned.Single();
            Assert.AreEqual("Hips", merged.rootBone.name);
            AssertHolds(merged, hair.localBounds, built.Find("Head"), built.Find("Chest"));
        }

        // Only what hangs on the stretched head can get longer: the merged box costs the avatar no rank.
        [Test]
        public void HairOnAStretchedHeadMerges()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            avatar.Head.localScale = new Vector3(1, 2.5f, 1);
            var skin = avatar.Material("Skin", null, Color.gray);
            var hair = Cloth(avatar, "Necklace", Top, skin, avatar.Head);
            hair.localBounds = new Bounds(new Vector3(0, .04f, 0), new Vector3(.4f, .16f, .1f));
            Cloth(avatar, "Jacket", Left, skin);
            var built = Same(avatar);
            AssertHolds(built.Skinned.Single(), hair.localBounds, built.Find("Head"), built.Find("Chest"));
        }

        // The box hangs on one hand. When that stretched arm turns, the box is squashed; when the other does, its sword reaches farther. The kite is
        // beyond every rank limit, so none keeps the two apart.
        [Test]
        public void SwordsInTwoStretchedArmsStayVisible()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            avatar.Plain("Kite", avatar.Panel("Kite", new Vector3(0, 40, 0)), avatar.Root.transform, avatar.Material("Paper")).receiveShadows = false;
            var steel = avatar.Material("Steel", null, Color.gray);
            var bones = avatar.Root.GetComponentsInChildren<Transform>().ToDictionary(t => t.name);
            foreach (var (side, x) in new[] { ("Left", -.6f), ("Right", .6f) })
            {
                bones[side + "UpperArm"].localScale = new Vector3(1, 3, 1);
                var hand = bones[side + "Hand"];
                var at = hand.position + new Vector3(x, 0, 0);
                var sword = avatar.Skinned(side + " sword", avatar.Panel(side + " sword", at, .1f, 1), hand, steel);
                sword.rootBone = hand;
                sword.localBounds = new Bounds(hand.InverseTransformPoint(at), Vector3.one * .1f);
            }
            var built = Build(avatar);
            var merged = built.Skinned.Single();
            var joints = new[] { "LeftUpperArm", "LeftLowerArm", "RightUpperArm", "RightLowerArm" }.Select(built.Find).ToArray();
            var baked = new Mesh();
            for (int pose = 0; pose < 256; pose++)
            {
                for (int j = 0; j < 4; j++) joints[j].localRotation = Quaternion.Euler(0, 0, 90 * (pose >> 2 * j & 3));
                merged.BakeMesh(baked, true);
                foreach (var vertex in baked.vertices)
                    Assert.IsTrue(merged.localBounds.Contains(merged.rootBone.InverseTransformPoint(merged.transform.TransformPoint(vertex))), "Outside the box in pose " + pose + ".");
            }
            UnityEngine.Object.DestroyImmediate(baked);
        }

        // The wearer hides the chest, and with it every box that hangs on it.
        [Test]
        public void ABoneThatHeadChopHidesDrawsNoOtherMesh()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var skin = avatar.Material("Skin", null, Color.gray);
            var chest = avatar.Head.parent;
            Cloth(avatar, "Coat", Left, skin, chest);
            Cloth(avatar, "Garter", Right, skin, avatar.Root.GetComponentsInChildren<Transform>().First(t => t.name == "LeftUpperLeg"));
            avatar.Root.AddComponent<VRCHeadChop>().targetBones = new[] { new VRCHeadChop.HeadChopBone { transform = chest, scaleFactor = 0 } };
            Assert.AreEqual(2, Renderers(Same(avatar)));
        }

        [Test]
        public void APlainMeshStaysInTheBoxWhenItsArmMoves()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var cloth = avatar.Material("Cloth", null, Color.gray, "lilToon");
            Cloth(avatar, "Coat", Left, cloth).localBounds = new Bounds(new Vector3(0, .2f, 0), Vector3.one * .8f);
            var hand = avatar.Root.GetComponentsInChildren<Transform>().First(t => t.name == "LeftHand");
            var ring = avatar.Panel("Ring", hand.position, .1f);
            avatar.Plain("Ring", ring, hand, cloth);
            var built = Same(avatar);
            var merged = built.Skinned.Single();
            Assert.AreEqual(1, Renderers(built));
            // The ring's own object is gone; it sits around the origin of the hand.
            AssertHolds(merged, new Bounds(Vector3.zero, ring.bounds.size), built.Find("LeftHand"), built.Find("LeftUpperArm"));
        }

        // A box for every pose is larger than the one it replaces. It may not cost the avatar its rank, which decides who sees it.
        [TestCase("Hair", 1.5f, 1f, false, 1)]
        [TestCase("Hair", 1.5f, 2f, false, 1)] // An authored box far larger than the mesh.
        [TestCase("Kite", 2.7f, .5f, false, 2)] // The mesh itself reaches too far.
        [TestCase("Crest", 2.1f, .4f, false, 1)] // The box is no longer Excellent, but an avatar with two skinned meshes never was.
        [TestCase("Halo", 2.1f, .4f, true, 2)] // One skinned and one plain mesh can be Excellent.
        public void AMergeKeepsTheRankOfTheBounds(string name, float height, float box, bool plain, int renderers)
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var skin = avatar.Material("Skin", null, Color.gray, "lilToon");
            var at = new Vector3(0, height, 0);
            Cloth(avatar, "Jacket", Left, skin).localBounds = new Bounds(Vector3.zero, Vector3.one * Mathf.Min(box, 1));
            if (plain) avatar.Plain(name, avatar.Panel(name, at), avatar.Head, skin);
            else Cloth(avatar, name, at, skin, avatar.Head).localBounds = new Bounds(avatar.Head.InverseTransformPoint(box > .5f ? avatar.Head.position : at), Vector3.one * box);
            PerformanceRating Rank(GameObject root)
            {
                var stats = new AvatarPerformanceStats(false);
                AvatarPerformance.CalculatePerformanceStats("Test", root, stats, false);
                return stats.GetPerformanceRatingForCategory(AvatarPerformanceCategory.Overall);
            }
            var before = Rank(avatar.Root);
            Assert.AreEqual(plain ? PerformanceRating.Excellent : PerformanceRating.Good, before);
            var built = Same(avatar);
            Assert.AreEqual(renderers, Renderers(built));
            Assert.LessOrEqual(Rank(built.Root), before);
        }

        // A plain mesh tried and put back is a new component: what the next pass reads must know it.
        [Test]
        public void ThePassAfterAMergeSeesAMeshThatWasPutBack()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var skin = avatar.Material("Skin", null, Color.gray, "lilToon");
            var at = new Vector3(0, 2.1f, 0);
            var jacket = Cloth(avatar, "Jacket", Left, skin);
            jacket.localBounds = new Bounds(Vector3.zero, Vector3.one * .4f);
            var halo = avatar.Plain("Halo", avatar.Panel("Halo", at), avatar.Head, skin);
            jacket.probeAnchor = halo.probeAnchor = avatar.Hips; // Only a plain mesh with an anchor is tried.
            var place = halo.gameObject;
            var context = new BuildContext(avatar.Root, null);
            bool known = false;
            new Stage(new Settings { Meshes = true }, () => AvatarAnalysis.Build(context)).Run(new Pass[]
            {
                new Direct("read", e => !e.Avatar.Complete),
                SkinnedMeshMerger.Step(context, new MeshAndAudioOptimizer.Result()),
                new Direct("next", e => { known = e.Avatar.ReferencesFrom(place.GetComponent<MeshRenderer>()).Contains(skin); return false; }),
            });
            Assert.IsFalse(halo, "It was never tried.");
            Assert.IsTrue(known);
        }

        // Unity measures these from their vertices every frame: no box has to hold them.
        [Test]
        public void MeshesThatUpdateOffscreenMergeAcrossTheHips()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var skin = avatar.Material("Skin", null, Color.gray);
            Cloth(avatar, "Coat", Left, skin).updateWhenOffscreen = true;
            var shirt = Cloth(avatar, "Shirt", Right, skin);
            shirt.updateWhenOffscreen = true;
            shirt.rootBone = null;
            Assert.AreEqual(1, Renderers(Same(avatar)));
        }

        private static void AssertHolds(SkinnedMeshRenderer merged, Bounds box, Transform frame, Transform joint)
        {
            foreach (var axis in new[] { Vector3.right, Vector3.up, Vector3.forward })
                for (int angle = 0; angle < 360; angle += 30)
                {
                    joint.localRotation = Quaternion.AngleAxis(angle, axis);
                    for (int i = 0; i < 8; i++)
                    {
                        var corner = box.min + Vector3.Scale(box.size, new Vector3(i & 1, i >> 1 & 1, i >> 2 & 1));
                        Assert.IsTrue(merged.localBounds.Contains(merged.rootBone.InverseTransformPoint(frame.TransformPoint(corner))), "Outside the box at " + angle + " degrees around " + axis + ".");
                    }
                }
        }

        // The root "Body" hosts a merge: the others are drawn in its frame, not in that of the first mesh by name.
        [Test]
        public void AShaderThatFollowsItsObjectKeepsItsRootBone()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var skin = avatar.Material("Skin", null, Color.gray, "lilToon");
            var flat = avatar.Material("Flat", null, Color.gray, "lilToon");
            flat.SetFloat("_UseShadow", 1); flat.SetFloat("_ShadowMaskType", 1);
            var chest = avatar.Head.parent;
            Cloth(avatar, "Accessory", Left, skin, chest);
            Cloth(avatar, "Body", Top, skin);
            Cloth(avatar, "Clothes", Right, flat, chest);
            Assert.AreEqual("Chest", ((SkinnedMeshRenderer)Drawing(Same(avatar), "Flat")).rootBone.name);
        }

        [Test]
        public void AMirroredMeshKeepsItsFrontOutside()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var skin = avatar.Material("Skin", null, Color.gray);
            Cloth(avatar, "Coat", Left, skin);
            var mirror = avatar.Bone("Mirror", avatar.Hips, Vector3.zero);
            mirror.localScale = new Vector3(-1, 1, 1);
            Cloth(avatar, "Shoe", Right, skin, mirror);
            Same(avatar);
        }

        // --- What decides whether two meshes match ---

        // A skinned mesh is drawn without its object's scale, a plain one with it: under VRChat's avatar scaling the outline changes width.
        [TestCase("lilToon", 1)]
        [TestCase("Hidden/lilToonOutline", 2)]
        public void APlainMeshWithAnOutlineStaysPlain(string shader, int renderers)
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            Cloth(avatar, "Coat", Left, avatar.Material("Coat", null, Color.gray, "lilToon"));
            avatar.Plain("Clip", avatar.Panel("Clip", Right), avatar.Head, avatar.Material("Clip", null, Color.gray, shader));
            Assert.AreEqual(renderers, Renderers(Same(avatar)));
        }

        // An Animator that updates only while one of its renderers is seen stops for good once it has none.
        [TestCase(AnimatorCullingMode.AlwaysAnimate, 1)]
        [TestCase(AnimatorCullingMode.CullUpdateTransforms, 2)]
        [TestCase(AnimatorCullingMode.CullCompletely, 2)]
        public void AnAnimatorKeepsTheMeshItIsCulledBy(AnimatorCullingMode mode, int renderers)
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            Cloth(avatar, "Coat", Left, skin);
            var wings = avatar.Bone("Wings", avatar.Root.transform, Vector3.zero);
            Cloth(avatar, "Wing", Right, skin).transform.SetParent(wings, false);
            Flap(avatar, wings, mode);
            Assert.AreEqual(renderers, Renderers(Same(avatar)));
        }

        [TestCase(AnimatorCullingMode.AlwaysAnimate, 1)]
        [TestCase(AnimatorCullingMode.CullUpdateTransforms, 2)]
        public void AnAnimatorKeepsThePlainMeshItIsCulledBy(AnimatorCullingMode mode, int renderers)
        {
            var avatar = NewAvatar();
            var cloth = avatar.Material("Cloth", null, Color.gray, "lilToon");
            avatar.Plain("Badge", avatar.Panel("Badge", Left), avatar.Root.transform, cloth).probeAnchor = avatar.Hips;
            var wings = avatar.Bone("Wings", avatar.Root.transform, Vector3.zero);
            avatar.Plain("Wing", avatar.Panel("Wing", Right), wings, cloth).probeAnchor = avatar.Hips;
            Flap(avatar, wings, mode);
            Assert.AreEqual(renderers, Renderers(Same(avatar)));
        }

        private void Flap(TestAvatar avatar, Transform wings, AnimatorCullingMode mode)
        {
            avatar.Bone("Tip", wings, Vector3.up);
            var clip = new AnimationClip();
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Tip", typeof(Transform), "m_LocalPosition.x"), AnimationCurve.Linear(0, 0, 1, .1f));
            var controller = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Wings.controller");
            controller.layers[0].stateMachine.AddState("Flap").motion = avatar.Asset(clip, "Flap");
            var animator = wings.gameObject.AddComponent<Animator>();
            animator.runtimeAnimatorController = controller;
            animator.cullingMode = mode;
        }

        // The dress comes first and matches in nothing the hat needs; the shoes do.
        [Test]
        public void APlainMeshJoinsTheSkinnedMeshItMatches()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var cloth = avatar.Material("Cloth", null, Color.gray, "lilToon");
            var dress = Cloth(avatar, "Dress", Left, cloth);
            dress.updateWhenOffscreen = true;
            avatar.ToggleObject("Dress", dress.gameObject, start: true);
            Cloth(avatar, "Shoes", Right, cloth);
            avatar.Plain("Hat", avatar.Panel("Hat", Top), avatar.Head, cloth);
            var built = Same(avatar);
            Assert.AreEqual(2, Renderers(built));
            Assert.IsEmpty(built.All<MeshRenderer>());
        }

        // What the user told a later optimizer to leave alone must not end up in a mesh it works on.
        [TestCase(false, false, 1)]
        [TestCase(true, false, 2)]
        [TestCase(false, true, 1)]
        [TestCase(true, true, 2)]
        public void AMeshALaterOptimizerMustLeaveAloneStaysApart(bool listed, bool plain, int renderers)
        {
            var type = TypeCache.GetTypesDerivedFrom<MonoBehaviour>().FirstOrDefault(t => t.Name == "d4rkAvatarOptimizer");
            if (type == null) Assert.Ignore("The test project has no such optimizer.");
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray, "lilToon");
            Renderer Part(string name, Vector3 at) => plain ? avatar.Plain(name, avatar.Panel(name, at), avatar.Root.transform, skin) : (Renderer)Cloth(avatar, name, at, skin);
            Part("Coat", Left).probeAnchor = avatar.Hips;
            var glasses = Part("Glasses", Right);
            glasses.probeAnchor = avatar.Hips;
            var optimizer = avatar.Root.AddComponent(type);
            if (listed) ((List<Transform>)type.GetField("ExcludeTransforms").GetValue(optimizer)).Add(glasses.transform);
            Assert.AreEqual(renderers, Renderers(Build(avatar)));
        }

        // Its exclusion list goes by another name, so any mesh could be on it.
        [TestCase(false)]
        [TestCase(true)]
        public void MeshesStayApartWhenALaterOptimizersExclusionsAreUnreadable(bool plain)
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray, "lilToon");
            foreach (var (name, at) in new[] { ("Coat", Left), ("Glasses", Right) })
                (plain ? avatar.Plain(name, avatar.Panel(name, at), avatar.Root.transform, skin) : (Renderer)Cloth(avatar, name, at, skin)).probeAnchor = avatar.Hips;
            avatar.Root.AddComponent<StandInOptimizer>();
            using (new OptimizerName(nameof(StandInOptimizer)))
            {
                UnityEngine.TestTools.LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("is not recognised"));
                var built = Build(avatar, stops: "could not read d4rkAvatarOptimizer's settings");
                Assert.AreEqual(2, Renderers(built));
                StringAssert.Contains("could not read d4rkAvatarOptimizer's settings", ReportStops.Read(built.Report).Single());
            }
        }

        // Two receivers with equal settings on objects of one name, each at its own place and for its own mesh.
        [Test]
        public void ContactsAtTwoPlacesAreTwoContacts()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            SkinnedMeshRenderer coat = Cloth(avatar, "Coat", Left, skin), shirt = Cloth(avatar, "Shirt", Right, skin);
            foreach (var (target, at) in new[] { (coat, Left), (shirt, Right) })
                using (var serialized = new SerializedObject(avatar.Bone("Touch", avatar.Hips, at).gameObject.AddComponent<VRCContactReceiver>()))
                {
                    serialized.FindProperty("writeToMaterials").boolValue = true;
                    var targets = serialized.FindProperty("shaderTargetRenderers");
                    targets.arraySize = 1;
                    targets.GetArrayElementAtIndex(0).objectReferenceValue = target;
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                }
            var contacts = MaterialContacts.Build(avatar.Root);
            Assert.AreNotEqual("", contacts.KeyFor(coat));
            Assert.AreNotEqual(contacts.KeyFor(coat), contacts.KeyFor(shirt));
        }

        // VRChat drives the first four renderers a contact lists. A merge of two of them would move the fifth up.
        [Test]
        public void TheFifthRendererOfAContactStaysTheFifth()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var skin = avatar.Material("Skin", null, Color.gray);
            var all = new List<Renderer>();
            for (int i = 0; i < 5; i++)
            {
                var part = avatar.Skinned("Part " + i, avatar.Panel("Part " + i, new Vector3(-.4f + .2f * i, 1, 0), .15f), new[] { avatar.Hips, avatar.Head },
                    v => new BoneWeight { boneIndex0 = v.y > 1 ? 1 : 0, weight0 = 1 }, skin);
                all.Add(part);
                if (i > 1) avatar.ToggleObject("Part " + i, part.gameObject, true);
            }
            var receiver = avatar.Bone("Touch", avatar.Hips, Vector3.zero).gameObject.AddComponent<VRCContactReceiver>();
            receiver.writeToMaterials = true;
            receiver.parameter = "Touch";
            receiver.collisionTags = new List<string> { "Hand" };
            receiver.shaderTargetRenderers = all.ToArray();
            CollectionAssert.DoesNotContain(Build(avatar).All<VRCContactReceiver>().Single().shaderTargetRenderers.Take(4).Select(r => r.name), "Part 4");
        }

        // Mesh Compression rounds to steps that grow with the mesh, so the merged one goes without.
        [TestCase(true)]
        [TestCase(false)]
        public void CompressedMeshesMergeWithoutRoundingAgain(bool skinned)
        {
            var avatar = NewAvatar();
            var cloth = avatar.Material("Cloth", null, Color.gray, "lilToon");
            foreach (var (name, at) in new[] { ("Belt", Left), ("Badge", Right), ("Cap", Top), ("Scarf", (Left + Top) / 2) })
            {
                var mesh = avatar.Panel(name, at, .2f);
                if (name == "Belt" || name == "Badge") mesh = VertexDataTests.Compressed(mesh);
                if (skinned) Cloth(avatar, name, at, cloth, mesh: mesh).probeAnchor = avatar.Hips; else avatar.Plain(name, mesh, avatar.Root.transform, cloth).probeAnchor = avatar.Hips;
            }
            var built = Same(avatar);
            Assert.AreEqual(1, Renderers(built));
            Assert.AreEqual(ModelImporterMeshCompression.Off, MeshUtility.GetMeshCompression(built.Meshes.Single()));
        }

        // One object cannot draw both what an impostor leaves out and what it shows. VRChat does not say whether it also leaves out what is below a
        // listed object.
        [TestCase("nothing", true, 1)]
        [TestCase("Coat", true, 2)]
        [TestCase("Coat", false, 2)]
        [TestCase("Coat and Skirt", true, 1)]
        [TestCase("Wardrobe", true, 2)]
        [TestCase("Wardrobe", false, 2)]
        public void AMeshLeftOutOfTheImpostorStaysApart(string listed, bool skinned, int renderers)
        {
            var avatar = NewAvatar();
            var cloth = avatar.Material("Cloth", null, Color.gray, "lilToon");
            var wardrobe = avatar.Bone("Wardrobe", avatar.Root.transform, Vector3.zero);
            Renderer Part(string name, Vector3 at, Transform under)
            {
                var part = skinned ? Cloth(avatar, name, at, cloth) : (Renderer)avatar.Plain(name, avatar.Panel(name, at), under, cloth);
                if (skinned) part.transform.SetParent(under, false);
                part.probeAnchor = avatar.Hips;
                return part;
            }
            var coat = Part("Coat", Left, wardrobe);
            var skirt = Part("Skirt", Right, avatar.Root.transform);
            avatar.Root.AddComponent<VRCImpostorSettings>().transformsToIgnore = listed == "nothing" ? new Transform[0] : listed == "Coat" ? new[] { coat.transform } :
                listed == "Wardrobe" ? new[] { wardrobe } : new[] { coat.transform, skirt.transform };
            var built = Same(avatar);
            Assert.AreEqual(renderers, Renderers(built));
            CollectionAssert.AllItemsAreNotNull(built.All<VRCImpostorSettings>().Single().transformsToIgnore);
        }

        // --- Plain meshes ---

        // A constraint with an empty Target Transform moves its own object.
        [TestCase(false, 1)]
        [TestCase(true, 2)]
        public void APlainMeshAConstraintMovesOnceAClipClearsItsTargetStaysApart(bool cleared, int renderers)
        {
            var avatar = NewAvatar();
            var cloth = avatar.Material("Cloth", null, Color.gray, "lilToon");
            var holder = avatar.Bone("Holder", avatar.Root.transform, Vector3.zero);
            avatar.Plain("Belt", avatar.Panel("Belt", Left), avatar.Root.transform, cloth).probeAnchor = avatar.Hips;
            avatar.Plain("Badge", avatar.Panel("Badge", Right), holder, cloth).probeAnchor = avatar.Hips;
            var constraint = holder.gameObject.AddComponent<VRCPositionConstraint>();
            constraint.Sources.Add(new VRCConstraintSource(avatar.Head, 1));
            constraint.IsActive = true;
            constraint.TargetTransform = avatar.Bone("Marker", avatar.Root.transform, Vector3.zero);
            avatar.Toggle("Switch", avatar.Clip("Off"), cleared ? BoneMergerTests.Swap(avatar, constraint, "TargetTransform", null) : avatar.Clip("On"));
            var built = Same(avatar);
            Assert.AreEqual(renderers, Renderers(built));
            Assert.AreEqual(cleared ? 1 : 0, built.All<VRCPositionConstraint>().Length);
        }

        [TestCase(false)]
        [TestCase(true)] // Then all three become one.
        public void PlainMeshesOfAHiddenOutfitMerge(bool withACoat)
        {
            var avatar = NewAvatar();
            var cloth = avatar.Material("Cloth", null, Color.gray, "lilToon");
            var outfit = avatar.Bone("Outfit", avatar.Root.transform, Vector3.zero);
            avatar.Plain("Belt", avatar.Panel("Belt", Left), outfit, cloth).probeAnchor = avatar.Hips;
            avatar.Plain("Badge", avatar.Panel("Badge", Right), outfit, cloth).probeAnchor = avatar.Hips;
            if (withACoat)
            {
                var coat = Cloth(avatar, "Coat", Top, cloth);
                coat.transform.SetParent(outfit, false);
                coat.probeAnchor = avatar.Hips;
            }
            avatar.ToggleObject("Outfit", outfit.gameObject);
            Assert.AreEqual(1, Renderers(Same(avatar)));
        }

        // The coat could take both, but one plain mesh costs no skinning.
        [TestCase(true)]
        [TestCase(false)] // An avatar that is switched off in the scene.
        public void PlainMeshesThatMatchEachOtherStayPlain(bool active)
        {
            var avatar = NewAvatar();
            var cloth = avatar.Material("Cloth", null, Color.gray, "lilToon");
            avatar.Plain("Belt", avatar.Panel("Belt", Left), avatar.Root.transform, cloth).probeAnchor = avatar.Hips;
            avatar.Plain("Badge", avatar.Panel("Badge", Right), avatar.Root.transform, cloth).probeAnchor = avatar.Hips;
            Cloth(avatar, "Coat", Top, cloth).probeAnchor = avatar.Hips;
            var built = Same(avatar, active: active);
            Assert.AreEqual(1, built.All<MeshRenderer>().Length);
            Assert.AreEqual(1, built.Skinned.Length);
        }

        // The avatar's own size moves both alike; a size of its own makes a mesh keep its object.
        [TestCase(1.15f, 1f, 1)]
        [TestCase(1f, 1.15f, 2)]
        public void PlainMeshesOfAResizedAvatarMerge(float avatarSize, float badgeSize, int renderers)
        {
            var avatar = NewAvatar();
            var cloth = avatar.Material("Cloth", null, Color.gray, "lilToon");
            avatar.Plain("Belt", avatar.Panel("Belt", Left), avatar.Root.transform, cloth).probeAnchor = avatar.Hips;
            var badge = avatar.Plain("Badge", avatar.Panel("Badge", Right), avatar.Root.transform, cloth);
            badge.probeAnchor = avatar.Hips;
            badge.transform.localScale = Vector3.one * badgeSize;
            avatar.Root.transform.localScale = Vector3.one * avatarSize;
            Assert.AreEqual(renderers, Renderers(Same(avatar)));
        }

        // Unity turns a mesh's faces round when its root bone is mirrored: one that a clip can mirror stays apart.
        [TestCase(-1, 2)]
        [TestCase(.2f, 1)] // Only smaller.
        [TestCase(0, 1)]
        public void AClipThatMirrorsARootBoneKeepsItsMeshApart(float end, int left)
        {
            var avatar = NewAvatar();
            var mirror = avatar.Bone("Mirror", avatar.Hips, Vector3.zero);
            var skin = avatar.Material("Skin", avatar.Picture("Skin"), shader: "lilToon");
            Cloth(avatar, "Coat", Left, skin).probeAnchor = avatar.Hips;
            Cloth(avatar, "Shirt", Right, skin, mirror).probeAnchor = avatar.Hips;
            avatar.Slider("Flip", (mirror, typeof(Transform), "m_LocalScale.x", AnimationCurve.Linear(0, 1, 1, end)),
                (mirror, typeof(Transform), "m_LocalScale.y", AnimationCurve.Constant(0, 1, 1)), (mirror, typeof(Transform), "m_LocalScale.z", AnimationCurve.Constant(0, 1, 1)));
            Assert.AreEqual(left, Renderers(Same(avatar)));
        }

        // --- What the report says ---

        [Test]
        public void TheReportDoesNotCallAnOpaqueMaterialTransparent()
        {
            var avatar = NewAvatar();
            var cloth = avatar.Material("Cloth", null, Color.gray, "lilToon");
            var stencil = avatar.Material("Stencil", null, Color.gray, "lilToon");
            stencil.SetFloat("_StencilPass", (float)StencilOp.Replace);
            Cloth(avatar, "Coat", Left, cloth);
            Cloth(avatar, "Shirt", Right, stencil);
            var built = Build(avatar);
            Assert.AreEqual(2, Renderers(built));
            built.DoesNotSay("because a transparent material (render queue above 2500)");
            built.Says("uses a stencil");
            built.Says("Shirt: " + stencil.name);
        }

        [Test]
        public void TheReportNamesTheComponentThatKeepsAMeshApart()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            var coat = Cloth(avatar, "Coat", Left, skin);
            Cloth(avatar, "Shirt", Right, skin);
            var particles = avatar.Bone("Sparkles", avatar.Hips, Vector3.zero).gameObject.AddComponent<ParticleSystem>();
            particles.GetComponent<ParticleSystemRenderer>().sharedMaterial = skin;
            var shape = particles.shape;
            shape.shapeType = ParticleSystemShapeType.SkinnedMeshRenderer;
            shape.skinnedMeshRenderer = coat;
            Build(avatar).Says("another component refers to it (Coat: ParticleSystem on Sparkles)");
        }

        // Both would merge with others; what keeps them apart is only found when measured against each other.
        [Test]
        public void TheReportSaysWhatKeepsTwoMatchingMeshesApart()
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var skin = avatar.Material("Skin", null, Color.gray);
            var shirt = avatar.Material("Shirt", null, Color.gray);
            var coat = Cloth(avatar, "Coat", Left, skin);
            var other = Cloth(avatar, "Shirt", Right, shirt);
            foreach (var (renderer, value) in new[] { (coat, .2f), (other, .7f) })
                avatar.Slider(renderer.name + " gloss", (renderer.transform, typeof(SkinnedMeshRenderer), "material._Glossiness", AnimationCurve.Linear(0, 0, 1, value)));
            var built = Build(avatar);
            Assert.AreEqual(2, Renderers(built));
            built.Says("needs one of the two meshes to stay as it is");
        }

        [Test]
        public void TheHintNamesTheSettingThatDiffers()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", null, Color.gray);
            Cloth(avatar, "Coat", Left, skin);
            Cloth(avatar, "Shirt", Right, skin).updateWhenOffscreen = true;
            var built = Build(avatar);
            Assert.AreEqual(2, Renderers(built));
            built.Says("differ from a partner only by Update When Offscreen");
            built.DoesNotSay("probe anchor");
            built.DoesNotSay("Exclude Objects");
        }

        // --- The disk cache ---

        // "vertex-id" and "triangles" facts on users' disks were found with these keyword tables, and their keys do not name them.
        [Test]
        public void TheKeywordTablesStillMatchTheFactsOnDisk()
        {
            T Table<T>(string name) => (T)typeof(VertexStreamStripper).GetField(name, BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            string tables = string.Join(" ", Table<string[]>("BuiltInGlobals")) + "|" + string.Join(";", Table<string[][]>("LightingSets").Select(s => string.Join(" ", s)));
            Assert.AreEqual("326b80ecf4f6ce8ea902cd7e9043524f00032ef5761137ac072fa77a53112420", FingerprintService.Hash(Encoding.UTF8.GetBytes(tables)),
                "A keyword table changed. Change \"global-variants\" in SkinnedMeshMerger.ReadsVertexId and DegenerateTriangleRemover with it, or old answers stay in use; then update this hash.");
        }

        // lilToon bends the light by the tangent as soon as one variant of the merged mesh has a normal map, whatever the material says.
        // Skinning reads tangents of four bytes a part only: from shorter ones the shader gets zeros, from none at all what Unity supplies.
        [TestCase(true, false, 1)]
        [TestCase(false, false, 1)]
        [TestCase(true, true, 2)]
        [TestCase(false, true, 2)]
        public void AMeshWithoutTangentsKeepsItsLight(bool firstLacks, bool half, int renderers)
        {
            var avatar = NewAvatar();
            avatar.Humanoid(); // Its bones move, so the meshes stay skinned and keep them.
            Material bumped = Lit(avatar, "Bumpy", true), smooth = Lit(avatar, "Smooth", false);
            void Part(string name, float x, bool lacks)
            {
                var mesh = avatar.Panel(name, new Vector3(x, 1.2f, 0));
                if (lacks) mesh.tangents = null;
                else if (half) HalfTangents(mesh);
                EditorUtility.SetDirty(mesh);
                Cloth(avatar, name, mesh.bounds.center, lacks ? smooth : bumped, mesh: mesh);
            }
            Part("Left", -.3f, firstLacks);
            Part("Right", .3f, !firstLacks);
            Assert.AreEqual(renderers, Same(avatar).Meshes.Count());
        }

        // So a mesh with short tangents looks one way skinned and another when not.
        [TestCase(true)]
        [TestCase(false)]
        public void AMeshWithShortTangentsStaysSkinnedOrPlain(bool skinned)
        {
            var avatar = NewAvatar();
            avatar.Humanoid();
            var bumpy = Lit(avatar, "Bumpy", true);
            Mesh Short(string name, Vector3 at)
            {
                var mesh = avatar.Panel(name, at);
                HalfTangents(mesh);
                EditorUtility.SetDirty(mesh);
                return mesh;
            }
            if (skinned) avatar.Skinned("Bell", Short("Bell", Left), avatar.Hips, bumpy);
            else
            {
                Cloth(avatar, "Coat", Left, bumpy, mesh: Short("Coat", Left));
                var hand = avatar.Root.GetComponentsInChildren<Transform>().First(t => t.name == "LeftHand");
                avatar.Plain("Ring", Short("Ring", hand.position), hand, bumpy);
            }
            Assert.AreEqual(1, Same(avatar).Skinned.Count());
        }

        private static Material Lit(TestAvatar avatar, string name, bool bumpy)
        {
            var material = avatar.Material(name, null, new Color(.6f, .6f, .7f), "lilToon");
            material.SetFloat("_UseShadow", 1);
            if (bumpy)
            {
                material.SetTexture("_BumpMap", avatar.Texture(name + " normal", 32, (x, y) => new Color32((byte)(x % 8 < 4 ? 160 : 96), 128, 230, 255), i => i.textureType = TextureImporterType.NormalMap));
                material.SetFloat("_UseBumpMap", 1);
            }
            EditorUtility.SetDirty(material);
            return material;
        }

        private static void HalfTangents(Mesh mesh)
        {
            Vector3[] vertices = mesh.vertices, normals = mesh.normals;
            var (tangents, uv, triangles) = (mesh.tangents, mesh.uv, mesh.triangles);
            mesh.Clear();
            mesh.SetVertexBufferParams(vertices.Length, new VertexAttributeDescriptor(VertexAttribute.Position), new VertexAttributeDescriptor(VertexAttribute.Normal),
                new VertexAttributeDescriptor(VertexAttribute.Tangent, VertexAttributeFormat.Float16, 4), new VertexAttributeDescriptor(VertexAttribute.TexCoord0, dimension: 2, stream: 1));
            var bytes = new List<byte>();
            for (int v = 0; v < vertices.Length; v++)
            {
                foreach (var part in new[] { vertices[v], normals[v] }) for (int i = 0; i < 3; i++) bytes.AddRange(BitConverter.GetBytes(part[i]));
                for (int i = 0; i < 4; i++) bytes.AddRange(BitConverter.GetBytes(Mathf.FloatToHalf(tangents[v][i])));
            }
            mesh.SetVertexBufferData(bytes.ToArray(), 0, 0, bytes.Count);
            mesh.SetVertexBufferData(uv, 0, 0, uv.Length, 1);
            mesh.triangles = triangles;
            mesh.RecalculateBounds();
        }

        // No material here reads them, or the meshes would stay apart. What is filled in is still what Unity supplies.
        [Test]
        public void AMeshWithoutNormalsGetsThoseUnitySupplies()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin"), shader: "Unlit/Texture");
            Cloth(avatar, "Coat", Left, skin);
            var plain = avatar.Panel("Shirt", Right);
            plain.normals = null;
            plain.tangents = null; // Unity wrongly bends a mesh that has tangents alone.
            EditorUtility.SetDirty(plain);
            Cloth(avatar, "Shirt", Right, skin, mesh: plain);
            var merged = Same(avatar).Meshes.Single();
            Assert.IsTrue(merged.HasVertexAttribute(VertexAttribute.Normal), "The normals went before the merge, so this proves nothing.");
            Assert.IsTrue(merged.normals.All(n => n == Vector3.forward)); // The coat's are the same.
        }
    }
}
