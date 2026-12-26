using System;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // A wrong comparison here ships a copy that is not the mesh it was made from.
    internal sealed class MeshCopyTests
    {
        private static Mesh Shaped(string name = "Smile", float weight = 100, float move = .1f, float turn = .2f, float bend = .3f)
        {
            var mesh = new Mesh { vertices = new[] { Vector3.zero, Vector3.right, Vector3.up }, triangles = new[] { 0, 1, 2 } };
            mesh.AddBlendShapeFrame("Blink", 100, new[] { Vector3.up, Vector3.zero, Vector3.zero }, null, null);
            mesh.AddBlendShapeFrame(name, weight, new[] { Vector3.zero, Vector3.zero, Vector3.up * move }, new[] { Vector3.zero, Vector3.zero, Vector3.up * turn }, new[] { Vector3.zero, Vector3.zero, Vector3.up * bend });
            return mesh;
        }

        [Test]
        public void OneChangedShapeIsFound()
        {
            Assert.IsTrue(MeshCopy.SameShapes(Shaped(), Shaped()));
            Assert.IsFalse(MeshCopy.SameShapes(Shaped(), Shaped(name: "Frown")));
            Assert.IsFalse(MeshCopy.SameShapes(Shaped(), Shaped(weight: 50)));
            Assert.IsFalse(MeshCopy.SameShapes(Shaped(), Shaped(move: .10001f)));
            Assert.IsFalse(MeshCopy.SameShapes(Shaped(), Shaped(turn: .20001f)));
            Assert.IsFalse(MeshCopy.SameShapes(Shaped(), Shaped(bend: .30001f)));
            Assert.IsTrue(MeshCopy.SameShapes(Shaped(), Shaped(bend: .30001f), tangents: false));
        }

        [Test]
        public void VerticesAreComparedWhereTheyWere()
        {
            Assert.IsTrue(MeshCopy.Same(new[] { 5, 6, 7 }, new[] { 7, 5 }, new[] { 2, 0 }));
            Assert.IsFalse(MeshCopy.Same(new[] { 5, 6, 7 }, new[] { 7, 6 }, new[] { 2, 0 }));
            Assert.IsFalse(MeshCopy.Same(new[] { 5, 6, 7 }, new[] { 5, 6 }));
            Assert.IsTrue(MeshCopy.Same(Array.Empty<int>(), Array.Empty<int>(), new[] { 2, 0 }), "A channel neither mesh has is the same.");
            Assert.IsFalse(MeshCopy.Same(Array.Empty<int>(), new[] { 5, 6 }, new[] { 2, 0 }));
        }

        [Test]
        public void ACopyKeepsNameAndBounds()
        {
            var mesh = Shaped();
            mesh.name = "Body";
            mesh.bounds = new Bounds(Vector3.one, Vector3.one * 9);
            var copy = MeshCopy.Edited(mesh, c => c.vertices = new[] { Vector3.zero, Vector3.right * 5, Vector3.up });
            Assert.AreEqual("Body", copy.name);
            Assert.AreEqual(mesh.bounds, copy.bounds);
        }
    }
}
