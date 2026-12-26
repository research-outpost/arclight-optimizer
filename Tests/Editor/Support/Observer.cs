using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // What an avatar shows and does, from the outside only. Knows nothing of how Arclight works, so it can judge every pass: avatars that look, sound
    // and move the same give equal observations however different their objects. Per state (menu parameter values): drawn triangles in world space,
    // pictures from fixed cameras through the real shaders, and everything else running that matters, such as sounds and PhysBones (see Part).
    internal sealed class Observation
    {
        internal sealed class Moment
        {
            public string State;
            public List<Vector3[]> Triangles;
            public List<byte[]> Pictures;
            public List<Part> Running;
        }

        public readonly List<Moment> Moments = new List<Moment>();
        public string Menu; // And the parameters it sets.
        public const int Size = 192, Over = 4; // Drawn at Over times the size and averaged, or roundings of a millionth flip edge pixels.
        private static readonly Vector3[] From = { new Vector3(0, 0, 1), new Vector3(0, 0, -1), new Vector3(1, .3f, 1).normalized, new Vector3(-1, -.2f, .4f).normalized };

        // Leaves the avatar in its last state: observe a copy that is thrown away.
        public static Observation Of(GameObject root, IEnumerable<(string Name, Dictionary<string, float> Values)> states)
        {
            var result = new Observation();
            var descriptor = root.GetComponent<VRCAvatarDescriptor>();
            result.Menu = DescribeMenu(descriptor ? descriptor.expressionsMenu : null) + DescribeParameters(descriptor ? descriptor.expressionParameters : null);
            root.SetActive(true);
            foreach (var skin in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                // Several pictures are drawn in one editor frame; without this a mesh keeps the pose of the first.
                skin.forceMatrixRecalculationPerRender = true;
            }
            var animator = root.GetComponent<Animator>();
            var fx = descriptor && descriptor.customizeAnimationLayers ? descriptor.baseAnimationLayers.Where(l => l.type == VRCAvatarDescriptor.AnimLayerType.FX && !l.isDefault).Select(l => l.animatorController).FirstOrDefault() : null;
            if (animator && fx)
            {
                animator.avatar = null; animator.applyRootMotion = false; animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                animator.runtimeAnimatorController = fx;
                animator.Rebind();
            }
            using (var studio = new Studio())
                foreach (var (name, values) in states)
                {
                    if (animator && fx) Pose(animator, values);
                    var running = Part.Of(root, Movers(root), animator ? fx : null); // First: it starts the particles that the pictures show.
                    result.Moments.Add(new Moment { State = name, Triangles = Drawn(root), Pictures = From.Select(studio.Draw).ToList(), Running = running });
                }
            return result;
        }

        private static void Pose(Animator animator, Dictionary<string, float> values)
        {
            foreach (var p in animator.parameters)
            {
                if (!values.TryGetValue(p.name, out float value)) value = p.type == AnimatorControllerParameterType.Float ? p.defaultFloat : p.type == AnimatorControllerParameterType.Int ? p.defaultInt : p.defaultBool ? 1 : 0;
                if (animator.IsParameterControlledByCurve(p.nameHash)) continue;
                if (p.type == AnimatorControllerParameterType.Float) animator.SetFloat(p.nameHash, value);
                else if (p.type == AnimatorControllerParameterType.Int) animator.SetInteger(p.nameHash, Mathf.RoundToInt(value));
                else if (p.type == AnimatorControllerParameterType.Bool) animator.SetBool(p.nameHash, value != 0);
            }
            for (int i = 0; i < 20; i++) animator.Update(.1f);
        }

        // Every triangle a visible renderer draws, in world space. A slot without a material draws nothing; slots beyond the last
        // submesh draw the last one again.
        internal static List<Vector3[]> Drawn(GameObject root)
        {
            var result = new List<Vector3[]>();
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(false).Where(r => r.enabled))
                foreach (var (corners, _) in Triangles(renderer)) result.Add(corners);
            return result;
        }

        internal static IEnumerable<(Vector3[] Corners, int[] Vertices)> Triangles(Renderer renderer)
        {
            var source = renderer is SkinnedMeshRenderer skinned ? skinned.sharedMesh : renderer.GetComponent<MeshFilter>() ? renderer.GetComponent<MeshFilter>().sharedMesh : null;
            if (!source) yield break;
            Vector3[] positions;
            if (renderer is SkinnedMeshRenderer skin)
            {
                var baked = new Mesh();
                skin.BakeMesh(baked, true);
                positions = baked.vertices.Select(skin.transform.localToWorldMatrix.MultiplyPoint3x4).ToArray();
                Object.DestroyImmediate(baked);
            }
            else positions = Vertices(source).Select(renderer.transform.localToWorldMatrix.MultiplyPoint3x4).ToArray();
            var materials = renderer.sharedMaterials;
            using (var data = MeshUtility.AcquireReadOnlyMeshData(source)) // Reads meshes whose Read/Write is off too.
                for (int slot = 0; slot < materials.Length; slot++)
                {
                    if (!materials[slot]) continue;
                    int sub = Mathf.Min(slot, source.subMeshCount - 1);
                    if (data[0].GetSubMesh(sub).topology != MeshTopology.Triangles) continue;
                    var indices = new Unity.Collections.NativeArray<int>(data[0].GetSubMesh(sub).indexCount, Unity.Collections.Allocator.Temp);
                    data[0].GetIndices(indices, sub);
                    var list = indices.ToArray();
                    indices.Dispose();
                    for (int i = 0; i + 2 < list.Length; i += 3)
                    {
                        var t = new[] { positions[list[i]], positions[list[i + 1]], positions[list[i + 2]] };
                        if (Vector3.Cross(t[1] - t[0], t[2] - t[0]).magnitude > 1e-9f) yield return (t, new[] { list[i], list[i + 1], list[i + 2] });
                    }
                }
        }

        internal static Vector3[] Vertices(Mesh mesh)
        {
            using (var data = MeshUtility.AcquireReadOnlyMeshData(mesh))
            {
                var vertices = new Unity.Collections.NativeArray<Vector3>(mesh.vertexCount, Unity.Collections.Allocator.Temp);
                data[0].GetVertices(vertices);
                var list = vertices.ToArray();
                vertices.Dispose();
                return list;
            }
        }

        // The transforms that move something an enabled renderer draws.
        private static HashSet<Transform> Movers(GameObject root)
        {
            var result = new HashSet<Transform>();
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(false).Where(r => r.enabled))
            {
                if (!(renderer is SkinnedMeshRenderer skin)) { result.Add(renderer.transform); continue; }
                if (!skin.sharedMesh) continue;
                var bones = skin.bones;
                if (bones.Length == 0) { result.Add(renderer.transform); continue; }
                var used = new HashSet<int>(Triangles(skin).SelectMany(t => t.Vertices));
                using (var counts = skin.sharedMesh.GetBonesPerVertex())
                using (var weights = skin.sharedMesh.GetAllBoneWeights())
                    for (int v = 0, w = 0; v < counts.Length; v++)
                        for (int k = 0; k < counts[v]; k++, w++)
                            if (used.Contains(v) && weights[w].weight > 0 && weights[w].boneIndex < bones.Length && bones[weights[w].boneIndex]) result.Add(bones[weights[w].boneIndex]);
            }
            return result;
        }

        private static string DescribeMenu(VRCExpressionsMenu menu, int depth = 0)
        {
            if (!menu || depth > 8) return "";
            var text = new StringBuilder();
            foreach (var c in menu.controls)
                text.Append(' ', depth * 2).Append(c.name).Append(' ').Append(c.type).Append(' ').Append(c.parameter?.name).Append('=').Append(c.value.ToString("0.###")).Append(' ')
                    .Append(string.Join("|", (c.subParameters ?? Array.Empty<VRCExpressionsMenu.Control.Parameter>()).Select(p => p?.name))).Append(Icon(c.icon)).Append('\n').Append(DescribeMenu(c.subMenu, depth + 1));
            return text.ToString();
        }

        // An icon by its size and what it shows; which asset holds it does not matter.
        private static string Icon(Texture2D icon)
        {
            if (!icon) return "";
            var target = RenderTexture.GetTemporary(icon.width, icon.height, 0, RenderTextureFormat.ARGB32);
            var read = new Texture2D(icon.width, icon.height, TextureFormat.RGBA32, false);
            var before = RenderTexture.active;
            Graphics.Blit(icon, target);
            RenderTexture.active = target;
            read.ReadPixels(new Rect(0, 0, icon.width, icon.height), 0, 0);
            RenderTexture.active = before;
            string shown = Hash128.Compute(read.GetRawTextureData()).ToString();
            RenderTexture.ReleaseTemporary(target); Object.DestroyImmediate(read);
            return " icon " + icon.width + "x" + icon.height + " " + shown;
        }

        private static string DescribeParameters(VRCExpressionParameters list) => !list ? "" :
            string.Concat(list.parameters.Select(p => "parameter " + p.name + " " + p.valueType + " " + p.defaultValue.ToString("0.###") + (p.saved ? " saved" : "") + (p.networkSynced ? " synced" : "") + "\n"));

        // --- Comparing ---

        // What differs, in words; null: nothing. tolerance: vertex offset, in metres. shade: offset of a pixel's channel, of 255; a handful of
        // silhouette pixels may exceed it. changedPixels: pixels of a picture that may differ at all, so a loss too weak to see in one is still seen
        // in many. sound: clip offset, as a part of its strength (see Heard).
        // The same avatar built twice without Arclight gives equal pictures and vertices: no allowance for Unity's noise. Measured over the suite, a
        // default build moves no vertex by 1e-7 m and changes at most 30 of a picture's 36,864 pixels; 88 where islands touch without padding,
        // repaired on purpose. Options that cost something are beyond the limits: Trim Mesh Precision moves vertices by 3e-6 m, the weakest texture
        // option changes 358 pixels, none by more than 3.
        public string DifferenceTo(Observation other, float tolerance = 2e-6f, int shade = 6, int strayPixels = 6, int changedPixels = 184, double? sound = null)
        {
            var problems = new List<string>();
            if (Menu != other.Menu) problems.Add("the menu changed:\n" + Menu + "--- now ---\n" + other.Menu);
            for (int i = 0; i < Moments.Count; i++)
            {
                Moment a = Moments[i], b = other.Moments[i];
                string geometry = CompareTriangles(a.Triangles, b.Triangles, tolerance);
                if (geometry != null) problems.Add("[" + a.State + "] " + geometry);
                for (int v = 0; v < a.Pictures.Count; v++)
                {
                    var (worst, pixels, changed) = ComparePictures(a.Pictures[v], b.Pictures[v], shade);
                    if (pixels > strayPixels) problems.Add("[" + a.State + "] picture " + v + ": " + pixels + " pixels off by more than " + shade + ", the worst by " + worst);
                    else if (changed > changedPixels) problems.Add("[" + a.State + "] picture " + v + ": " + changed + " pixels are not the same, the worst off by " + worst);
                }
                if (Part.Compare(a.Running, b.Running, sound) is string running) problems.Add("[" + a.State + "] running parts:\n  " + running);
            }
            return problems.Count == 0 ? null : string.Join("\n", problems.Take(12));
        }

        internal static (int Worst, int Pixels, int Changed) ComparePictures(byte[] a, byte[] b, int shade)
        {
            int worst = 0, pixels = 0, changed = 0;
            for (int i = 0; i < a.Length; i += 4)
            {
                int off = Math.Max(Math.Abs(a[i] - b[i]), Math.Max(Math.Abs(a[i + 1] - b[i + 1]), Math.Abs(a[i + 2] - b[i + 2])));
                worst = Math.Max(worst, off);
                if (off > shade) pixels++;
                if (off > 0) changed++;
            }
            return (worst, pixels, changed);
        }

        // Every triangle has its own partner in the other list: same corners, same turning direction.
        internal static string CompareTriangles(List<Vector3[]> a, List<Vector3[]> b, float tolerance)
        {
            const float cell = .01f;
            Vector3Int Cell(Vector3 p) => Vector3Int.FloorToInt(p / cell);
            Vector3 Middle(Vector3[] t) => (t[0] + t[1] + t[2]) / 3;
            var free = new Dictionary<Vector3Int, List<Vector3[]>>();
            foreach (var t in b) { var c = Cell(Middle(t)); if (!free.TryGetValue(c, out var list)) free[c] = list = new List<Vector3[]>(); list.Add(t); }
            int missing = 0; Vector3 where = default;
            bool Same(Vector3[] x, Vector3[] y)
            {
                for (int turn = 0; turn < 3; turn++)
                    if (Enumerable.Range(0, 3).All(k => (x[k] - y[(k + turn) % 3]).magnitude <= tolerance)) return true;
                return false;
            }
            foreach (var t in a)
            {
                bool found = false;
                var c = Cell(Middle(t));
                for (int dx = -1; dx <= 1 && !found; dx++) for (int dy = -1; dy <= 1 && !found; dy++) for (int dz = -1; dz <= 1 && !found; dz++)
                    if (free.TryGetValue(c + new Vector3Int(dx, dy, dz), out var list)) { int i = list.FindIndex(o => Same(t, o)); if (i >= 0) { list.RemoveAt(i); found = true; } }
                if (!found) { missing++; where = Middle(t); }
            }
            int extra = free.Values.Sum(l => l.Count);
            return missing + extra == 0 ? null : missing + " of " + a.Count + " triangles are gone or moved (one was at " + where.ToString("0.000") + "), " + extra + " are new or moved";
        }

        private sealed class Studio : IDisposable
        {
            private readonly GameObject rig = new GameObject("Studio");
            private readonly Camera camera;
            private readonly RenderTexture target;
            private readonly Texture2D read = new Texture2D(Size, Size, TextureFormat.RGBA32, false);
            private readonly Material floorMaterial;
            private readonly CommandBuffer still = new CommandBuffer { name = "Hold time still" };

            public Studio()
            {
                camera = new GameObject("Camera").AddComponent<Camera>();
                camera.transform.SetParent(rig.transform);
                camera.enabled = false; camera.fieldOfView = 25; camera.nearClipPlane = .1f; camera.farClipPlane = 30;
                camera.clearFlags = CameraClearFlags.SolidColor; camera.backgroundColor = new Color(.25f, .3f, .35f, 1); camera.allowHDR = false; camera.allowMSAA = false;
                target = new RenderTexture(Size * Over, Size * Over, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
                camera.targetTexture = target;
                var light = new GameObject("Light").AddComponent<Light>();
                light.transform.SetParent(rig.transform);
                light.type = LightType.Directional; light.transform.rotation = Quaternion.Euler(40, 200, 0); light.shadows = LightShadows.Hard; light.intensity = .9f;
                var floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
                floor.transform.SetParent(rig.transform);
                floor.GetComponent<Renderer>().sharedMaterial = floorMaterial = new Material(Shader.Find("Standard")) { color = Color.grey };
                still.SetGlobalVector("_Time", new Vector4(.5f, 10, 20, 30));
                foreach (var when in new[] { CameraEvent.BeforeDepthTexture, CameraEvent.BeforeForwardOpaque, CameraEvent.BeforeForwardAlpha }) camera.AddCommandBuffer(when, still);
            }

            public byte[] Draw(Vector3 from)
            {
                var centre = new Vector3(0, .9f, 0);
                camera.transform.position = centre + from * 5;
                camera.transform.LookAt(centre);
                camera.Render();
                var before = RenderTexture.active;
                RenderTexture half = RenderTexture.GetTemporary(Size * 2, Size * 2, 0, RenderTextureFormat.ARGB32), small = RenderTexture.GetTemporary(Size, Size, 0, RenderTextureFormat.ARGB32);
                Graphics.Blit(target, half); Graphics.Blit(half, small);
                RenderTexture.active = small;
                read.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
                RenderTexture.active = before;
                RenderTexture.ReleaseTemporary(half); RenderTexture.ReleaseTemporary(small);
                return read.GetRawTextureData();
            }

            public void Dispose()
            {
                camera.targetTexture = null;
                Object.DestroyImmediate(rig); Object.DestroyImmediate(target); Object.DestroyImmediate(read); Object.DestroyImmediate(floorMaterial);
                still.Dispose();
            }
        }
    }
}
