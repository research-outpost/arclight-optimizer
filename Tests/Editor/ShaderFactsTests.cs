using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // A remembered fact outlives the build only when its key follows everything that was compiled.
    internal sealed class ShaderFactsTests : AvatarTests
    {
        private string Name(string shader) => "Hidden/ArclightTest/" + Folder.Substring(Folder.LastIndexOf('_') + 1) + "/" + shader;

        private string Include(string name, string text)
        {
            string path = Folder + "/" + name;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
            AssetDatabase.ImportAsset(path);
            return path;
        }

        private static string Pass(string include, string name = "MAIN") => "Pass { Name \"" + name + "\" CGPROGRAM\n#pragma vertex vert\n#pragma fragment frag\n" + include +
            "\nfloat4 vert(float4 p : POSITION) : SV_POSITION { return p; }\nfixed4 frag() : SV_Target { return 1; }\nENDCG }";

        // As a patching tool leaves a shader: made from text and saved in an .asset file, without a .shader file.
        private Shader Saved(string name, string passes)
        {
            var shader = ShaderUtil.CreateShaderAsset("Shader \"" + Name(name) + "\" { SubShader { " + passes + " } }", false);
            string path = Folder + "/" + name + ".asset";
            AssetDatabase.DeleteAsset(path);
            AssetDatabase.CreateAsset(shader, path);
            ShaderUtil.RegisterShader(shader); // So that a UsePass of the next shader finds it.
            return shader;
        }

        private static string Key(Shader shader)
        {
            VertexStreamStripper.NewBuild();
            return ShaderFacts.Key(new Material(shader), "d3d", "test");
        }

        [Test]
        public void AShaderFileKeepsTheKeyItHas()
        {
            string path = Include("Plain.shader", "Shader \"" + Name("Plain") + "\" { SubShader { " + Pass("") + " } }");
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
            Assert.AreEqual("2|test|" + Application.unityVersion + "|d3d|" + AssetDatabase.AssetPathToGUID(path) + ":" + shader.name + "|" + AssetDatabase.GetAssetDependencyHash(path) + "|", Key(shader));
        }

        [Test]
        public void AnAssetShaderIsKnownByItsTextAndEveryInclude()
        {
            Include("Parts/Deep.hlsl", "float4 _Deep;\n");
            string first = Include("Parts/First.hlsl", "#include \"Deep.hlsl\"\n");
            string key = Key(Saved("Patched", Pass("#include \"" + first + "\"")));
            Assert.IsNotNull(key, "An asset shader is compiled again in every build.");
            var shader = Saved("Patched", Pass("#include \"" + first + "\""));
            Assert.AreEqual(key, Key(shader), "The same shader written again.");
            Include("Parts/Deep.hlsl", "float4 _Deep, _Deeper;\n");
            Assert.AreNotEqual(key, Key(shader), "An include of an include changed.");
            Assert.AreNotEqual(key, Key(Saved("Patched", Pass("#include \"" + first + "\"\nfloat4 _More;"))), "The shader changed.");
        }

        [Test]
        public void AnAssetShaderFollowsThePassesItTakes()
        {
            Saved("Source", Pass("float4 _One;", "TAKEN"));
            var shader = Saved("Patched", "UsePass \"" + Name("Source") + "/TAKEN\"\n" + Pass(""));
            string key = Key(shader);
            Assert.IsNotNull(key);
            Saved("Source", Pass("float4 _One, _Two;", "TAKEN"));
            Assert.AreNotEqual(key, Key(shader), "The shader a pass comes from changed.");
            AssetDatabase.DeleteAsset(Folder + "/Source.asset");
            Assert.IsNull(Key(shader), "The shader a pass comes from is gone.");
        }

        // ShaderLab takes the command in any case, with or without a space, with comments in between.
        [TestCase("UsePass ")]
        [TestCase("UsePass")]
        [TestCase("usepass ")]
        [TestCase("USEPASS\t")]
        [TestCase("UsePass /* from the other file */ ")]
        [TestCase("UsePass // from the other file\n")]
        public void APassIsFollowedHoweverItIsTaken(string command)
        {
            void Source(string input, string read) => Include("Source.shader", "Shader \"" + Name("Source") + "\" { SubShader { Pass { Name \"TAKEN\" Cull [_CullValue] CGPROGRAM\n#pragma vertex vert\n#pragma fragment frag\n" +
                "sampler2D _Later;\nfloat4 vert(float4 p : POSITION" + input + " return p; }\nfixed4 frag() : SV_Target { return " + read + "; }\nENDCG } } }");
            Source(") : SV_POSITION {", "1");
            Include("Taker.shader", "Shader \"" + Name("Taker") + "\" { SubShader { " + command + "\"" + Name("Source") + "/TAKEN\" } }");
            Shader source = Shader.Find(Name("Source")), taker = Shader.Find(Name("Taker"));
            Assert.AreEqual(1, new Material(taker).passCount, "Unity does not take the pass, so this proves nothing.");
            var material = Holding(taker, "_Cull", "_Later");
            VertexStreamStripper.NewBuild();
            Assert.Contains(source, VertexStreamStripper.WithoutError(taker));
            Assert.AreEqual("_Cull _Later _LaterValue", Stale(material), "The other file names the value.");
            Assert.IsFalse(VertexStreamStripper.Inputs(material).Contains(UnityEngine.Rendering.VertexAttribute.Tangent));
            Source(", float4 t : TANGENT) : SV_POSITION { p += t;", "tex2D(_Later, 0)");
            VertexStreamStripper.NewBuild();
            Assert.AreEqual("_Cull _LaterValue", Stale(material), "The pass reads the texture now.");
            Assert.IsTrue(VertexStreamStripper.Inputs(material).Contains(UnityEngine.Rendering.VertexAttribute.Tangent), "The pass reads tangents now.");
        }

        [Test]
        public void AnIncludeOfAPackageThatIsNotInstalledIsKnownAsMissing() =>
            Assert.IsNotNull(Key(Saved("Optional", Pass("#ifdef NEVER\n#include \"Packages/example.not.installed/Shaders/Part.cginc\"\n#endif"))));

        [TestCase("#ifdef NEVER\n#include \"Nowhere.hlsl\"\n#endif")]
        [TestCase("#ifdef NEVER\n#include PART\n#endif")]
        public void AnIncludeThatCannotBeFoundKeepsTheShaderOutOfTheFile(string include) => Assert.IsNull(Key(Saved("Unknown", Pass(include))));

        [Test]
        public void AShaderInMemoryStaysOutOfTheFile() =>
            Assert.IsNull(Key(ShaderUtil.CreateShaderAsset("Shader \"" + Name("Memory") + "\" { SubShader { " + Pass("") + " } }", false)));

        // A material with a texture and a value under each name.
        private Material Holding(Shader shader, params string[] names)
        {
            var material = new Material(shader);
            using (var serialized = new SerializedObject(material))
            {
                void Set(string list, System.Action<SerializedProperty> value)
                {
                    var array = serialized.FindProperty("m_SavedProperties." + list);
                    array.arraySize = names.Length;
                    for (int i = 0; i < names.Length; i++)
                    {
                        array.GetArrayElementAtIndex(i).FindPropertyRelative("first").stringValue = names[i] + (list == "m_Floats" ? "Value" : "");
                        value(array.GetArrayElementAtIndex(i).FindPropertyRelative("second"));
                    }
                }
                Set("m_TexEnvs", v => v.FindPropertyRelative("m_Texture").objectReferenceValue = Texture2D.whiteTexture);
                Set("m_Floats", v => v.floatValue = 1);
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            return material;
        }

        private static string Stale(Material material) => string.Join(" ", StaleTextureCleaner.StaleTextures(material).Concat(StaleTextureCleaner.StaleValues(material)).OrderBy(n => n));

        // One name read always, one only with a shadowed point light, one by the vertex stage, one only declared, one by a pass that is never drawn,
        // one not in the shader.
        private const string Reads = @"Pass { CGPROGRAM
#pragma vertex vert
#pragma fragment frag
#pragma multi_compile_fwdadd_fullshadows
#include ""UnityCG.cginc""
#define READ(name) (tex2Dlod(name, 0) * name##Value)
sampler2D _Always, _Lit, _Stage, _Declared; float _AlwaysValue, _LitValue, _StageValue, _DeclaredValue;
float4 vert(float4 p : POSITION) : SV_POSITION { return p + READ(_Stage); }
fixed4 frag() : SV_Target {
    fixed4 c = READ(_Always);
#if defined(POINT) && defined(SHADOWS_CUBE)
    c += READ(_Lit);
#endif
    return c; }
ENDCG }
Pass { Tags { ""LightMode"" = ""Never"" } CGPROGRAM
#pragma vertex vert
#pragma fragment frag
sampler2D _Undrawn; float _UndrawnValue;
float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
fixed4 frag() : SV_Target { return tex2D(_Undrawn, _UndrawnValue); }
ENDCG }";

        [Test]
        public void OnlyNamesNoVariantReadsAreLeftOver()
        {
            Include("Reads.shader", "Shader \"" + Name("Reads") + "\" { SubShader { " + Reads + " } }");
            var material = Holding(Shader.Find(Name("Reads")), "_Always", "_Lit", "_Stage", "_Declared", "_Undrawn", "_Unknown");
            const string expected = "_Declared _DeclaredValue _Undrawn _UndrawnValue _Unknown _UnknownValue";
            VertexStreamStripper.NewBuild();
            Assert.AreEqual(expected, Stale(material));
            VertexStreamStripper.NewBuild();
            Assert.AreEqual(expected, Stale(material), "The next build reads the answer from the file.");
            // Another material of the same shader asks about other names.
            Assert.AreEqual("_Other _OtherValue", Stale(Holding(material.shader, "_Lit", "_Other")));
        }

        // The next build may ask about this material first.
        [Test]
        public void AnAnswerFromMemoryIsKeptToo()
        {
            Include("Reads.shader", "Shader \"" + Name("Reads") + "\" { SubShader { " + Reads + " } }");
            var shader = Shader.Find(Name("Reads"));
            Assert.AreEqual("", Stale(Holding(shader, "_Always", "_Lit")));
            Assert.AreEqual("", Stale(Holding(shader, "_Always")));
            Assert.AreEqual(4, File.ReadAllLines("Library/AvatarTextureOptimizer/shader-facts.txt").Count(l => l.Contains(shader.name) && l.Contains("|asked:")), "Textures and values, for each material.");
        }

        // Up to 1.9.1 a list of a shader's reads was kept even when part of it failed to compile, and nothing tells which.
        [Test]
        public void AnOlderListIsNotBelieved()
        {
            Include("Reads.shader", "Shader \"" + Name("Reads") + "\" { SubShader { " + Reads + " } }");
            var material = Holding(Shader.Find(Name("Reads")), "_Always", "_Unknown");
            Assert.AreEqual("_Unknown _UnknownValue", Stale(material));
            string line = File.ReadAllLines("Library/AvatarTextureOptimizer/shader-facts.txt").Last(l => l.Contains(material.shader.name));
            ShaderFacts.Put("uniforms", line.Substring(0, line.IndexOf("|asked:")).Split('\t')[1], "_Unknown _AlwaysValue _UnknownValue");
            VertexStreamStripper.NewBuild();
            Assert.AreEqual("_Unknown _UnknownValue", Stale(material));
        }

        [Test]
        public void OlderListsLeaveTheFile()
        {
            string file = Folder + "/facts.txt";
            string[] others = { "inputs\tone\tPOSITION\t.", "uniforms-asked\tone|asked:names\t_Read\t.", "uniforms-partial\tone|asked:names\t_Read\t." };
            File.WriteAllLines(file, others.Take(1).Append("uniforms\tone\t_Read\t.").Append("uniforms\ttwo\t<failed>\t.").Concat(others.Skip(1)));
            Assert.AreEqual(3, ShaderFacts.Read(file).Count);
            CollectionAssert.AreEquivalent(others, File.ReadAllLines(file));
            var written = File.GetLastWriteTimeUtc(file);
            ShaderFacts.Read(file);
            Assert.AreEqual(written, File.GetLastWriteTimeUtc(file), "Without an older list the file stays as it is.");
        }

        [TestCase("variable 'x' used without having been completely initialized", 148, true)]
        [TestCase("out of memory during compilation", 148, false)]
        [TestCase("Internal error communicating with the shader compiler process", 0, false)]
        [TestCase("", 0, false)]
        public void OnlyAnErrorInTheSourceIsKept(string message, int line, bool kept) => Assert.AreEqual(kept, VertexStreamStripper.SourceError(message, line));

        // A variant Unity never builds fails alone; one with the material's own keywords fails for the avatar too.
        [TestCase("#if defined(SPOT)", "_Declared _DeclaredValue _Unknown _UnknownValue")]
        [TestCase("#if 1", "")]
        public void AShaderThatDoesNotCompileKeepsItsMaterialsValues(string when, string stale)
        {
            LogAssert.ignoreFailingMessages = true; // Unity logs the errors this test makes.
            Include("Reads.shader", "Shader \"" + Name("Reads") + "\" { SubShader { " + Reads.Replace("    return c; }", when + "\n    c += missing * READ(_Declared);\n#endif\n    return c; }") + " } }");
            var shader = Shader.Find(Name("Reads"));
            ShaderUtil.CompilePass(new Material(shader), 0, true); // Unity compiles it after the import too, and would report its error during the check.
            ShaderUtil.ClearShaderMessages(shader);
            VertexStreamStripper.NewBuild();
            var material = Holding(shader, "_Always", "_Declared", "_Unknown");
            Assert.AreEqual(stale, Stale(material));
            Assert.IsFalse(ShaderUtil.ShaderHasError(shader), "The check left its errors on the shader.");
            VertexStreamStripper.NewBuild();
            Assert.AreEqual(stale, Stale(material), "The next build reads the answer from the file.");
        }

        // An answer holds for the variants that were compiled, and the tables name those.
        [Test]
        public void AnotherKeywordTableAsksEveryCheckAgain([Values("uniforms-asked", "inputs", "vertex-id", "triangles")] string kind, [Values("BuiltInGlobals", "LightingSets")] string table)
        {
            Include("Reads.shader", "Shader \"" + Name("Reads") + "\" { SubShader { " + Reads + " } }");
            var material = Holding(Shader.Find(Name("Reads")), "_Unknown");
            int Answers()
            {
                VertexStreamStripper.NewBuild();
                if (kind == "uniforms-asked") StaleTextureCleaner.StaleTextures(material).ToList();
                else if (kind == "inputs") VertexStreamStripper.Inputs(material);
                else if (kind == "vertex-id") SkinnedMeshMerger.ReadsVertexId(material);
                else DegenerateTriangleRemover.TriangleCountInvisible(material);
                return File.ReadAllLines("Library/AvatarTextureOptimizer/shader-facts.txt").Count(l => l.StartsWith(kind + "\t") && l.Contains(material.shader.name));
            }
            FieldInfo Field(string name) => typeof(VertexStreamStripper).GetField(name, BindingFlags.Static | BindingFlags.NonPublic);
            object value = Field(table).GetValue(null);
            var keywords = value as string[] ?? ((string[][])value)[0];
            string first = keywords[0];
            Assert.AreEqual(1, Answers());
            Assert.AreEqual(1, Answers(), "The next build reads the answer from the file.");
            try
            {
                keywords[0] = "ARCLIGHT_TEST";
                Field("compileTables").SetValue(null, null);
                Assert.AreEqual(2, Answers());
            }
            finally { keywords[0] = first; Field("compileTables").SetValue(null, null); }
        }

        // Unity keeps the error on the shader the pass comes from.
        [Test]
        public void ErrorsAreClearedFromTheShaderAPassIsTakenFrom([Values("names", "inputs", "vertex id", "triangles")] string check)
        {
            LogAssert.ignoreFailingMessages = true; // Unity logs the errors this test makes.
            const string wrong = "#if defined(SPOT)\n    c += missing * _Unknown;\n#endif\n    return ";
            Include("Source.shader", "Shader \"" + Name("Source") + "\" { SubShader { " + Reads.Replace("Pass { CGPROGRAM", "Pass { Name \"TAKEN\" CGPROGRAM")
                .Replace("return p + READ(_Stage);", "float c = 0;\n" + wrong + "p + READ(_Stage) + c;").Replace("    return c; }", "    c += READ(_Declared);\n" + wrong + "c; }") + " } }");
            Include("Taker.shader", "Shader \"" + Name("Taker") + "\" { SubShader { UsePass \"" + Name("Source") + "/TAKEN\" } }");
            Shader source = Shader.Find(Name("Source")), taker = Shader.Find(Name("Taker"));
            ShaderUtil.ClearShaderMessages(source);
            ShaderUtil.ClearShaderMessages(taker);
            VertexStreamStripper.NewBuild();
            var material = Holding(taker, "_Unknown", "_Declared", "_Lit");
            if (check == "names") Assert.AreEqual("_Unknown _UnknownValue", Stale(material));
            else if (check == "inputs") Assert.IsNotEmpty(VertexStreamStripper.Inputs(material));
            else if (check == "vertex id") Assert.IsTrue(SkinnedMeshMerger.ReadsVertexId(material));
            else Assert.IsFalse(DegenerateTriangleRemover.TriangleCountInvisible(material));
            Assert.IsFalse(ShaderUtil.ShaderHasError(source), "The check left its errors on the shader the pass comes from.");
            Assert.IsFalse(ShaderUtil.ShaderHasError(taker));
        }

        // Unity draws a shader without a shadow pass with its next subshader's or Fallback's, which no check compiles.
        [TestCase("Fallback", true)]
        [TestCase("Fallback of the fallback", true)]
        [TestCase("Next subshader", true)]
        [TestCase("Own shadow", false)]
        [TestCase("Fallback without shadow", false)]
        [TestCase("Built-in fallback", false)]
        [TestCase("Missing fallback", false)]
        public void AShadowPassFromElsewhereProvesNothing(string from, bool kept)
        {
            const string tagged = "Pass { Tags { \"LightMode\" = \"ShadowCaster\" } CGPROGRAM";
            string plain = Pass(""), own = Pass("").Replace("Pass { Name \"MAIN\" CGPROGRAM", tagged);
            string shadow = tagged + @"
#pragma vertex vert
#pragma fragment frag
sampler2D _Holes; float _HolesValue;
float4 vert(float4 p : POSITION, float4 t : TANGENT, uint id : SV_VertexID) : SV_POSITION { return p + t * id; }
fixed4 frag(uint id : SV_PrimitiveID) : SV_Target { clip(tex2D(_Holes, _HolesValue).r - id); return 0; }
ENDCG }";
            string To(string name) => "Fallback \"" + Name(name) + "\"";
            void Make(string name, string body) => Include(name + ".shader", "Shader \"" + Name(name) + "\" { " + body + " }");
            Make("Shadow", "SubShader { " + shadow + " }");
            Make("Plain", "SubShader { " + plain + " } " + (from == "Fallback of the fallback" ? To("Shadow") : ""));
            Make("Front", "SubShader { " + plain + (from == "Own shadow" ? own : "") + " } " +
                (from == "Next subshader" ? "SubShader { " + shadow + " }" : from == "Built-in fallback" ? "Fallback \"Standard\"" :
                from == "Missing fallback" ? To("Nowhere") : To(from.StartsWith("Fallback ") ? "Plain" : "Shadow")));
            VertexStreamStripper.NewBuild();
            var material = Holding(Shader.Find(Name("Front")), "_Holes");
            Assert.AreEqual(kept ? "" : "_Holes _HolesValue", Stale(material));
            Assert.AreEqual(kept, VertexStreamStripper.Inputs(material).Contains(UnityEngine.Rendering.VertexAttribute.Tangent));
            Assert.AreEqual(kept, SkinnedMeshMerger.ReadsVertexId(material));
            Assert.AreEqual(!kept, DegenerateTriangleRemover.TriangleCountInvisible(material));
        }

        // lilToon marks a shader file cut down for one upload like this; a crash leaves it so. A shader someone wrote with the same mark stays as it
        // is.
        [TestCase("lilcontainer", true, true)]
        [TestCase("lilcontainer", false, false)]
        [TestCase("shader", true, false)]
        public void AShaderLilToonCutDownProvesNothing(string file, bool marked, bool cut)
        {
            Assume.That(file == "shader" || Shader.Find("lilToon"), "Needs lilToon.");
            Include("Source." + file, "Shader \"" + Name("Source") + "\" { HLSLINCLUDE\n#define " + (marked ? "LIL_INPUT_OPTIMIZED" : "OTHER") + "\nENDHLSL\nSubShader { " + Pass("", "TAKEN").Replace("CGPROGRAM", "HLSLPROGRAM").Replace("ENDCG", "ENDHLSL").Replace("fixed4", "float4") + " } }");
            Include("Taker.shader", "Shader \"" + Name("Taker") + "\" { SubShader { UsePass \"" + Name("Source") + "/TAKEN\" } }");
            Assert.IsTrue(Shader.Find(Name("Source")));
            var material = Holding(Shader.Find(Name("Taker")), "_Unknown");
            VertexStreamStripper.NewBuild();
            Assert.AreEqual(cut ? "" : file == "shader" ? "_Unknown _UnknownValue" : "_Unknown", Stale(material)); // The saved values of a container are always kept.
            Assert.AreEqual(cut, VertexStreamStripper.Inputs(material).Contains(UnityEngine.Rendering.VertexAttribute.Tangent));
            Assert.AreEqual(cut, SkinnedMeshMerger.ReadsVertexId(material));
        }

        // With "[Debug] Optimize in editor" lilToon's files hold what the last scene's materials use, unmarked. A lock file wins over the project's
        // setting; an unreadable file says nothing.
        [TestCase(null, null, false)]
        [TestCase(null, "{ \"isDebugOptimize\": false }", false)]
        [TestCase(null, "{ \"isDebugOptimize\": true }", true)]
        [TestCase(null, "{ \"isLocked\": true }", false)]
        [TestCase(null, "{ \"isDebugOptimize\": tr", false)]
        [TestCase("{ \"isDebugOptimize\": true }", "{ \"isDebugOptimize\": false }", true)]
        [TestCase("{ \"isDebugOptimize\": false }", "{ \"isDebugOptimize\": true }", false)]
        [TestCase("", "{ \"isDebugOptimize\": true }", true)]
        public void AShaderLilToonOptimizesInTheEditorProvesNothing(string locked, string project, bool cut)
        {
            Assume.That((bool)Shader.Find("lilToon"), "Needs lilToon.");
            string Settings(string name, string text)
            {
                string path = Folder + "/" + name + ".json";
                if (text != null) System.IO.File.WriteAllText(path, text);
                return path;
            }
            var paths = VertexStreamStripper.LilToonSettings;
            VertexStreamStripper.LilToonSettings = new[] { Settings("Lock", locked), Settings("Project", project) };
            try
            {
                VertexStreamStripper.NewBuild();
                Include("Source.lilcontainer", "Shader \"" + Name("Source") + "\" { SubShader { " + Pass("").Replace("CGPROGRAM", "HLSLPROGRAM").Replace("ENDCG", "ENDHLSL").Replace("fixed4", "float4") + " } }");
                Include("Other.shader", "Shader \"" + Name("Other") + "\" { SubShader { " + Pass("") + " } }");
                var material = Holding(Shader.Find(Name("Source")), "_Unknown");
                Assert.AreEqual(cut ? "" : "_Unknown", string.Join(" ", StaleTextureCleaner.StaleTextures(material)));
                Assert.AreEqual(cut, VertexStreamStripper.Inputs(material).Contains(UnityEngine.Rendering.VertexAttribute.Tangent));
                Assert.AreEqual(cut, SkinnedMeshMerger.ReadsVertexId(material));
                Assert.IsFalse(VertexStreamStripper.CutDown(Shader.Find(Name("Other"))), "Not one of lilToon's.");
            }
            finally
            {
                VertexStreamStripper.LilToonSettings = paths;
                VertexStreamStripper.NewBuild();
            }
        }

        // lilToon from a unitypackage lies under Assets. Found by its folder's GUID, which this test gives to a folder of its own.
        [TestCase("whole", false)]
        [TestCase("marked", true)]
        [TestCase("locked", true)]
        [TestCase("baked", true)]
        public void ALilToonUnderAssetsIsSeenCutDown(string how, bool cut)
        {
            string path = Include("Shader/Source.shader", "Shader \"" + Name("Source") + "\" { SubShader { " + Pass(how == "marked" ? "#define LIL_INPUT_OPTIMIZED" : "") + " } }");
            if (how == "locked") File.WriteAllText(Folder + "/SettingLock.json", "{ \"isDebugOptimize\": true }");
            Include("Shader/Includes/lil_common_input_base.hlsl", "float4 _Color;\n");
            Include("Shader/Includes/lil_common_input_opt.hlsl", how == "baked" ? "#define _Color float4(1,1,1,1)\n" : "float4 _Color;\n");
            string folder = LilToonSourceGuard.ShaderFolder;
            LilToonSourceGuard.ShaderFolder = AssetDatabase.AssetPathToGUID(Folder + "/Shader");
            try
            {
                LilToonSourceGuard.BeginScan();
                VertexStreamStripper.NewBuild();
                var material = Holding(AssetDatabase.LoadAssetAtPath<Shader>(path), "_Unknown");
                Assert.AreEqual(cut ? "" : "_Unknown _UnknownValue", Stale(material));
                Assert.AreEqual(cut, VertexStreamStripper.Inputs(material).Contains(UnityEngine.Rendering.VertexAttribute.Tangent));
                Assert.AreEqual(cut, SkinnedMeshMerger.ReadsVertexId(material));
            }
            finally
            {
                LilToonSourceGuard.ShaderFolder = folder;
                LilToonSourceGuard.BeginScan();
                VertexStreamStripper.NewBuild();
            }
        }

        // lilToon 1.x marks nothing: its cut-down files show only in the include it bakes the values into.
        [TestCase("float4 _Color;\r\n", "float4 _Color;\n", false)]
        [TestCase("#define _Color float4(1,1,1,1)\n", "float4 _Color;\n", true)]
        [TestCase(null, "float4 _Color;\n", false)]
        public void AnOlderLilToonShowsItsCutInTheBakedInputs(string baked, string plain, bool cut)
        {
            string include = Folder + "/lil_common_input_";
            if (baked != null) System.IO.File.WriteAllText(include + "opt.hlsl", baked);
            System.IO.File.WriteAllText(include + "base.hlsl", plain);
            Assert.AreEqual(cut, VertexStreamStripper.InputsCut(include));
        }

        [TestCase("float _A; float f() { return _A; }", true)]
        [TestCase("float _A; static float b = _A;", true)]
        [TestCase("float _A;", false)] // Declared, never used.
        [TestCase("Texture2D _A; SamplerState sampler_A; f() { g(sampler_A); }", false)]
        [TestCase("cbuffer Material : register(b0) { float _A; }", false)]
        [TestCase("cbuffer Material { float _A; } f() { g(_A); }", true)]
        [TestCase("struct Values { float _A; }; Values _B; f() { g((float1)_B); }", true)] // Read with the whole struct.
        [TestCase("float _Ab; f() { g(_Ab, x_A); }", false)]
        [TestCase("", false)]
        public void AVariantIsCompiledOnlyWhenItsTextUsesAName(string text, bool compiled) =>
            Assert.AreEqual(compiled, VertexStreamStripper.CanRead(text, new[] { "_Z", "_A" }));
    }
}
