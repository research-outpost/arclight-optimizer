using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Dance worlds play their own clips: those move blend shapes by name on the mesh "Body" and switch the second and third FX layer off. Nothing on
    // the avatar shows it, so only the setting can keep what they need.
    internal sealed class MmdTests : AvatarTests
    {
        [TestCase(true)]
        [TestCase(false)]
        public void WhatDanceWorldsUseStays(bool keep)
        {
            var avatar = NewAvatar();
            Assert.IsTrue(avatar.Settings.keepMmdShapes, "It is on by default.");
            avatar.Settings.keepMmdShapes = keep;
            var body = avatar.Panel("Body", new Vector3(0, .9f, 0), .8f);
            TestAvatar.AddShape(body, "まばたき", new Vector3(0, .02f, 0), v => v.y > 1.1f);
            TestAvatar.AddShape(body, "Unused", new Vector3(.1f, 0, 0));
            avatar.Skinned("Body", body, avatar.Hips, avatar.Material("Skin", avatar.Picture("Skin")));
            var worn = new[] { "Hat", "Scarf", "Mask", "Bow", "Pin" };
            for (int i = 0; i < worn.Length; i++)
                avatar.ToggleObject(worn[i], avatar.Plain(worn[i], avatar.Panel(worn[i], new Vector3(-.5f + .25f * i, 1.5f, .05f), .2f), avatar.Head, avatar.Material(worn[i], null, Color.HSVToRGB(i / 5f, .8f, .8f))).gameObject);

            var built = Same(avatar);

            var mesh = built.Find("Body").GetComponent<SkinnedMeshRenderer>().sharedMesh;
            CollectionAssert.AreEqual(keep ? new[] { "まばたき" } : new string[0], Enumerable.Range(0, mesh.blendShapeCount).Select(mesh.GetBlendShapeName));
            var layers = built.Fx.layers.Select(l => l.name).ToList();
            Assert.AreEqual(keep ? 5 : 2, layers.Count, string.Join(", ", layers)); // One holds the values of the two that are switched off. The rest is folded into one.
            if (keep) CollectionAssert.AreEqual(new[] { "Base Layer", "Hat", "Scarf" }, layers.Take(3));
        }
    }
}
