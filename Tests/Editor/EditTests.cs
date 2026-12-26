using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Every change a pass can ask for, with real animators: it happens, and is taken back whole.
    internal sealed class EditTests : AvatarTests
    {
        private sealed class Step : Pass
        {
            private readonly Action<Edit> run;
            internal Step(Action<Edit> run) { this.run = run; }
            internal override void Run(Edit edit) => run(edit);
        }

        private TestAvatar avatar;
        private BuildContext context;
        private SkinnedMeshRenderer body;
        private MeshRenderer hat;
        private AudioSource voice;
        private Wardrobe wardrobe;
        private Material skin, tan, felt, gold;
        private GameObject scrap;
        private readonly List<string> failed = new List<string>();

        // Its own Animator is bound to the controller, as in Play Mode: writing the animators back then restores what it saw when bound.
        [SetUp]
        public void Dress()
        {
            failed.Clear();
            avatar = NewAvatar();
            Material Paint(string name) => avatar.Material(name, null, Color.gray);
            (skin, tan, felt, gold) = (Paint("Skin"), Paint("Tan"), Paint("Felt"), Paint("Gold"));
            var mesh = avatar.Panel("Body", new Vector3(0, 1, 0));
            TestAvatar.AddShape(mesh, "Smile", Vector3.up * .1f);
            body = avatar.Skinned("Body", mesh, avatar.Hips, skin);
            hat = avatar.Plain("Hat", avatar.Panel("Hat", new Vector3(0, 1.5f, 0)), avatar.Root.transform, felt);
            voice = avatar.Bone("Voice", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<AudioSource>();
            wardrobe = avatar.Root.AddComponent<Wardrobe>();
            wardrobe.material = felt;
            scrap = avatar.Bone("Scrap", avatar.Root.transform, Vector3.zero).gameObject;
            AnimationClip Face(string name, float value, Material material)
            {
                var clip = avatar.Clip(name, (body.transform, typeof(SkinnedMeshRenderer), "blendShape.Smile", TestAvatar.Still(value)),
                    (hat.transform, typeof(MeshRenderer), "m_Enabled", TestAvatar.Still(value > 0 ? 1 : 0)));
                AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve("Body", typeof(SkinnedMeshRenderer), "m_Materials.Array.data[0]"),
                    new[] { new ObjectReferenceKeyframe { time = 0, value = material } });
                return clip;
            }
            avatar.Toggle("Happy", Face("Calm", 0, skin), Face("Happy", 100, tan));
            avatar.Root.GetComponent<Animator>().runtimeAnimatorController = avatar.Fx;
            context = new BuildContext(avatar.Root, null);
        }

        private Stage New() => new Stage(new Settings { Meshes = true }, () => AvatarAnalysis.Build(context))
        {
            Clips = AnimationRewriter.For(context), Keep = (original, copy) => { }, Log = e => { },
            Failed = (pass, e) => failed.Add(e.Message),
        };

        private string Look()
        {
            string Name(Object o) => o ? o.name + o.GetInstanceID() : "none";
            var look = avatar.Root.GetComponentsInChildren<Transform>(true).Select(Name)
                .Concat(avatar.Root.GetComponentsInChildren<Renderer>(true).Select(r => Name(r) + Name(MeshUsers.Of(r)) + r.enabled + string.Join(",", r.sharedMaterials.Select(Name))))
                .Append("smile " + body.GetBlendShapeWeight(0)).Append("volume " + voice.volume + voice.loop).Append("wardrobe " + Name(wardrobe.material)).ToList();
            look.AddRange(AvatarAnalysis.Build(context).Bindings.Select(b => b.Curve.path + " " + b.Property + " " +
                (b.Values != null ? string.Join(",", b.Values.Select(Name)) : string.Join(",", b.FloatCurve.keys.Select(k => k.value)))).OrderBy(b => b, StringComparer.Ordinal));
            return string.Join("\n", look);
        }

        private void Everything(Edit edit)
        {
            var mesh = MeshCopy.Edited(body.sharedMesh, copy => copy.ClearBlendShapes());
            TestAvatar.AddShape(mesh, "Grin", Vector3.up * .1f);
            edit.Draw(body, mesh, slots: new[] { gold }, weights: new[] { 40f });
            edit.Repoint(felt, gold);
            edit.Repoint(tan, gold);
            edit.Change(voice, () => voice.volume = .25f);
            edit.Write(voice, now => now.FindProperty("Loop").boolValue = true);
            edit.Do(hat, () => hat.enabled = false, () => hat.enabled = true);
            foreach (var curve in edit.Avatar.BindingsOn(body, p => p == "blendShape.Smile").ToList())
            {
                var to = curve.Curve;
                to.propertyName = "blendShape.Grin";
                edit.MoveCurve(curve, to);
            }
            foreach (var curve in edit.Avatar.BindingsOn(hat).ToList()) edit.DropCurve(curve);
            edit.Remove(scrap);
        }

        [Test]
        public void EveryChangeHappensAndStaysWhenTheAnimatorsAreWrittenBack()
        {
            New().Run(new[] { new Step(Everything) });
            CollectionAssert.IsEmpty(failed);
            Assert.IsFalse(scrap);
            Assert.AreEqual("Grin", body.sharedMesh.GetBlendShapeName(0));
            Assert.AreEqual(40, body.GetBlendShapeWeight(0));
            CollectionAssert.AreEqual(new[] { gold }, body.sharedMaterials);
            CollectionAssert.AreEqual(new[] { gold }, hat.sharedMaterials);
            Assert.AreEqual(gold, wardrobe.material, "What is no renderer names it too.");
            Assert.IsFalse(hat.enabled);
            Assert.AreEqual(.25f, voice.volume);
            Assert.IsTrue(voice.loop);
            var now = AvatarAnalysis.Build(context);
            CollectionAssert.IsEmpty(now.BindingsOn(hat));
            CollectionAssert.AreEquivalent(new[] { "blendShape.Grin", "m_Materials.Array.data[0]" }, now.BindingsOn(body).Select(b => b.Property).Distinct());
            CollectionAssert.AreEquivalent(new[] { skin, gold }, now.SwappedMaterials(body).Distinct());
        }

        // Cut before each change in turn, the writes to the clips included.
        [Test]
        public void ACutBeforeAnyChangeLeavesTheAvatarAsItWas()
        {
            string before = Look();
            int changes = 0;
            for (bool cut = true; cut; changes++)
            {
                int at = 0;
                cut = false;
                var stage = New();
                stage.Reached = point => { if (point == "remove" || point == "change" && at++ == changes) { cut = point == "change"; throw new Exception("cut"); } };
                failed.Clear();
                stage.Run(new[] { new Step(Everything) });
                if (!cut) break;
                CollectionAssert.AreEqual(new[] { "cut" }, failed);
                Assert.AreEqual(before, Look(), "Cut before change " + changes);
            }
            Assert.Greater(changes, 10, "Components and clips both change here.");
            CollectionAssert.AreEqual(new[] { "cut" }, failed);
            Assert.AreNotEqual(before, Look(), "A removal is not taken back.");
        }

        [Test]
        public void WhatMustStayIsRefused()
        {
            string before = Look();
            var stage = New();
            stage.MayReplace = mesh => false;
            stage.Run(new[] { new Step(edit => { edit.Change(voice, () => voice.volume = 0); edit.Draw(body, avatar.Panel("Other", Vector3.up)); }) });
            CollectionAssert.AreEqual(new[] { body.sharedMesh.name + " must stay as it is." }, failed);
            failed.Clear();
            stage.Clips = new AnimationRewriter(use => use(new List<AnimationRewriter.Clip>(), new List<AnimationRewriter.Mask>()));
            stage.Run(new[] { new Step(edit => edit.DropCurve(edit.Avatar.BindingsOn(hat).First())) });
            Assert.AreEqual(1, failed.Count);
            Assert.AreEqual(before, Look());
        }

        // A pass that reparents: curves and values follow the new path.
        [Test]
        public void PathsMoveInEveryClip()
        {
            var stage = New();
            var head = avatar.Head;
            stage.Run(new[] { new Step(edit =>
            {
                edit.Do(hat, () => hat.transform.SetParent(head, true), () => hat.transform.SetParent(avatar.Root.transform, true));
                edit.MovePaths((owner, path) => path == "Hat" ? AnimationUtility.CalculateTransformPath(head, avatar.Root.transform) + "/Hat" : path);
            }) });
            CollectionAssert.IsEmpty(failed);
            CollectionAssert.IsNotEmpty(AvatarAnalysis.Build(context).BindingsOn(hat));
        }
    }

    internal sealed class Wardrobe : MonoBehaviour { public Material material; }
}
