using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class InspectorTests : AvatarTests
    {
        private static readonly TextureOptimizerInspector.Option[] Shown = TextureOptimizerInspector.Groups.SelectMany(g => g.Options).ToArray();

        [Test]
        public void EverySettingIsShownOnceAndExplained()
        {
            using (var component = new SerializedObject(NewAvatar().Settings))
            {
                var fields = new List<string>();
                var property = component.GetIterator();
                for (bool more = property.NextVisible(true); more; more = property.NextVisible(false))
                    if (property.name != "m_Script") fields.Add(property.name);
                CollectionAssert.AreEquivalent(fields, Shown.Select(o => o.Field));
                foreach (var option in Shown)
                {
                    string tooltip = component.FindProperty(option.Field).tooltip;
                    Assert.IsNotEmpty(tooltip, option.Label);
                    if (option.For == null) Assert.AreEqual(option.PcOnly, tooltip.StartsWith("PC only", StringComparison.Ordinal), option.Label);
                }
            }
        }

        // Switched off, Arclight does not stop the build.
        [TestCase(true)]
        [TestCase(false)]
        public void TheOtherOptimizerIsOnlyAProblemWhileArclightIsOn(bool on)
        {
            var avatar = NewAvatar();
            avatar.Root.AddComponent<Anatawa12.AvatarOptimizer.StandInComponent>();
            avatar.Settings.enabled = on;
            string said = TextureOptimizerInspector.Conflict(avatar.Settings);
            if (on) StringAssert.EndsWith("or switch off or remove this one.", said); else Assert.IsNull(said);
        }

        private sealed class Host : EditorWindow
        {
            internal UnityEditor.Editor Shown;
            private void OnGUI() { if (Shown) Shown.OnInspectorGUI(); }
        }

        // A project opened with an older Arclight holds a size this one does not know. Drawing must neither complain nor change it.
        [Test]
        public void DrawingLeavesASizeOfANewerVersionAlone()
        {
            var settings = NewAvatar().Settings;
            settings.textureSizeCap = (TextureSizeCap)8192;
            var host = UnityEngine.ScriptableObject.CreateInstance<Host>();
            host.Shown = UnityEditor.Editor.CreateEditor(settings);
            var keys = TextureOptimizerInspector.Groups.Select(g => TextureOptimizerInspector.OpenKey(g.Title)).ToArray();
            var open = keys.Select(k => EditorPrefs.GetBool(k)).ToArray();
            foreach (string key in keys) EditorPrefs.SetBool(key, true); // A closed group draws none of its options.
            try
            {
                host.ShowPopup();
                var view = typeof(EditorWindow).GetField("m_Parent", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(host);
                view.GetType().GetMethod("RepaintImmediately", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null).Invoke(view, null);
            }
            finally
            {
                for (int i = 0; i < keys.Length; i++) EditorPrefs.SetBool(keys[i], open[i]);
                UnityEngine.Object.DestroyImmediate(host.Shown);
                host.Close();
            }
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
            Assert.AreEqual((TextureSizeCap)8192, settings.textureSizeCap);
        }

        // What is on has to be seen while its group is closed.
        [Test]
        public void AClosedGroupSaysHowManyOptionsAreOn()
        {
            var settings = NewAvatar().Settings;
            string Counts() { using (var component = new SerializedObject(settings)) return string.Join(" ", TextureOptimizerInspector.Groups.Select(g => TextureOptimizerInspector.CountOn(component, g.Options))); }
            Assert.AreEqual("0 0 0 1", Counts(), "Only MMD Support is on by default.");
            settings.textureSizeCap = (TextureSizeCap)8192; // One of a newer version.
            settings.compactStrength = CompactStrength.Gentle; // Does nothing without Compact Textures.
            settings.thinDances = true;
            settings.writeDefaults = WriteDefaults.AllOn;
            settings.exclude.Add(settings.transform);
            Assert.AreEqual("1 0 1 3", Counts());
        }

        // A list is no use where nobody looks for it.
        [Test]
        public void AListComesAfterTheOptionsItBelongsTo()
        {
            var order = Shown.Select(o => o.Field).ToList();
            foreach (var option in Shown.Where(o => o.For != null))
                Assert.Greater(order.IndexOf(option.Field), option.For.Max(order.IndexOf), option.Label);
        }
    }
}

// Arclight knows that optimizer's components by their namespace.
namespace Anatawa12.AvatarOptimizer
{
    internal sealed class StandInComponent : UnityEngine.MonoBehaviour { }
}
