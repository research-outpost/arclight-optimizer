using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using VRC.SDKBase.Network;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Settled before a build's first pass: whether a later optimizer will run, which assets are the build's own, the network IDs of PhysBones.
    internal sealed class BuildSetupTests : AvatarTests
    {
        private static readonly Vector3 Middle = new Vector3(0, 1, 0);

        // The optimizer looks for its component on active objects, never at the component's own checkbox.
        [TestCase(true)]
        [TestCase(false)]
        public void OnlyAnInactiveObjectStopsALaterOptimizer(bool active)
        {
            var type = TypeCache.GetTypesDerivedFrom<MonoBehaviour>().FirstOrDefault(t => t.Name == "d4rkAvatarOptimizer");
            if (type == null) Assert.Ignore("The test project has no such optimizer.");
            var avatar = NewAvatar();
            bool without = D4rkOrdering.MayRun(avatar.Root); // The optimizer's own setting can make it run on every avatar.
            var holder = avatar.Bone("Optimizer", avatar.Root.transform, Vector3.zero).gameObject;
            ((Behaviour)holder.AddComponent(type)).enabled = false;
            holder.SetActive(active);
            Assert.AreEqual(active || without, D4rkOrdering.MayRun(avatar.Root));
        }

        // An installed later optimizer whose component name Arclight does not know may run on any avatar.
        [Test]
        public void AnInstalledOptimizerThatIsNotRecognisedMayRun()
        {
            var avatar = NewAvatar();
            if (D4rkOrdering.TrashBin == null) Assert.Ignore("The test project has no such optimizer.");
            Assert.IsNull(RivalState.Unrecognised(avatar.Root));
            using (new OptimizerName("ANameOfTheFuture"))
            {
                Assert.IsTrue(RivalState.Of(avatar.Root).StructureChanges);
                Assert.IsNotNull(RivalState.Unrecognised(avatar.Root));
                Assert.IsNull(RivalState.LeftAlone(avatar.Root));
            }
        }

        // Its setting to run on every avatar cannot be read: the stand-in's assembly has no settings.
        [Test]
        public void AnOptimizerWhoseSettingIsUnreadableMayRun()
        {
            using (new OptimizerName(nameof(StandInOptimizer))) Assert.IsTrue(D4rkOrdering.MayRun(NewAvatar().Root));
        }

        // Its settings are in a namespace since 4.1 and in none before.
        [Test]
        public void TheSettingOfALaterOptimizerIsReadInEveryVersion([Values(true, false)] bool inNamespace, [Values(true, false)] bool on)
        {
            using (var optimizer = new OptimizerVersion(inNamespace ? "d4rkpl4y3r.AvatarOptimizer.AvatarOptimizerSettings" : "AvatarOptimizerSettings", "DoOptimizeWithDefaultSettingsWhenNoComponent", on))
            {
                Assert.IsNotNull(optimizer.Component.Assembly.GetType(optimizer.Settings));
                Assert.AreEqual(on, D4rkOrdering.MayRun(NewAvatar().Root));
            }
        }

        [Test]
        public void ItsPlayModeSwitchIsReadInEveryVersion([Values(true, false)] bool inNamespace, [Values(true, false)] bool on)
        {
            using (new OptimizerVersion(inNamespace ? "d4rkpl4y3r.AvatarOptimizer.AvatarOptimizerSettings" : "AvatarOptimizerSettings", "DoOptimizeInPlayMode", on))
                Assert.AreEqual(on, D4rkOrdering.OptimizesInPlayMode());
        }

        // Version 2 has no setting to run on every avatar: 2.3 has other settings, 2.2 none at all. The parts of a newer version without the setting:
        // one Arclight does not know.
        [TestCase(null, false, false)]
        [TestCase("AvatarOptimizerSettings", false, false)]
        [TestCase(null, true, true)]
        [TestCase("AvatarOptimizerSettings", true, true)]
        [TestCase("d4rkpl4y3r.AvatarOptimizer.AvatarOptimizerSettings", true, true)]
        public void AnOptimizerFromBeforeTheSettingNeedsItsComponent(string settings, bool newer, bool runs)
        {
            using (new OptimizerVersion(settings, "SomethingElse", true, newer)) Assert.AreEqual(runs, D4rkOrdering.MayRun(NewAvatar().Root));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AnExclusionTakesItsChildrenAlongOnlyWhenItSaysSo(bool children)
        {
            var avatar = NewAvatar();
            var hat = avatar.Bone("Hat", avatar.Root.transform, Middle);
            var feather = avatar.Bone("Feather", hat, Middle);
            var optimizer = avatar.Root.AddComponent<StandInWithExclusions>();
            optimizer.ExcludeTransforms.AddRange(new[] { null, hat });
            optimizer.ExcludeTransformChildren.AddRange(new[] { !children, children });
            using (new OptimizerName(nameof(StandInWithExclusions)))
                CollectionAssert.AreEquivalent(children ? new[] { hat, feather } : new[] { hat }, RivalState.LeftAlone(avatar.Root));
        }

        // Its components are on the avatar and nothing has built them, whatever the package is called.
        [Test]
        public void AToolWhoseComponentsWaitWillStillBuildUnderAnotherPackageName()
        {
            const string Package = "com.vrcfury.vrcfury";
            var avatar = NewAvatar();
            avatar.Hips.gameObject.AddComponent<VF.Tests.Leftover>();
            Assert.IsTrue(RivalState.Of(avatar.Root).AnimationIncomplete);
            bool listed = RivalState.Packages.Remove(Package);
            try { Assert.IsTrue(RivalState.Of(avatar.Root).AnimationIncomplete); }
            finally { if (listed) RivalState.Packages.Add(Package); }
        }

        // The whole editor session shares Unity's own Quad and Cube.
        [Test]
        public void UnitysOwnMeshesAreNeverTheBuilds()
        {
            BuildOwnership.Begin();
            Assert.IsFalse(BuildOwnership.IsBuildOwned(Resources.GetBuiltinResource<Mesh>("Quad.fbx")));
            Assert.IsTrue(BuildOwnership.IsBuildOwned(new Mesh()));
        }

        // An earlier build's list misses everything made since, so each build takes its own.
        [Test]
        public void AMeshMadeSinceTheLastBuildIsStillTheCreators()
        {
            BuildOwnership.Begin();
            var avatar = NewAvatar();
            avatar.Plain("Patch", avatar.Panel("Patch", Middle), avatar.Root.transform, avatar.Material("Skin", avatar.Picture("Skin")));
            Same(avatar);
        }

        // The SDK refuses an ID outside its range by throwing, after numbering everything.
        [Test]
        public void ABadNetworkIdDoesNotStopTheOtherPasses()
        {
            var avatar = NewAvatar();
            var tail = avatar.Bone("Tail", avatar.Hips, Vector3.back);
            avatar.Bone("Tail end", tail, Vector3.back);
            var bone = avatar.PhysBone(tail);
            avatar.Skinned("Coat", avatar.Panel("Coat", Middle), tail, avatar.Material("Coat", null, Color.gray));
            avatar.Descriptor.NetworkIDCollection.Add(new NetworkIDPair { gameObject = tail.gameObject, ID = 5, SerializedTypeNames = new List<string> { bone.GetType().FullName } });
            var built = Build(avatar);
            built.DoesNotSay("stopped part-way");
            built.Says("A PhysBone ID saved on this avatar is not valid");
            Assert.GreaterOrEqual(built.Root.GetComponent<VRC.SDKBase.VRC_AvatarDescriptor>().NetworkIDCollection.Single().ID, 10);
        }

        // Users are told to switch the component off, which takes a checkbox.
        [Test]
        public void TheComponentCanBeSwitchedOff()
        {
            Assert.AreEqual(1, EditorUtility.GetObjectEnabled(NewAvatar().Settings));
        }
    }
}

