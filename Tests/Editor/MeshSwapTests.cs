using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class MeshSwapTests : AvatarTests
    {
        // The animation keeps the mesh it names: a copy with smaller indices would be uploaded beside it.
        [Test]
        public void AMeshAnAnimationSwapsInIsNotUploadedTwice()
        {
            var avatar = NewAvatar();
            Mesh Sign(string name, float size)
            {
                var mesh = avatar.Panel(name, new Vector3(0, 1, 0), size);
                var triangles = mesh.triangles;
                mesh.indexFormat = IndexFormat.UInt32;
                mesh.triangles = triangles;
                EditorUtility.SetDirty(mesh);
                return mesh;
            }
            Mesh open = Sign("Open", .3f), closed = Sign("Closed", .4f);
            var sign = avatar.Plain("Sign", closed, avatar.Root.transform, avatar.Material("Sign", null, Color.gray));
            AnimationClip Show(Mesh mesh)
            {
                var clip = avatar.Clip("Show " + mesh.name);
                AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve(avatar.PathOf(sign.transform), typeof(MeshFilter), "m_Mesh"), new[] { new ObjectReferenceKeyframe { time = 0, value = mesh } });
                return clip;
            }
            avatar.Toggle("Open", Show(closed), Show(open));
            Assert.AreSame(closed, Same(avatar).Meshes.Single());
        }
    }
}
