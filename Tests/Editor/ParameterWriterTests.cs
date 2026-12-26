using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Values VRChat writes into the animator, which no menu or clip shows.
    internal sealed class ParameterWriterTests : AvatarTests
    {
        private static VRCContactReceiver Receiver(TestAvatar avatar, string parameter)
        {
            var receiver = avatar.Bone("Receiver", avatar.Head, Vector3.zero).gameObject.AddComponent<VRCContactReceiver>();
            receiver.parameter = parameter;
            receiver.radius = .1f;
            receiver.collisionTags = new List<string> { "Hand" };
            return receiver;
        }

        // As VRCFury's sockets do: one value of a receiver picks which of the others is switched on.
        [TestCase(false)]
        [TestCase(true)]
        public void AReceiverReadThroughAnAdvancedOutputStays(bool forApps)
        {
            var avatar = NewAvatar();
            avatar.Settings.keepOscParameters = forApps;
            Receiver(avatar, "Touch");
            avatar.Parameter("Touch_PointSeparation", AnimatorControllerParameterType.Float, expression: false);
            var lamp = avatar.Plain("Lamp", avatar.Panel("Lamp", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Lamp", avatar.Picture("Lamp")));
            AnimationClip Pose(string name, float y) => avatar.Clip(name, (lamp.transform, typeof(Transform), "m_LocalPosition.y", TestAvatar.Still(y)));
            var tree = new BlendTree { name = "Reach", blendType = BlendTreeType.Simple1D, blendParameter = "Touch_PointSeparation", useAutomaticThresholds = false };
            AssetDatabase.AddObjectToAsset(tree, avatar.Fx);
            tree.children = new[] { new ChildMotion { motion = Pose("Near", 0), threshold = 0, timeScale = 1 }, new ChildMotion { motion = Pose("Far", .2f), threshold = 1, timeScale = 1 } };
            avatar.Layer("Reach").stateMachine.AddState("Reach").motion = tree;
            avatar.States.Add(("reached for", new Dictionary<string, float> { ["Touch_PointSeparation"] = 1 }));
            Assert.AreEqual(1, Same(avatar).All<VRCContactReceiver>().Length);
        }

        private static Component Tail(TestAvatar avatar, string parameter)
        {
            var tail = avatar.Bone("Tail", avatar.Hips, new Vector3(0, 0, -.1f));
            var bone = avatar.PhysBone(tail, parameter);
            avatar.Skinned("Tail", avatar.Panel("Tail", new Vector3(0, 1, 0)), avatar.Bone("Tail tip", tail, new Vector3(0, 0, -.2f)), avatar.Material("Tail", avatar.Picture("Tail")));
            return bone;
        }

        [Test]
        public void ValuesNothingReadsGo()
        {
            var avatar = NewAvatar();
            Receiver(avatar, "Headpat");
            avatar.Parameter("Headpat_ProximitySpeed", AnimatorControllerParameterType.Float, expression: false); // Declared, never read.
            Tail(avatar, "Tail");
            var built = Build(avatar);
            Assert.IsEmpty(built.All<VRCContactReceiver>());
            Assert.AreEqual("", built.All<VRCPhysBone>().Single().parameter);
            Assert.IsFalse(built.Fx.parameters.Any(p => p.name == "Headpat_ProximitySpeed"));
            built.Says("Removed 1 contact receiver and 1 PhysBone parameter that nothing on the avatar uses.");
        }

        internal sealed class LaterTool : MonoBehaviour { public string reads; public Object brings; }

        // What keeps both, one reason at a time.
        [TestCase("an expression parameter", "")]
        [TestCase("an expression parameter", "_Angle")]
        [TestCase("a component a later tool reads", "")]
        [TestCase("a component a later tool reads", "_Angle")]
        [TestCase("a blend tree a later tool brings", "")]
        [TestCase("a controller a later tool brings", "")]
        [TestCase("a condition", "_Angle")]
        [TestCase("a controller of another component", "_Angle")]
        [TestCase("an Udon gadget", "")]
        public void ValuesSomethingCanReadStay(string reader, string ending)
        {
            var avatar = NewAvatar();
            Receiver(avatar, "Headpat");
            Tail(avatar, "Tail");
            foreach (string name in new[] { "Headpat" + ending, "Tail" + ending })
                switch (reader)
                {
                    case "an expression parameter": avatar.Parameter(name, AnimatorControllerParameterType.Float, expression: true); break;
                    case "a component a later tool reads": avatar.Head.gameObject.AddComponent<LaterTool>().reads = name; break;
                    case "a blend tree a later tool brings": avatar.Head.gameObject.AddComponent<LaterTool>().brings = avatar.Asset(new BlendTree(), "Tree " + name); break;
                    case "a controller a later tool brings": avatar.Head.gameObject.AddComponent<LaterTool>().brings = avatar.Asset(new AnimatorController(), "Controller " + name); break;
                    case "an Udon gadget": if (!avatar.Head.GetComponent<HiddenPhysBoneTests.UdonGadget>()) avatar.Head.gameObject.AddComponent<HiddenPhysBoneTests.UdonGadget>(); break;
                    case "a condition":
                        avatar.Parameter(name, AnimatorControllerParameterType.Float, expression: false);
                        var machine = avatar.Layer(name).stateMachine;
                        machine.AddState("Idle").AddTransition(machine.AddState("Reached")).AddCondition(AnimatorConditionMode.Greater, .5f, name);
                        var lamp = avatar.Plain("Lamp " + name, avatar.Panel("Lamp " + name, new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Lamp " + name, null, Color.gray));
                        machine.states.Single(s => s.state.name == "Reached").state.motion = avatar.Clip("Reached " + name, (lamp.transform, typeof(Transform), "m_LocalPosition.y", TestAvatar.Still(.2f)));
                        break;
                    default:
                        var controller = avatar.Asset(new AnimatorController(), "Seat " + name);
                        controller.AddParameter(name, AnimatorControllerParameterType.Float);
                        controller.AddLayer("Base");
                        avatar.Bone("Seat " + name, avatar.Hips, Vector3.zero).gameObject.AddComponent<VRCStation>().animatorController = controller;
                        break;
                }
            var built = Build(avatar);
            Assert.AreEqual("Headpat", built.All<VRCContactReceiver>().Single().parameter);
            Assert.AreEqual("Tail", built.All<VRCPhysBone>().Single().parameter);
            built.DoesNotSay("that nothing on the avatar uses");
        }

        // Known by its name. VRCFury does not build this avatar, as when switched off, so what its component holds stays out.
        internal sealed class VRCFuryStandIn : MonoBehaviour { public Object brings; }

        [Test]
        public void AControllerVrcfuryWillNotBringKeepsNothing()
        {
            var avatar = NewAvatar();
            Receiver(avatar, "Headpat");
            Tail(avatar, "Tail");
            avatar.Head.gameObject.AddComponent<VRCFuryStandIn>().brings = avatar.Asset(new AnimatorController(), "Full Controller");
            var built = Build(avatar);
            Assert.IsEmpty(built.All<VRCContactReceiver>());
            Assert.AreEqual("", built.All<VRCPhysBone>().Single().parameter);
        }

        // What a known app reads over OSC. Receiver and PhysBone send the same name: neither reads it for the other.
        [TestCase("OGB/Socket/Front/TouchSelf", ExpectedResult = true)]
        [TestCase("OGB/Plug/Front/DepthOthers", ExpectedResult = true)]
        [TestCase("OGB/Touch/Head/Self", ExpectedResult = true)]
        [TestCase("OGB/Orf/Front/TouchSelf", ExpectedResult = true)]
        [TestCase("OGB/Pen/Front/TouchSelf", ExpectedResult = true)]
        [TestCase("ogb/socket/front/touchself", ExpectedResult = true)]
        [TestCase("VFH/Zone/Touch/Front/Self", ExpectedResult = true)]
        [TestCase("TPS_Internal/Pen/VF1/RootRoot", ExpectedResult = true)]
        [TestCase("bOSC/v2/VestFront/0", ExpectedResult = true)]
        [TestCase("bOSC/v2m/VestFront/0", ExpectedResult = true)]
        [TestCase("bOSC_v1_VestFront_0", ExpectedResult = true)]
        [TestCase("bHapticsOSC_Vest_Front_1", ExpectedResult = true)]
        [TestCase("ShockOsc/Leg", ExpectedResult = true)]
        [TestCase("VRCOSC/PiShock/Leg", ExpectedResult = true)]
        [TestCase("pat_left", ExpectedResult = true)]
        [TestCase("pat_right", ExpectedResult = true)]
        [TestCase("proximity_01", ExpectedResult = true)]
        [TestCase("proximity_1", ExpectedResult = true)]
        [TestCase("Leash", ExpectedResult = true)]
        [TestCase("Leash_North", ExpectedResult = true)]
        [TestCase("Leash_Z+", ExpectedResult = true)]
        [TestCase("Leash_Z-", ExpectedResult = true)]
        [TestCase("Leash_X+", ExpectedResult = true)]
        [TestCase("Leash_X-", ExpectedResult = true)]
        [TestCase("Leash_Y+", ExpectedResult = true)]
        [TestCase("Leash_Y-", ExpectedResult = true)]
        [TestCase("owo_pro/arm_l/depth", ExpectedResult = true)]
        [TestCase("Shockwave_52", ExpectedResult = true)]
        [TestCase("Haptics/Nodes/9ufNnCDJB1", ExpectedResult = true)]
        [TestCase("HapticFootLeft", ExpectedResult = true)]
        [TestCase("haptX-headTop", ExpectedResult = true)]
        [TestCase("PatMe/L", ExpectedResult = true)]
        [TestCase("LovenseHaptics", ExpectedResult = true)]
        [TestCase("pishock/Touchpoint_1", ExpectedResult = true)]
        [TestCase("Shocky/Shock/leftleg", ExpectedResult = true)]
        [TestCase("DG-LAB/UpperLeg_L", ExpectedResult = true)]
        [TestCase("Shock/TouchAreaA", ExpectedResult = true)]
        [TestCase("pcs/contact/proximityA", ExpectedResult = true)]
        [TestCase("lms-penis-proximityA", ExpectedResult = true)]
        [TestCase("EarLDis", ExpectedResult = true)]
        [TestCase("Leash_Up", ExpectedResult = false)]
        [TestCase("Leashed", ExpectedResult = false)]
        [TestCase("HapticGlove", ExpectedResult = false)]
        [TestCase("Shock", ExpectedResult = false)]
        [TestCase("Headpat", ExpectedResult = false)]
        [TestCase("patting", ExpectedResult = false)]
        [TestCase("pat_leftover", ExpectedResult = false)]
        [TestCase("pat_middle", ExpectedResult = false)]
        [TestCase("proximity_", ExpectedResult = false)]
        [TestCase("proximity_ear", ExpectedResult = false)]
        [TestCase("proximity_01_ear", ExpectedResult = false)]
        [TestCase("ShockOscar", ExpectedResult = false)]
        [TestCase("My/OGB/Socket/Front/TouchSelf", ExpectedResult = false)]
        public bool ValuesAKnownAppReadsAreStillSent(string parameter)
        {
            var avatar = NewAvatar();
            Receiver(avatar, parameter);
            Tail(avatar, parameter);
            var built = Build(avatar);
            bool stays = built.All<VRCContactReceiver>().Length == 1;
            Assert.AreEqual(stays ? parameter : "", built.All<VRCPhysBone>().Single().parameter);
            return stays;
        }

        // VRChat sends both to apps outside the game.
        [Test]
        public void ValuesOnlyAnAppReadsAreStillSent()
        {
            var avatar = NewAvatar();
            avatar.Settings.keepOscParameters = true;
            Receiver(avatar, "Headpat");
            avatar.Parameter("Headpat_ProximitySpeed", AnimatorControllerParameterType.Float, expression: false);
            Tail(avatar, "Tail");
            var built = Same(avatar);
            Assert.AreEqual("Headpat", built.All<VRCContactReceiver>().Single().parameter);
            Assert.AreEqual("Tail", built.All<VRCPhysBone>().Single().parameter);
            Assert.IsTrue(built.Fx.parameters.Any(p => p.name == "Headpat_ProximitySpeed"));
        }

        // The avatar sets the value of a contact itself, for an app to read.
        [TestCase(true, "Headpat", 1)]
        [TestCase(false, "Headpat", 0)]
        [TestCase(false, "OGB/Touch/Head/Self", 1)]
        public void ADriverOfAValueOnlyAnAppReadsStaysWithIt(bool forApps, string name, int drivers)
        {
            var avatar = NewAvatar();
            avatar.Settings.keepOscParameters = forApps;
            Receiver(avatar, name);
            avatar.Parameter(name + "_ProximitySpeed", AnimatorControllerParameterType.Float, expression: false);
            var lamp = avatar.Plain("Lamp", avatar.Panel("Lamp", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Lamp", avatar.Picture("Lamp")));
            var layer = avatar.ToggleObject("Lamp", lamp.gameObject);
            var driver = layer.stateMachine.states.Single(s => s.state.name == "On").state.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
            driver.parameters.Add(new VRC.SDKBase.VRC_AvatarParameterDriver.Parameter { name = name + "_ProximitySpeed", value = 1 });
            var built = forApps ? Same(avatar) : Build(avatar);
            Assert.AreEqual(drivers, built.All<VRCContactReceiver>().Length);
            Assert.AreEqual(drivers, built.Fx.layers.SelectMany(l => l.stateMachine.states).SelectMany(s => s.state.behaviours).OfType<VRCAvatarParameterDriver>().Count());
        }

        [Test]
        public void AReceiverWithNowhereToWriteGoes()
        {
            var avatar = NewAvatar();
            Receiver(avatar, "");
            Assert.IsEmpty(Same(avatar).All<VRCContactReceiver>());
        }

        // A gauge: a state whose time follows one value, which only VRChat sets.
        [TestCase("Floor_Ratio", ExpectedResult = true)]
        [TestCase("Touch_ProximitySpeed", ExpectedResult = true)]
        [TestCase("JawOpen", ExpectedResult = true)]
        [TestCase("Nobody", ExpectedResult = false)]
        public bool AGaugeOfAValueVRChatWritesKeepsMoving(string parameter)
        {
            var avatar = NewAvatar();
            avatar.Hips.gameObject.AddComponent<VRCRaycast>().Parameter = "Floor";
            Receiver(avatar, "Touch");
            avatar.Settings.keepOscParameters = parameter != "Touch_ProximitySpeed"; // Nothing reads the receiver in the other cases.
            avatar.Descriptor.enableFaceTracking = true;
            avatar.Descriptor.faceTrackingParameterBehaviors = new List<VRCAvatarDescriptor.FaceTrackingParameterBehavior>
            {
                new VRCAvatarDescriptor.FaceTrackingParameterBehavior { targetMode = VRCAvatarDescriptor.ParameterBehaviorTargetMode.ForwardToAnimator, outputParameterName = "JawOpen" },
            };
            avatar.Parameter(parameter, AnimatorControllerParameterType.Float, expression: false);
            var hand = avatar.Plain("Needle", avatar.Panel("Needle", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Needle", avatar.Picture("Needle")));
            avatar.Slider(parameter, (hand.transform, typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0, 0, 1, .2f)));
            if (parameter == "Nobody") avatar.States.Clear(); // It never leaves 0.
            var built = parameter == "Nobody" ? Build(avatar) : Same(avatar);
            return built.Fx.layers.SelectMany(l => l.stateMachine.states).Any(s => s.state.timeParameterActive && s.state.timeParameter == parameter);
        }
    }
}