// Stand-ins for a later optimizer, whose component is in no namespace.
internal sealed class StandInOptimizer : MonoBehaviour { }

internal sealed class StandInWithExclusions : MonoBehaviour
{
    public List<Transform> ExcludeTransforms = new List<Transform>();
    public List<bool> ExcludeTransformChildren = new List<bool>();
}

// Makes Arclight look for a later optimizer under another name.
internal sealed class OptimizerName : IDisposable
{
    private readonly string real = D4rkOrdering.ComponentName;

    // The folder is worked out once per session, so before the name changes.
    internal OptimizerName(string name) { _ = D4rkOrdering.TrashBin; D4rkOrdering.ComponentName = name; }
    public void Dispose() => D4rkOrdering.ComponentName = real;
}

// A later optimizer in its own assembly: its component as the versions have it, and a settings class with one switch.
internal sealed class OptimizerVersion : IDisposable
{
    internal readonly Type Component;
    internal readonly string Settings;
    private readonly OptimizerName name;

    internal OptimizerVersion(string settings, string property, bool value, bool newer = true)
    {
        Settings = settings;
        string own = "Optimizer" + Guid.NewGuid().ToString("N"); // An assembly stays loaded until the editor reloads its scripts.
        var module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(own), AssemblyBuilderAccess.Run).DefineDynamicModule(own);
        var component = module.DefineType(own, TypeAttributes.Public);
        component.DefineField("ExcludeTransforms", typeof(List<Transform>), FieldAttributes.Public);
        var nested = newer ? component.DefineNestedType("Settings", TypeAttributes.NestedPublic) : null;
        Component = component.CreateType();
        nested?.CreateType();
        if (settings != null)
        {
            var type = module.DefineType(settings, TypeAttributes.Public);
            var getter = type.DefineMethod("get_" + property, MethodAttributes.Public | MethodAttributes.Static, typeof(bool), Type.EmptyTypes);
            var code = getter.GetILGenerator();
            code.Emit(value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            code.Emit(OpCodes.Ret);
            type.DefineProperty(property, PropertyAttributes.None, typeof(bool), null).SetGetMethod(getter);
            type.CreateType();
        }
        name = new OptimizerName(own);
    }

    public void Dispose() => name.Dispose();
}
