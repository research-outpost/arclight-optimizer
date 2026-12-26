using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDK3.Dynamics.PhysBone.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Meshes, materials, textures and controllers are real assets in the fixture's folder, so a build that touches a source file is caught (see
    // SourceAssets). Everything starts at the origin, faces +Z and is about a metre tall: what the Observer's cameras look at.
    internal sealed class TestAvatar
    {
        public readonly string Folder;
        public readonly GameObject Root;
        public readonly VRCAvatarDescriptor Descriptor;
        public readonly AvatarTextureOptimizer Settings;
        public readonly AnimatorController Fx;
        public readonly Transform Hips, Head;
        // Worth looking at: the start, and one per toggle or slider added.
        public readonly List<(string Name, Dictionary<string, float> Values)> States = new List<(string, Dictionary<string, float>)> { ("start", new Dictionary<string, float>()) };
        public IEnumerable<(string Name, Dictionary<string, float> Values)> StatesTwice => States.Concat(States.Select(s => (s.Name + " again", s.Values)));
        private int assets;

        public TestAvatar(string folder, string name = "Test Avatar")
        {
            Folder = folder;
            Root = new GameObject(name);
            Root.AddComponent<Animator>();
            Descriptor = Root.AddComponent<VRCAvatarDescriptor>();
            Descriptor.ViewPosition = new Vector3(0, 1.4f, .1f);
            Settings = Root.AddComponent<AvatarTextureOptimizer>();
            Hips = Bone("Hips", Root.transform, new Vector3(0, .8f, 0));
            Head = Bone("Head", Bone("Chest", Hips, new Vector3(0, .3f, 0)), new Vector3(0, .3f, 0));
            Fx = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/FX.controller"); // Comes with one empty layer.
            Descriptor.customizeAnimationLayers = true;
            VRCAvatarDescriptor.CustomAnimLayer Layer(VRCAvatarDescriptor.AnimLayerType type, RuntimeAnimatorController controller = null) =>
                new VRCAvatarDescriptor.CustomAnimLayer { type = type, isDefault = !controller, animatorController = controller };
            Descriptor.baseAnimationLayers = new[]
            {
                Layer(VRCAvatarDescriptor.AnimLayerType.Base), Layer(VRCAvatarDescriptor.AnimLayerType.Additive), Layer(VRCAvatarDescriptor.AnimLayerType.Gesture),
                Layer(VRCAvatarDescriptor.AnimLayerType.Action), Layer(VRCAvatarDescriptor.AnimLayerType.FX, Fx),
            };
            Descriptor.specialAnimationLayers = new[] { Layer(VRCAvatarDescriptor.AnimLayerType.Sitting), Layer(VRCAvatarDescriptor.AnimLayerType.TPose), Layer(VRCAvatarDescriptor.AnimLayerType.IKPose) };
            Descriptor.customExpressions = true;
            Descriptor.expressionParameters = Asset(ScriptableObject.CreateInstance<VRCExpressionParameters>(), "Parameters");
            Descriptor.expressionParameters.parameters = Array.Empty<VRCExpressionParameters.Parameter>();
            Descriptor.expressionsMenu = Asset(ScriptableObject.CreateInstance<VRCExpressionsMenu>(), "Menu");
        }

        public T Asset<T>(T asset, string name) where T : UnityEngine.Object
        {
            asset.name = name;
            string extension = asset is Material ? ".mat" : asset is AnimationClip ? ".anim" : ".asset";
            AssetDatabase.CreateAsset(asset, Folder + "/" + name + "_" + assets++ + extension);
            return asset;
        }

        // --- Hierarchy ---

        public Transform Bone(string name, Transform parent, Vector3 local)
        {
            var bone = new GameObject(name).transform;
            bone.SetParent(parent, false);
            bone.localPosition = local;
            return bone;
        }

        // Adds arms and legs, humanoid, T-pose. Humanoid bones move, so no pass may fold them.
        public void Humanoid()
        {
            var human = new Dictionary<string, Transform> { ["Hips"] = Hips, ["Spine"] = Head.parent, ["Head"] = Head };
            foreach (var (side, x) in new[] { ("Left", -1f), ("Right", 1f) })
            {
                var arm = human[side + "UpperArm"] = Bone(side + "UpperArm", Head.parent, new Vector3(x * .15f, .2f, 0));
                var elbow = human[side + "LowerArm"] = Bone(side + "LowerArm", arm, new Vector3(x * .2f, 0, 0));
                human[side + "Hand"] = Bone(side + "Hand", elbow, new Vector3(x * .2f, 0, 0));
                var leg = human[side + "UpperLeg"] = Bone(side + "UpperLeg", Hips, new Vector3(x * .1f, -.05f, 0));
                var knee = human[side + "LowerLeg"] = Bone(side + "LowerLeg", leg, new Vector3(0, -.35f, 0));
                human[side + "Foot"] = Bone(side + "Foot", knee, new Vector3(0, -.35f, 0));
            }
            var description = new HumanDescription
            {
                human = human.Select(p => new HumanBone { humanName = p.Key, boneName = p.Value.name, limit = new HumanLimit { useDefaultValues = true } }).ToArray(),
                skeleton = Root.GetComponentsInChildren<Transform>(true).Select(t => new SkeletonBone { name = t.name, position = t.localPosition, rotation = t.localRotation, scale = t.localScale }).ToArray(),
                upperArmTwist = .5f, lowerArmTwist = .5f, upperLegTwist = .5f, lowerLegTwist = .5f, armStretch = .05f, legStretch = .05f,
            };
            var made = AvatarBuilder.BuildHumanAvatar(Root, description);
            if (!made.isValid || !made.isHuman) throw new InvalidOperationException("The test skeleton is not a valid humanoid.");
            Root.GetComponent<Animator>().avatar = Asset(made, "Humanoid");
        }

        // Two toys, each with its own Animator, both playing one clip. fill: what each toy has below it. curve: what the clip drives.
        public void Toys(Action<Transform> fill, EditorCurveBinding curve, float value)
        {
            var clip = new AnimationClip();
            AnimationUtility.SetEditorCurve(clip, curve, Still(value));
            var controller = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Toys.controller");
            controller.layers[0].stateMachine.AddState("Play").motion = Asset(clip, "Toys");
            foreach (string name in new[] { "Left toy", "Right toy" })
            {
                var toy = Bone(name, Root.transform, new Vector3(name == "Left toy" ? -.3f : .3f, 0, 0));
                fill(toy);
                toy.gameObject.AddComponent<Animator>().runtimeAnimatorController = controller;
            }
        }

        public string PathOf(Transform transform) => AnimationUtility.CalculateTransformPath(transform, Root.transform);

        // --- Meshes ---

        // cells x cells quads facing +Z, centred on centre, whose UVs fill the given part of the texture.
        public Mesh Panel(string name, Vector3 centre, float size = .4f, int cells = 4, Rect? uv = null)
        {
            var part = uv ?? new Rect(0, 0, 1, 1);
            var vertices = new List<Vector3>(); var uvs = new List<Vector2>(); var triangles = new List<int>();
            for (int y = 0; y <= cells; y++)
                for (int x = 0; x <= cells; x++)
                {
                    float u = x / (float)cells, v = y / (float)cells;
                    vertices.Add(centre + new Vector3((.5f - u) * size, (v - .5f) * size, 0)); // Seen from the front, +X is on the left.
                    uvs.Add(new Vector2(part.x + u * part.width, part.y + v * part.height));
                }
            int row = cells + 1;
            for (int y = 0; y < cells; y++)
                for (int x = 0; x < cells; x++)
                {
                    int i = y * row + x;
                    triangles.AddRange(new[] { i, i + row, i + 1, i + 1, i + row, i + row + 1 });
                }
            var mesh = new Mesh();
            mesh.SetVertices(vertices); mesh.SetUVs(0, uvs); mesh.SetTriangles(triangles, 0);
            mesh.RecalculateNormals(); mesh.RecalculateTangents(); mesh.RecalculateBounds();
            return Asset(mesh, name);
        }

        // One submesh each.
        public Mesh Join(string name, params Mesh[] parts)
        {
            var mesh = new Mesh();
            mesh.CombineMeshes(parts.Select(p => new CombineInstance { mesh = p, transform = Matrix4x4.identity }).ToArray(), false, true);
            return Asset(mesh, name);
        }

        // Moves every vertex the filter picks (all without one).
        public static void AddShape(Mesh mesh, string name, Vector3 move, Func<Vector3, bool> filter = null, float weight = 100)
        {
            var deltas = mesh.vertices.Select(v => filter == null || filter(v) ? move : Vector3.zero).ToArray();
            mesh.AddBlendShapeFrame(name, weight, deltas, null, null);
        }

        // Each frame moves the picked vertices to its own place at its own weight.
        public static void AddFrames(Mesh mesh, string name, Func<Vector3, bool> filter, params (float Weight, Vector3 Move)[] frames)
        {
            foreach (var (weight, move) in frames) AddShape(mesh, name, move, filter, weight);
        }

        // weights: which bones (by index) hold a vertex, by its position. Mesh coordinates are avatar coordinates.
        public SkinnedMeshRenderer Skinned(string name, Mesh mesh, Transform[] bones, Func<Vector3, BoneWeight> weights, params Material[] materials)
        {
            var renderer = new GameObject(name).AddComponent<SkinnedMeshRenderer>();
            renderer.transform.SetParent(Root.transform, false);
            mesh.boneWeights = mesh.vertices.Select(weights).ToArray();
            mesh.bindposes = bones.Select(b => b.worldToLocalMatrix * renderer.transform.localToWorldMatrix).ToArray();
            renderer.sharedMesh = mesh;
            renderer.bones = bones;
            renderer.rootBone = Hips;
            renderer.sharedMaterials = materials;
            // Every test pose stays in this box, given in the root bone's space.
            renderer.localBounds = new Bounds(new Vector3(0, .2f, 0), Vector3.one * 3);
            EditorUtility.SetDirty(mesh);
            return renderer;
        }

        public SkinnedMeshRenderer Skinned(string name, Mesh mesh, Transform bone, params Material[] materials) =>
            Skinned(name, mesh, new[] { bone }, v => new BoneWeight { boneIndex0 = 0, weight0 = 1 }, materials);

        public MeshRenderer Plain(string name, Mesh mesh, Transform parent, params Material[] materials)
        {
            var renderer = new GameObject(name, typeof(MeshFilter)).AddComponent<MeshRenderer>();
            renderer.transform.SetParent(parent, false);
            renderer.transform.position = Vector3.zero; // Mesh coordinates are avatar coordinates here too.
            renderer.GetComponent<MeshFilter>().sharedMesh = mesh;
            renderer.sharedMaterials = materials;
            return renderer;
        }

        // --- Materials and textures ---

        public Material Material(string name, Texture texture = null, Color? color = null, string shader = "Standard")
        {
            var found = Shader.Find(shader);
            if (!found) throw new InvalidOperationException("The test project has no shader '" + shader + "'.");
            var material = new Material(found);
            if (texture) material.SetTexture("_MainTex", texture);
            if (color.HasValue) material.SetColor("_Color", color.Value);
            return Asset(material, name);
        }

        // A PNG of its own. pixel: (x, y) from the lower left corner.
        public Texture2D Texture(string name, int size, Func<int, int, Color32> pixel, Action<TextureImporter> settings = null)
        {
            var image = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var pixels = new Color32[size * size];
            for (int y = 0; y < size; y++) for (int x = 0; x < size; x++) pixels[y * size + x] = pixel(x, y);
            image.SetPixels32(pixels);
            string path = Folder + "/" + name + "_" + assets++ + ".png";
            File.WriteAllBytes(path, image.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(image);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.streamingMipmaps = true; // The SDK requires it of every texture with mipmaps.
            settings?.Invoke(importer);
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        // No two equal corners: soft gradients, with a sharp mark in each quarter.
        public static Color32 Picture(int x, int y, int size)
        {
            float u = (x + .5f) / size, v = (y + .5f) / size;
            int cell = Mathf.Max(1, size / 8);
            bool mark = (x / cell + 2 * (y / cell)) % 5 == 0;
            return new Color(mark ? .9f : .2f + .5f * u, mark ? .15f : .2f + .5f * v, mark ? .2f : .7f - .4f * u * v, 1);
        }

        public Texture2D Picture(string name, int size = 256, Action<TextureImporter> settings = null) => Texture(name, size, (x, y) => Picture(x, y, size), settings);

        // Only the lower left part (used, 0 to 1) belongs to the mesh, padded as painters do: its edge carries on for 32 pixels, around the image
        // border too. The rest is another picture that nothing shows.
        public Texture2D Sheet(string name, int size, float used, Action<TextureImporter> settings = null)
        {
            int last = (int)(used * size);
            int Near(int at) => at <= last ? at : at <= last + 32 ? last : at >= size - 32 ? 0 : -1;
            return Texture(name, size, (x, y) => Near(x) >= 0 && Near(y) >= 0 ? Picture(Near(x), Near(y), size) : Picture(size - 1 - x, y, size), settings);
        }

        // --- Animation ---

        public AnimationClip Clip(string name, params (Transform Target, Type Type, string Property, AnimationCurve Curve)[] curves)
        {
            var clip = new AnimationClip();
            foreach (var (target, type, property, curve) in curves)
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(PathOf(target), type, property), curve);
            return Asset(clip, name);
        }

        // A curve on a component whose script is not in the project, as an outfit's old clips have.
        public void AddMissingScriptCurve(AnimationClip clip, Transform target, string script = "0123456789abcdef0123456789abcdef")
        {
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(PathOf(target), typeof(VRCPhysBone), "m_Enabled"), Still(1));
            EditorUtility.SetDirty(clip);
            AssetDatabase.SaveAssets();
            string path = AssetDatabase.GetAssetPath(clip);
            string text = File.ReadAllText(path), missing = System.Text.RegularExpressions.Regex.Replace(text, @"script: \{fileID: -?\d+, guid: [0-9a-f]{32}", "script: {fileID: 11500000, guid: " + script);
            if (text == missing) throw new InvalidOperationException("The clip has no script reference to break.");
            File.WriteAllText(path, missing);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
        }

        public static AnimationCurve Still(float value) => AnimationCurve.Constant(0, 1 / 60f, value);

        public void Parameter(string name, AnimatorControllerParameterType type = AnimatorControllerParameterType.Bool, float start = 0, bool expression = true)
        {
            Fx.AddParameter(new AnimatorControllerParameter { name = name, type = type, defaultBool = start != 0, defaultFloat = start, defaultInt = (int)start });
            if (!expression) return;
            var kind = type == AnimatorControllerParameterType.Float ? VRCExpressionParameters.ValueType.Float : type == AnimatorControllerParameterType.Int ? VRCExpressionParameters.ValueType.Int : VRCExpressionParameters.ValueType.Bool;
            Descriptor.expressionParameters.parameters = Descriptor.expressionParameters.parameters
                .Append(new VRCExpressionParameters.Parameter { name = name, valueType = kind, defaultValue = start, saved = true, networkSynced = true }).ToArray();
            Descriptor.expressionsMenu.controls.Add(new VRCExpressionsMenu.Control
            {
                name = name, value = 1, type = kind == VRCExpressionParameters.ValueType.Float ? VRCExpressionsMenu.Control.ControlType.RadialPuppet : VRCExpressionsMenu.Control.ControlType.Toggle,
                parameter = kind == VRCExpressionParameters.ValueType.Float ? null : new VRCExpressionsMenu.Control.Parameter { name = name },
                subParameters = kind == VRCExpressionParameters.ValueType.Float ? new[] { new VRCExpressionsMenu.Control.Parameter { name = name } } : Array.Empty<VRCExpressionsMenu.Control.Parameter>(),
            });
            EditorUtility.SetDirty(Descriptor.expressionParameters);
            EditorUtility.SetDirty(Descriptor.expressionsMenu);
        }

        public AnimatorControllerLayer Layer(string name, float weight = 1)
        {
            Fx.AddLayer(name);
            var layers = Fx.layers;
            layers[layers.Length - 1].defaultWeight = weight;
            Fx.layers = layers;
            return Fx.layers[Fx.layers.Length - 1];
        }

        // The layer creators and tools make: an off and an on state, switched by a bool in the menu.
        public AnimatorControllerLayer Toggle(string parameter, AnimationClip off, AnimationClip on, bool start = false, bool writeDefaults = false)
        {
            if (Fx.parameters.All(p => p.name != parameter)) Parameter(parameter, start: start ? 1 : 0);
            var layer = Layer(parameter);
            AnimatorState State(string name, Motion motion) { var s = layer.stateMachine.AddState(name); s.motion = motion; s.writeDefaultValues = writeDefaults; return s; }
            AnimatorState offState = State("Off", off), onState = State("On", on);
            layer.stateMachine.defaultState = start ? onState : offState;
            void Go(AnimatorState from, AnimatorState to, AnimatorConditionMode mode)
            {
                var t = from.AddTransition(to); t.hasExitTime = false; t.duration = 0; t.AddCondition(mode, 0, parameter);
            }
            Go(offState, onState, AnimatorConditionMode.If);
            Go(onState, offState, AnimatorConditionMode.IfNot);
            States.Add((parameter + (start ? " off" : " on"), new Dictionary<string, float> { [parameter] = start ? 0 : 1 }));
            return layer;
        }

        public AnimatorControllerLayer ToggleObject(string parameter, GameObject target, bool start = false)
        {
            target.SetActive(start);
            return Toggle(parameter, Clip(parameter + " off", (target.transform, typeof(GameObject), "m_IsActive", Still(0))),
                Clip(parameter + " on", (target.transform, typeof(GameObject), "m_IsActive", Still(1))), start);
        }

        // Drives one property from 0 to value with a menu slider.
        public AnimatorControllerLayer Slider(string parameter, params (Transform Target, Type Type, string Property, AnimationCurve Curve)[] curves)
        {
            if (Fx.parameters.All(p => p.name != parameter)) Parameter(parameter, AnimatorControllerParameterType.Float);
            var layer = Layer(parameter);
            var state = layer.stateMachine.AddState(parameter);
            state.motion = Clip(parameter, curves);
            state.writeDefaultValues = false;
            state.timeParameterActive = true;
            state.timeParameter = parameter;
            foreach (float value in new[] { .5f, 1f }) States.Add((parameter + " " + value, new Dictionary<string, float> { [parameter] = value }));
            return layer;
        }

        // The other layer creators make: one Direct tree of many sliders, each child always on through a parameter that stays at 1. Each slider goes
        // from its first clip to its second.
        public BlendTree SliderStack(string weight, params (string Parameter, AnimationClip Off, AnimationClip On)[] sliders)
        {
            if (Fx.parameters.All(p => p.name != weight)) Parameter(weight, AnimatorControllerParameterType.Float, 1, expression: false);
            var layer = Layer("Sliders");
            BlendTree Tree(string name, BlendTreeType type)
            {
                var tree = new BlendTree { name = name, blendType = type, useAutomaticThresholds = false, hideFlags = HideFlags.HideInHierarchy };
                AssetDatabase.AddObjectToAsset(tree, Fx);
                return tree;
            }
            var stack = Tree("Sliders", BlendTreeType.Direct);
            foreach (var (parameter, off, on) in sliders)
            {
                Parameter(parameter, AnimatorControllerParameterType.Float);
                var slider = Tree(parameter, BlendTreeType.Simple1D);
                slider.blendParameter = parameter;
                slider.children = new[] { new ChildMotion { motion = off, threshold = 0, timeScale = 1 }, new ChildMotion { motion = on, threshold = 1, timeScale = 1 } };
                stack.children = stack.children.Append(new ChildMotion { motion = slider, directBlendParameter = weight, timeScale = 1 }).ToArray();
                States.Add((parameter + " on", new Dictionary<string, float> { [parameter] = 1 }));
            }
            States.Add(("all sliders on", sliders.ToDictionary(s => s.Parameter, s => 1f)));
            var state = layer.stateMachine.AddState("Sliders");
            state.motion = stack;
            state.writeDefaultValues = true; // As these trees need it.
            return stack;
        }

        // --- Dynamics ---

        public VRCPhysBone PhysBone(Transform root, string parameter = "")
        {
            var bone = root.gameObject.AddComponent<VRCPhysBone>();
            bone.pull = .2f; bone.spring = .3f; bone.radius = .02f; bone.parameter = parameter;
            return bone;
        }

        // --- Sound ---

        // A WAV file of its own, half a second long, imported with Unity's defaults. wave: both channels at a time in seconds.
        public AudioClip Sound(string name, Func<float, (float Left, float Right)> wave, Action<AudioImporter> settings = null)
        {
            const int rate = 44100, frames = rate / 2;
            string path = Folder + "/" + name + "_" + assets++ + ".wav";
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                void Text(string text) => writer.Write(System.Text.Encoding.ASCII.GetBytes(text));
                Text("RIFF"); writer.Write(36 + frames * 4); Text("WAVEfmt "); writer.Write(16);
                writer.Write((short)1); writer.Write((short)2); writer.Write(rate); writer.Write(rate * 4); writer.Write((short)4); writer.Write((short)16);
                Text("data"); writer.Write(frames * 4);
                for (int i = 0; i < frames; i++)
                {
                    var (left, right) = wave(i / (float)rate);
                    writer.Write((short)Mathf.RoundToInt(left * short.MaxValue)); writer.Write((short)Mathf.RoundToInt(right * short.MaxValue));
                }
            }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            if (settings != null)
            {
                var importer = (AudioImporter)AssetImporter.GetAtPath(path);
                settings(importer);
                importer.SaveAndReimport();
            }
            return AssetDatabase.LoadAssetAtPath<AudioClip>(path);
        }

        // A few fading tones, the same on both sides: a voice line from a stereo file.
        public static (float Left, float Right) Voice(float time)
        {
            float wave = (Mathf.Sin(2 * Mathf.PI * 220 * time) + .6f * Mathf.Sin(2 * Mathf.PI * 940 * time) + .3f * Mathf.Sin(2 * Mathf.PI * 3700 * time)) * .3f * Mathf.Exp(-4 * time);
            return (wave, wave);
        }

        // Loops in the world, set up as the SDK does.
        public AudioSource Speaker(string name, Transform parent, AudioClip clip)
        {
            var source = Bone(name, parent, Vector3.zero).gameObject.AddComponent<AudioSource>();
            source.clip = clip; source.spatialBlend = 1; source.loop = true;
            source.gameObject.AddComponent<VRCSpatialAudioSource>().EnableSpatialization = true;
            return source;
        }
    }
}
