using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using nadena.dev.ndmf;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class CacheTests : AvatarTests
    {
        private string Cache => Folder + "/Cache";

        // The mesh reads one corner of the texture, so the default passes replace it.
        private TestAvatar WithHalfUsedTexture(out Texture2D texture, int size = 512, Rect? uv = null)
        {
            var avatar = NewAvatar();
            texture = avatar.Picture("Skin", size);
            avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0), uv: uv ?? new Rect(0, 0, .4f, .4f)), avatar.Root.transform, avatar.Material("Skin", texture));
            return avatar;
        }

        private static string TexturePath(Built built) => AssetDatabase.GetAssetPath(built.Materials.Single().mainTexture);

        // The file an upload shipped. The built avatar is gone before anything is cleaned up.
        private string Uploaded(TestAvatar avatar)
        {
            var built = Build(avatar);
            string shipped = TexturePath(built);
            StringAssert.StartsWith(Cache + "/", shipped, "The texture was not replaced, so this proves nothing.");
            Object.DestroyImmediate(built.Root);
            return shipped;
        }

        // A crop: only this record knows it, and no pass after it saves it.
        private TestAvatar WithCroppedTexture() => WithHalfUsedTexture(out _, 1024, new Rect(.1f, .1f, .25f, .25f));

        // A build killed at the wrong moment leaves the file it tests importing with. The user's own files are not touched.
        [Test]
        public void ALeftOverImportProbeGoes()
        {
            string left = "Assets/__ArclightImportProbe_" + System.Guid.NewGuid().ToString("N") + ".txt", own = "Assets/__ArclightImportProbe_notes.txt";
            try
            {
                foreach (string path in new[] { left, own }) { File.WriteAllText(path, "Safe to delete."); AssetDatabase.ImportAsset(path); }
                using (File.Open(left, FileMode.Open, FileAccess.Read, FileShare.None)) // By a virus scanner, for one.
                {
                    UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true;
                    Assert.DoesNotThrow(ImportBatch.Sweep);
                    UnityEngine.TestTools.LogAssert.ignoreFailingMessages = false;
                }
                ImportBatch.Sweep();
                Assert.IsFalse(File.Exists(left) || File.Exists(left + ".meta"));
                Assert.IsTrue(File.Exists(own));
            }
            finally { foreach (string path in new[] { left, own }) AssetDatabase.DeleteAsset(path); }
        }

        // Only this record knows these passes' copies.
        [Test]
        public void ACappedCopyIsRecorded()
        {
            var avatar = WithHalfUsedTexture(out _, 4096);
            avatar.Settings.textureSizeCap = TextureSizeCap.Size1024;
            IsRecorded(TexturePath(Build(avatar)), Cache + "/");
        }

        // What ships is made from the crop; the next build needs the crop itself again.
        [Test]
        public void ACropIsRecorded()
        {
            string shipped = TexturePath(Build(WithCroppedTexture()));
            IsRecorded(shipped, Cache + "/Compact/");
            IsRecorded(CropOf(shipped), Cache + "/Crops/");
        }

        // The crop a cleared copy was made from: its name begins with the crop's.
        private string CropOf(string shipped) => Directory.GetFiles(Cache + "/Crops").Select(f => f.Replace('\\', '/'))
            .Single(f => !f.EndsWith(".meta") && Path.GetFileName(shipped).StartsWith(Path.GetFileNameWithoutExtension(f) + "_", StringComparison.Ordinal));

        [Test]
        public void ACutOutIsRecorded() => IsRecorded(TexturePath(Build(WithCutOutTexture(out _))), Cache + "/CropBlocks/");

        private TestAvatar WithCutOutTexture(out TextureImporter importer)
        {
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true; // The SDK's mip filter for Kaiser imports says it cannot run without a window.
            var avatar = WithCroppedTexture();
            importer = (TextureImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(avatar.Root.GetComponentsInChildren<Renderer>(true).Select(r => r.sharedMaterial).First(m => m && m.mainTexture).mainTexture));
            importer.mipmapFilter = TextureImporterMipFilter.KaiserFilter;
            importer.SaveAndReimport();
            return avatar;
        }

        [Test]
        public void AnUnusedCutOutIsCleanedUp()
        {
            string path = Uploaded(WithCutOutTexture(out _));
            CollectionAssert.DoesNotContain(CacheCleanup.Prepare(Cache, CacheCleanup.Today + 10).Assets, path);
            CollectionAssert.Contains(CacheCleanup.Prepare(Cache, CacheCleanup.Today + 60).Assets, path);
        }

        // A cut-out takes over settings that are not in the compressed data.
        [Test]
        public void ACutOutFollowsItsSourcesSettings()
        {
            var avatar = WithCutOutTexture(out var importer);
            avatar.Settings.optimizeTextures = false; // A generated texture would get another name.
            string first = TexturePath(Build(avatar));
            StringAssert.StartsWith(Cache + "/CropBlocks/", first);
            Assert.AreEqual(first, TexturePath(Build(avatar)));
            importer.ignoreMipmapLimit = !importer.ignoreMipmapLimit;
            importer.SaveAndReimport();
            Assert.AreEqual(importer.ignoreMipmapLimit, AssetDatabase.LoadAssetAtPath<Texture2D>(TexturePath(Build(avatar))).ignoreMipmapLimit);
        }

        [Test]
        public void ACutOutThatWasWrittenOverIsMadeAgain()
        {
            var avatar = WithCutOutTexture(out _);
            string path = TexturePath(Build(avatar)), marker = AssetImporter.GetAtPath(path).userData;
            int width = AssetDatabase.LoadAssetAtPath<Texture2D>(path).width;
            UnityEditorInternal.InternalEditorUtility.SaveToSerializedFileAndForget(new Object[] { new Texture2D(8, 8, TextureFormat.RGBA32, true) }, path, false);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            Assert.AreEqual((marker, 8), (AssetImporter.GetAtPath(path).userData, AssetDatabase.LoadAssetAtPath<Texture2D>(path).width));
            Assert.AreEqual(width, AssetDatabase.LoadAssetAtPath<Texture2D>(TexturePath(Build(avatar))).width);
        }

        private static void IsRecorded(string shipped, string folder)
        {
            StringAssert.StartsWith(folder, shipped, "The pass did nothing, so this proves nothing.");
            Assert.AreEqual(CacheCleanup.Today, CacheUsage.LoadUsage().TryGetValue(shipped, out int day) ? day : -1, shipped);
        }

        // Another program can hold the record at the end of the build.
        [Test]
        public void ARecordThatCannotBeSavedDoesNotStopTheBuild()
        {
            Directory.CreateDirectory(Cache);
            string record = Cache + "/audio-usage.json";
            File.WriteAllText(record, "{}");
            using (File.Open(record, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var built = Build(WithCroppedTexture(), stops: "could not save which cache files this build used"); // An exception that leaves the pass is logged, which fails the test.
                StringAssert.StartsWith(Cache + "/Crops/", CropOf(TexturePath(built)));
                built.Says("Timings:"); // What comes after it in the same step.
            }
            CacheUsage.FlushUsage();
            Assert.IsNotEmpty(CacheUsage.LoadUsage(), "The next save does not catch up.");
        }

        [Test]
        public void AFileInUseTodayIsNotRemoved()
        {
            string shipped = Uploaded(WithHalfUsedTexture(out _));
            CollectionAssert.DoesNotContain(CacheCleanup.Prepare(Cache).Assets, shipped);
        }

        [TestCase(-1, false)] // Clear cache.
        [TestCase(30, false)] // The timed cleanup, long after.
        [TestCase(-1, true)]
        [TestCase(30, true)]
        public void AFileABakedAvatarUsesStays(int unusedDays, bool cropped)
        {
            string shipped = Uploaded(cropped ? WithCroppedTexture() : WithHalfUsedTexture(out _));
            var baked = new Material(Shader.Find("Standard")) { mainTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(shipped) };
            AssetDatabase.CreateAsset(baked, Folder + "/Baked.mat");
            AssetDatabase.SaveAssets();
            CacheCleanup.Prepare(Cache); // The cleanup starts the clock of a file it has not seen.
            var plan = CacheCleanup.Prepare(Cache, CacheCleanup.Today + 1000, unusedDays);
            CollectionAssert.Contains(plan.InUse, shipped);
            CacheCleanup.Apply(plan, Cache, moveToTrash: false);
            Assert.IsTrue(File.Exists(shipped), shipped);
            // Clear cache keeps saying why the file is still there; the timed cleanup does not look for its user again on every build.
            plan = CacheCleanup.Prepare(Cache, CacheCleanup.Today + 1001, unusedDays);
            Assert.AreEqual(unusedDays < 0, plan.InUse.Contains(shipped));
            CollectionAssert.DoesNotContain(plan.Assets, shipped);
            Assert.IsTrue(plan.IsEmpty, "Only the kept file is left, so there is nothing to do.");
        }

        // A baked avatar's materials are saved, but its sounds are named by the scene object alone.
        [Test]
        public void AFileOnlyAnUnsavedSceneUsesStays()
        {
            var mono = AudioMonoConverter.MonoCopy(Sound());
            var source = new GameObject("Baked").AddComponent<AudioSource>();
            source.clip = mono;
            string path = AssetDatabase.GetAssetPath(mono);
            StringAssert.StartsWith(Cache + "/Audio/", path);
            CollectionAssert.DoesNotContain(CacheCleanup.Prepare(Cache, unusedDays: -1).Assets, path);
            Object.DestroyImmediate(source);
            CollectionAssert.Contains(CacheCleanup.Prepare(Cache, unusedDays: -1).Assets, path);
        }

        // 0.1 s of the same tone on both channels.
        private AudioClip Sound()
        {
            const int frames = 4410;
            string path = Folder + "/Sound.wav";
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                void Text(string text) => writer.Write(System.Text.Encoding.ASCII.GetBytes(text));
                Text("RIFF"); writer.Write(36 + frames * 4); Text("WAVEfmt "); writer.Write(16); writer.Write((short)1); writer.Write((short)2);
                writer.Write(44100); writer.Write(44100 * 4); writer.Write((short)4); writer.Write((short)16); Text("data"); writer.Write(frames * 4);
                for (int i = 0; i < frames * 2; i++) writer.Write((short)(8000 * Math.Sin(i / 2 * .06)));
            }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            return AssetDatabase.LoadAssetAtPath<AudioClip>(path);
        }

        // Sizes are remembered under the hash of file and settings, so what is measured has to be what ships. A copy that is not smaller is not made
        // again.
        [TestCase(900)]
        [TestCase(1000)]
        public void ACompressedSoundIsMeasuredOnce(int size)
        {
            var clip = Sound();
            var importer = (AudioImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(clip));
            var settings = importer.defaultSampleSettings; settings.compressionFormat = AudioCompressionFormat.PCM; importer.defaultSampleSettings = settings;
            importer.SaveAndReimport();
            clip = AssetDatabase.LoadAssetAtPath<AudioClip>(importer.assetPath);
            string measured = null;
            BundleSizeEstimator.MeasureOverride = path =>
            {
                if (!path.StartsWith(Cache, StringComparison.Ordinal)) return 1000;
                measured = AssetDatabase.GetAssetDependencyHash(path).ToString();
                return size;
            };
            AudioClip Compressed() => AudioCompressor.Convert(new[] { ((Component)null, clip) }, .5f).Values.SingleOrDefault();
            var copy = Compressed();
            Assert.IsNotNull(measured, "No copy was made, so this proves nothing.");
            Assert.AreEqual(size < 1000, (bool)copy);
            if (copy) Assert.AreEqual(measured, AssetDatabase.GetAssetDependencyHash(AssetDatabase.GetAssetPath(copy)).ToString());
            measured = null;
            Assert.AreEqual(copy, Compressed());
            Assert.IsNull(measured);
        }

        // With no answer its callers skip one clip; an exception ends every pass after them.
        [Test]
        public void ASoundAnotherProgramHoldsHasNoSignature()
        {
            string path = AssetDatabase.GetAssetPath(Sound());
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.IsNull(GeneratedFiles.SourceSignature("Test." + Folder, path, path + ".meta"));
            Assert.IsNotNull(GeneratedFiles.SourceSignature("Test." + Folder, path, path + ".meta"));
        }

        [Test]
        public void AFileNothingUsesGoes()
        {
            string shipped = Uploaded(WithHalfUsedTexture(out _));
            CacheCleanup.Prepare(Cache);
            CacheCleanup.Apply(CacheCleanup.Prepare(Cache, CacheCleanup.Today + 1000), Cache, moveToTrash: false);
            Assert.IsFalse(File.Exists(shipped), shipped);
        }

        // A trail, line or particle keeps its texture, which then ships whole. A second one for the mesh only adds to it.
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void ATextureALineShowsTooIsNotCopied(bool line, bool cropped)
        {
            var avatar = cropped ? WithCroppedTexture() : WithHalfUsedTexture(out _);
            var texture = avatar.Root.GetComponentInChildren<MeshRenderer>().sharedMaterial.mainTexture;
            if (line) AddLine(avatar, texture);
            var built = Build(avatar);
            var shipped = built.Find("Patch").GetComponent<MeshRenderer>().sharedMaterial.mainTexture;
            if (line) Assert.AreSame(texture, shipped);
            else Assert.AreNotSame(texture, shipped, "The texture is never replaced, so the other case proves nothing.");
        }

        // Textures of one material are cut together. Here the big one's crop saves more than the small one's adds.
        [Test]
        public void ATextureALineShowsTooDoesNotHoldBackALargerOne()
        {
            var avatar = WithCroppedTexture();
            var material = avatar.Root.GetComponentInChildren<MeshRenderer>().sharedMaterial;
            material.SetTexture("_EmissionMap", material.mainTexture); material.SetColor("_EmissionColor", Color.white); material.EnableKeyword("_EMISSION");
            material.mainTexture = avatar.Picture("Small", 256);
            AddLine(avatar, material.mainTexture);
            var shipped = Build(avatar).Find("Patch").GetComponent<MeshRenderer>().sharedMaterial;
            StringAssert.StartsWith(Cache + "/Crops/", CropOf(AssetDatabase.GetAssetPath(shipped.GetTexture("_EmissionMap"))));
        }

        // Of two equal files, the one a line shows ships anyway: meshes use it. fileBytes: files equal too, not only the pictures.
        [TestCase(true)]
        [TestCase(false)]
        public void MeshesUseTheDuplicateALineShows(bool fileBytes)
        {
            var avatar = NewAvatar();
            Texture2D a = avatar.Picture("A", 512), b = avatar.Picture("B", 512);
            string second = AssetDatabase.GetAssetPath(b);
            if (!fileBytes)
            {
                // An empty text chunk after the 8 signature and 25 header bytes.
                var bytes = File.ReadAllBytes(second).ToList();
                bytes.InsertRange(33, new byte[] { 0, 0, 0, 2, (byte)'t', (byte)'E', (byte)'X', (byte)'t', (byte)'a', 0, 0, 0, 0, 0 });
                uint crc = 0xffffffff;
                foreach (byte value in bytes.Skip(37).Take(6))
                {
                    crc ^= value;
                    for (int bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xedb88320 : crc >> 1;
                }
                for (int i = 0; i < 4; i++) bytes[43 + i] = (byte)(~crc >> 24 - 8 * i);
                File.WriteAllBytes(second, bytes.ToArray());
                AssetDatabase.ImportAsset(second);
            }
            Assert.AreEqual(fileBytes, File.ReadAllBytes(AssetDatabase.GetAssetPath(a)).SequenceEqual(File.ReadAllBytes(second)));
            foreach (var (name, texture, x) in new[] { ("One", a, 0f), ("Two", b, 1f) })
                avatar.Plain(name, avatar.Panel(name, new Vector3(x, 1, 0), uv: new Rect(0, 0, .4f, .4f)), avatar.Root.transform, avatar.Material(name, texture));
            AddLine(avatar, b);
            var built = Build(avatar);
            foreach (string name in new[] { "One", "Two", "Line" })
                Assert.AreEqual(second, AssetDatabase.GetAssetPath(built.Find(name).GetComponent<Renderer>().sharedMaterial.mainTexture), name);
        }

        private static void AddLine(TestAvatar avatar, Texture texture)
        {
            var child = new GameObject("Line");
            child.transform.SetParent(avatar.Root.transform, false);
            child.AddComponent<LineRenderer>().sharedMaterial = avatar.Material("Line", texture);
        }

        // A cached replacement that no longer passes its checks is made again, which takes far longer than a lookup.
        [Test]
        public void MakingAReplacementAgainIsNotReportedAsALookup()
        {
            var avatar = WithHalfUsedTexture(out _);
            Uploaded(avatar);
            var cache = AssetDatabase.LoadAssetAtPath<TextureOptimizationManifest>(Cache + "/" + AutomaticTextureOptimizer.CacheFileName);
            var mapping = cache.mappings.Single();
            mapping.standaloneFormat = (int)TextureImporterFormat.BC7;
            EditorUtility.SetDirty(cache);
            AssetDatabase.SaveAssets();
            var built = Build(avatar);
            Assert.AreNotEqual((int)TextureImporterFormat.BC7, cache.mappings.Single().standaloneFormat, "The replacement was used as it is, so this proves nothing.");
            built.DoesNotSay("Found in the cache");
            built.Says("Made in ");
        }

        // The advice has to fit the fault: here there is no cache file to delete.
        [Test]
        public void ACacheFolderThatIsAFileIsNamed()
        {
            var avatar = WithHalfUsedTexture(out _);
            File.WriteAllText(Cache, "");
            StringAssert.StartsWith("Make " + Cache + " an ordinary folder", CacheAdvice(avatar));
        }

        // The cache behind a link is sound; deleting it would repair nothing.
        [Test]
        public void ACacheFolderThatIsALinkIsNotDeleted()
        {
            var avatar = WithHalfUsedTexture(out _);
            string target = Path.GetFullPath("Temp/" + Guid.NewGuid().ToString("N")), link = Path.GetFullPath(Cache);
            Directory.CreateDirectory(target);
            File.Copy(AssetDatabase.GetAssetPath(avatar.Material("Any", null)), target + "/" + AutomaticTextureOptimizer.CacheFileName);
            using (var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + target + "\"") { UseShellExecute = false, CreateNoWindow = true }))
                made.WaitForExit();
            try
            {
                Assert.IsTrue(File.Exists(Cache + "/" + AutomaticTextureOptimizer.CacheFileName), "There is no link, so this proves nothing.");
                StringAssert.StartsWith("Make " + Cache + " an ordinary folder", CacheAdvice(avatar));
            }
            finally { Directory.Delete(link); } // The link only.
        }

        [Test]
        public void AnotherFileInPlaceOfTheCacheIsToBeDeleted()
        {
            var avatar = WithHalfUsedTexture(out _);
            AssetDatabase.CreateFolder(Folder, "Cache");
            AssetDatabase.CreateAsset(new Material(Shader.Find("Standard")), Cache + "/" + AutomaticTextureOptimizer.CacheFileName);
            StringAssert.StartsWith("Delete " + Cache + "/", CacheAdvice(avatar));
        }

        private string CacheAdvice(TestAvatar avatar) => ((SimpleError)ErrorReport.CaptureErrors(() =>
            AutomaticTextureOptimizer.Prepare(TextureUsageScanner.Scan(avatar.Root), Cache, new GenerationSummary(), null)).Single().TheError).FormatHint();

        // Every pixel a triangle touches is kept. Beyond them the edge is carried on (edge repair), showing as a thin line where a texture had no
        // padding of its own.
        [Test]
        public void ClearingKeepsEveryPixelTheMeshUses()
        {
            const int size = 256; const float used = .4f;
            var avatar = NewAvatar();
            var texture = avatar.Picture("Skin", size, i => { i.mipmapEnabled = false; i.textureCompression = TextureImporterCompression.Uncompressed; });
            avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0), uv: new Rect(0, 0, used, used)), avatar.Root.transform, avatar.Material("Skin", texture));
            string source = AssetDatabase.GetAssetPath(texture), shipped = TexturePath(Build(avatar));
            Assert.AreNotEqual(source, shipped, "The texture was not replaced, so this proves nothing.");
            Color32[] before = Pixels(source), after = Pixels(shipped);
            int touched = (int)(used * size) + 1, cleared = 0;
            for (int i = 0; i < before.Length; i++)
            {
                if (i % size < touched && i / size < touched) Assert.AreEqual(before[i], after[i], "pixel " + i % size + ", " + i / size);
                else if (!before[i].Equals(after[i])) cleared++;
            }
            Assert.Greater(cleared, size * size / 2);
        }

        private static Color32[] Pixels(string png)
        {
            var image = new Texture2D(2, 2);
            try { image.LoadImage(File.ReadAllBytes(png)); return image.GetPixels32(); }
            finally { Object.DestroyImmediate(image); }
        }

        // NDMF bakes inside an asset editing batch, in which nothing is imported.
        [Test]
        public void AManualBakeStillReplacesTextures()
        {
            const string bakes = "Assets/ZZZ_GeneratedAssets";
            var before = AssetDatabase.IsValidFolder(bakes) ? AssetDatabase.GetSubFolders(bakes) : null;
            var avatar = WithHalfUsedTexture(out var texture);
            GameObject baked = null;
            try
            {
                baked = AvatarProcessor.ManualProcessAvatar(avatar.Root);
                string shipped = AssetDatabase.GetAssetPath(baked.GetComponentInChildren<MeshRenderer>(true).sharedMaterial.mainTexture);
                StringAssert.StartsWith(Cache, shipped);
            }
            finally
            {
                if (baked) Object.DestroyImmediate(baked);
                if (before == null) AssetDatabase.DeleteAsset(bakes);
                else foreach (string made in AssetDatabase.GetSubFolders(bakes).Except(before)) AssetDatabase.DeleteAsset(made);
            }
        }

        // A build not through the SDK must not judge by an earlier build's list.
        [Test]
        public void AnAssetImportedSinceTheLastUploadIsNotTheBuildsOwn()
        {
            BuildOwnership.Begin();
            var avatar = WithHalfUsedTexture(out _);
            var mesh = avatar.Root.GetComponentInChildren<MeshFilter>(true).sharedMesh;
            Assert.IsTrue(BuildOwnership.IsBuildOwned(mesh), "The list is not older than the mesh, so this proves nothing.");
            Build(avatar);
            Assert.IsFalse(BuildOwnership.IsBuildOwned(mesh));
        }

        // A backup program can leave the memo of refused textures read-only.
        [Test]
        public void AMemoThatCannotBeWrittenStopsNothing()
        {
            const string memo = NotUniform.FileName;
            NotUniform.Add("test:" + Guid.NewGuid());
            int seed = Guid.NewGuid().GetHashCode() & 255; // Not refused before.
            var avatar = NewAvatar();
            var texture = avatar.Texture("Skin", 1024, (x, y) => new Color32((byte)(x ^ seed), (byte)(y ^ seed), (byte)(x + y), 255));
            avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0), uv: new Rect(.1f, .1f, .25f, .25f)), avatar.Root.transform, avatar.Material("Skin", texture, shader: "lilToon"));
            File.SetAttributes(memo, FileAttributes.ReadOnly);
            try
            {
                Assert.DoesNotThrow(() => NotUniform.Add("test:" + Guid.NewGuid()));
                StringAssert.StartsWith(Cache + "/Crops/", CropOf(TexturePath(Build(avatar))));
            }
            finally { File.SetAttributes(memo, FileAttributes.Normal); }
        }

        // Unity can drop the manifest while measuring a texture, when its folder was deleted by hand earlier in the session.
        [Test]
        public void AManifestUnityUnloadsIsReadAgain()
        {
            var avatar = NewAvatar();
            foreach (string name in new[] { "One", "Two" })
                avatar.Plain(name, avatar.Panel(name, new Vector3(name == "One" ? 0 : 1, 1, 0), uv: new Rect(0, 0, .4f, .4f)), avatar.Root.transform,
                    avatar.Material(name, avatar.Texture(name, 512, (x, y) => TestAvatar.Picture((x + 90 * name[0]) % 512, y, 512))));
            var measure = BundleSizeEstimator.MeasureOverride;
            bool dropped = false;
            BundleSizeEstimator.MeasureOverride = path =>
            {
                var manifest = AssetDatabase.LoadAssetAtPath<TextureOptimizationManifest>(Cache + "/" + AutomaticTextureOptimizer.CacheFileName);
                if (manifest) { AssetDatabase.SaveAssets(); Resources.UnloadAsset(manifest); dropped = true; }
                return measure(path);
            };
            var built = Build(avatar);
            Assert.IsTrue(dropped);
            foreach (var material in built.Materials) StringAssert.StartsWith(Cache + "/", AssetDatabase.GetAssetPath(material.mainTexture));
        }

        // grain: compacting pays only for a texture with many nearly equal blocks.
        private TestAvatar With(string kind)
        {
            if (kind == "Crops") return WithCroppedTexture();
            if (kind == "Capped")
            {
                var capped = WithHalfUsedTexture(out _, 2048, new Rect(0, 0, 1, 1));
                capped.Settings.textureSizeCap = TextureSizeCap.Size1024;
                return capped;
            }
            var avatar = NewAvatar();
            avatar.Settings.compactTextures = true;
            var grain = avatar.Texture("Grain", 512, (x, y) => { byte v = (byte)(90 + (x / 32 + y / 32) % 3 * 40 + (x * 7919 ^ y * 104729) % 5); return new Color32(v, v, v, 255); });
            avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Skin", grain));
            return avatar;
        }

        private static string Data(string path) => Hash128.Compute(AssetDatabase.LoadAssetAtPath<Texture2D>(path).GetRawTextureData()).ToString();

        // The copy of this kind behind what ships.
        private string Made(TestAvatar avatar, string kind) => kind == "Crops" ? CropOf(Uploaded(avatar)) : Uploaded(avatar);

        // An avatar the user baked by hand can use the copy, so it is made again under its GUID.
        [TestCase("Crops")]
        [TestCase("Capped")]
        [TestCase("Compact")]
        public void ADamagedCopyIsMadeAgainInItsPlace(string kind)
        {
            var avatar = With(kind);
            string shipped = Made(avatar, kind), guid = AssetDatabase.AssetPathToGUID(shipped), pixels = Data(shipped);
            StringAssert.StartsWith(Cache + "/" + kind + "/", shipped);
            var bytes = File.ReadAllBytes(shipped);
            if (shipped.EndsWith(".asset")) bytes[bytes.Length / 2] ^= 1; // One digit of a block, or one bit.
            else
            {
                var white = new Texture2D(256, 256);
                bytes = white.EncodeToPNG();
                Object.DestroyImmediate(white);
            }
            File.WriteAllBytes(shipped, bytes);
            AssetDatabase.ImportAsset(shipped, ImportAssetOptions.ForceUpdate);
            Assert.AreNotEqual(pixels, Data(shipped), "Nothing is damaged, so this proves nothing.");
            Assert.AreEqual(shipped, Made(avatar, kind));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(shipped));
            Assert.AreEqual(pixels, Data(shipped));
        }

        // used: how much of the texture the mesh shows, which is of one colour.
        [TestCase(1f)]
        [TestCase(.4f)]
        public void AOneColourCopyIsMadeAgainInItsPlace(float used)
        {
            var avatar = NewAvatar();
            var flat = avatar.Texture("Flat", 512, (x, y) => used == 1 || x < 256 && y < 256 ? new Color32(201, 37, 90, 255) : TestAvatar.Picture(x, y, 512));
            avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0), uv: new Rect(0, 0, used, used)), avatar.Root.transform, avatar.Material("Skin", flat, shader: "lilToon"));
            string shipped = Uploaded(avatar), guid = AssetDatabase.AssetPathToGUID(shipped);
            Assert.AreEqual(4, AssetDatabase.LoadAssetAtPath<Texture2D>(shipped).width, "No one-colour copy was made, so this proves nothing.");
            var importer = (TextureImporter)AssetImporter.GetAtPath(shipped);
            importer.sRGBTexture = false;
            importer.SaveAndReimport();
            Assert.AreEqual(shipped, Uploaded(avatar));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(shipped), "A baked avatar loses its texture.");
            Assert.IsTrue(((TextureImporter)AssetImporter.GetAtPath(shipped)).sRGBTexture);
        }

        // A build that cannot measure keeps its copy, and a hand-baked avatar can use it.
        [TestCase(false)]
        [TestCase(true)] // It is made again before it is measured.
        public void ACompactCopyOfAnEarlierBuildStaysWhenItIsNoSmaller(bool damaged)
        {
            var avatar = With("Compact");
            var measure = BundleSizeEstimator.MeasureOverride;
            BundleSizeEstimator.MeasureOverride = _ => 0;
            string shipped = Uploaded(avatar), guid = AssetDatabase.AssetPathToGUID(shipped);
            StringAssert.StartsWith(Cache + "/Compact/", shipped);
            if (damaged)
            {
                var bytes = File.ReadAllBytes(shipped);
                bytes[bytes.Length / 2] ^= 1;
                File.WriteAllBytes(shipped, bytes);
                AssetDatabase.ImportAsset(shipped, ImportAssetOptions.ForceUpdate);
            }
            BundleSizeEstimator.MeasureOverride = path => path == shipped ? 1 << 30 : measure(path);
            Assert.AreNotEqual(shipped, TexturePath(Build(avatar)), "The copy was not refused, so this proves nothing.");
            Assert.IsTrue(File.Exists(shipped));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(shipped));
        }

        // What a killed editor leaves behind.
        [TestCase("Crops")]
        [TestCase("Capped")]
        [TestCase("Compact")]
        public void ACopyWhoseImportWasCutOffIsMadeAgain(string kind)
        {
            var avatar = With(kind);
            string shipped = Made(avatar, kind), pixels = Data(shipped);
            File.Delete(shipped + ".meta");
            AssetDatabase.Refresh();
            Assert.AreEqual(shipped, Made(avatar, kind));
            Assert.AreEqual(pixels, Data(shipped));
        }

        // Another tool changed how the copy is imported.
        [Test]
        public void ACappedCopyTakesItsSourcesSettingsAgain()
        {
            var avatar = WithHalfUsedTexture(out _, 2048, new Rect(0, 0, 1, 1));
            avatar.Settings.textureSizeCap = TextureSizeCap.Size1024;
            string shipped = Uploaded(avatar);
            StringAssert.StartsWith(Cache + "/Capped/", shipped);
            var importer = (TextureImporter)AssetImporter.GetAtPath(shipped);
            var filter = importer.filterMode;
            importer.filterMode = FilterMode.Point;
            importer.maxTextureSize = 32;
            importer.SaveAndReimport();
            Assert.AreEqual(shipped, Uploaded(avatar));
            var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(shipped);
            Assert.AreEqual((1024, filter), (texture.width, texture.filterMode));
        }

        // Unity would write an importer that counts as changed at the next project save.
        [Test]
        public void ACappedCopyThatIsUsedAgainStaysUntouched()
        {
            var avatar = With("Capped");
            string shipped = Uploaded(avatar);
            Assert.AreEqual(shipped, Uploaded(avatar));
            Assert.IsFalse(EditorUtility.IsDirty(AssetImporter.GetAtPath(shipped)));
        }

        // Files under version control are read-only; up to 1.9.1 their copies were too.
        [TestCase("Capped")]
        [TestCase("Crops")]
        public void ADamagedReadOnlyCopyIsMadeAgain(string kind)
        {
            var avatar = With(kind);
            string shipped = Made(avatar, kind), pixels = Data(shipped);
            var white = new Texture2D(256, 256);
            File.WriteAllBytes(shipped, white.EncodeToPNG());
            Object.DestroyImmediate(white);
            AssetDatabase.ImportAsset(shipped, ImportAssetOptions.ForceUpdate);
            Assert.AreNotEqual(pixels, Data(shipped), "Nothing is damaged, so this proves nothing.");
            var files = new[] { shipped, shipped + ".meta" };
            foreach (string file in files) File.SetAttributes(file, FileAttributes.ReadOnly);
            try
            {
                Assert.AreEqual(shipped, Made(avatar, kind));
                Assert.AreEqual(pixels, Data(shipped));
            }
            finally { foreach (string file in files) File.SetAttributes(file, FileAttributes.Normal); }
        }

        [Test]
        public void ACopyOfAReadOnlyFileIsNotReadOnly()
        {
            var avatar = With("Capped");
            string source = AssetDatabase.GetAssetPath(avatar.Root.GetComponentInChildren<Renderer>().sharedMaterial.mainTexture), shipped = null;
            File.SetAttributes(source, FileAttributes.ReadOnly);
            try
            {
                shipped = Uploaded(avatar);
                Assert.AreEqual(0, (int)(File.GetAttributes(shipped) & FileAttributes.ReadOnly));
                Assert.AreNotEqual(0, (int)(File.GetAttributes(source) & FileAttributes.ReadOnly), "The user's own file.");
            }
            finally { foreach (string file in new[] { source, shipped }) if (file != null) File.SetAttributes(file, FileAttributes.Normal); }
        }

        // The recipe also names the meshes. Another recipe for the same picture keeps the file, and all that was made from it.
        [Test]
        public void AnotherRecipeForTheSamePictureKeepsItsCopy()
        {
            var avatar = NewAvatar();
            var texture = avatar.Picture("Skin", 512);
            var mesh = avatar.Panel("Patch", new Vector3(0, 1, 0), uv: new Rect(0, 0, .4f, .4f));
            avatar.Plain("Patch", mesh, avatar.Root.transform, avatar.Material("Skin", texture));
            string shipped = Uploaded(avatar);
            var written = File.GetLastWriteTimeUtc(shipped);
            string[] Made() => Directory.GetFiles(Cache, "*.png", SearchOption.AllDirectories).OrderBy(f => f).ToArray();
            var files = Made();
            var triangles = mesh.triangles;
            mesh.triangles = triangles.Skip(3).Concat(triangles.Take(3)).ToArray();
            EditorUtility.SetDirty(mesh);
            AssetDatabase.SaveAssets();
            Assert.AreEqual(shipped, Uploaded(avatar));
            Assert.AreEqual(written, File.GetLastWriteTimeUtc(shipped));
            CollectionAssert.AreEqual(files, Made());
        }

        // Unity itself gives such a file's opaque copy the smaller format: no change of ours.
        [Test]
        public void ACopyThatLostItsSeeThroughPartIsKept()
        {
            var avatar = NewAvatar();
            var texture = avatar.Texture("Skin", 512, (x, y) => { Color32 c = TestAvatar.Picture(x, y, 512); c.a = (byte)(x < 256 && y < 256 ? 255 : 90); return c; });
            Assert.AreEqual(TextureFormat.DXT5, texture.format);
            avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0), uv: new Rect(0, 0, .4f, .4f)), avatar.Root.transform, avatar.Material("Skin", texture));
            string shipped = Uploaded(avatar);
            Assert.AreEqual(TextureFormat.DXT1, AssetDatabase.LoadAssetAtPath<Texture2D>(shipped).format, "The copy is not opaque, so this proves nothing.");
            string[] Made() => Directory.GetFiles(Cache, "*.png", SearchOption.AllDirectories).OrderBy(f => f).ToArray();
            var files = Made();
            var importer = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(texture));
            importer.userData = "A note, which gives the texture another recipe.";
            importer.SaveAndReimport();
            Assert.AreEqual(shipped, Uploaded(avatar));
            CollectionAssert.AreEqual(files, Made());
        }

        // An earlier copy is found by the parts of the picture a shader samples, and how. Not by the shader's files, which lilToon rewrites at an
        // upload.
        [TestCase("triangles in another order")]
        [TestCase("one more mesh on the same part")]
        [TestCase("another shader that samples alike")]
        public void WhatChangesNoPixelFindsTheCopy(string change)
        {
            var avatar = NewAvatar();
            Rect part = new Rect(.05f, .05f, .35f, .35f);
            var skin = avatar.Material("Skin", avatar.Picture("Skin", 512), shader: "lilToon");
            var mesh = avatar.Panel("Patch", new Vector3(0, 1, 0), uv: part);
            avatar.Plain("Patch", mesh, avatar.Root.transform, skin);
            Uploaded(avatar);
            switch (change)
            {
                case "triangles in another order":
                    var triangles = mesh.triangles;
                    mesh.triangles = triangles.Skip(3).Concat(triangles.Take(3)).ToArray();
                    EditorUtility.SetDirty(mesh);
                    break;
                case "one more mesh on the same part": avatar.Plain("Second", avatar.Panel("Second", new Vector3(1, 1, 0), uv: part), avatar.Root.transform, skin); break;
                case "another shader that samples alike": skin.shader = Shader.Find("Hidden/lilToonOutline"); break;
            }
            AssetDatabase.SaveAssets();
            string report = File.ReadAllText(new DirectoryInfo(Cache).GetFiles("ArclightTextureOptimizer_*.txt").OrderByDescending(f => f.LastWriteTimeUtc).First().FullName);
            Assert.IsTrue(Regex.IsMatch(report, @"\bTexture cleaning: 1 generated, "), "Nothing was made, so this proves nothing.");
            Build(avatar);
            report = File.ReadAllText(new DirectoryInfo(Cache).GetFiles("ArclightTextureOptimizer_*.txt").OrderByDescending(f => f.LastWriteTimeUtc).First().FullName);
            Assert.IsTrue(Regex.IsMatch(report, @"\bTexture cleaning: 0 generated, 1 reused, "), report);
        }

        // "Texture Compression" in the Build Settings changes every measured size, so what it refused is asked again without it.
        [Test]
        public void ABuildSettingsOverrideHasAnswersOfItsOwn()
        {
            var group = new TextureGroup { Source = NewAvatar().Picture("Skin", 64) };
            string normal = FingerprintService.RecipeRefreshed(group);
            var before = EditorUserBuildSettings.overrideTextureCompression;
            try
            {
                EditorUserBuildSettings.overrideTextureCompression = UnityEditor.Build.OverrideTextureCompression.ForceUncompressed;
                Assert.AreNotEqual(normal, FingerprintService.RecipeRefreshed(group));
            }
            finally { EditorUserBuildSettings.overrideTextureCompression = before; }
            Assert.AreEqual(normal, FingerprintService.RecipeRefreshed(group));
        }

        // The copy takes both over, and they change nothing else its name is made from.
        [Test]
        public void ACompactCopysNameHoldsSettingsOnlyUnityKnows()
        {
            var avatar = NewAvatar();
            avatar.Settings.compactTextures = true;
            // Many nearly equal blocks, or compacting saves nothing.
            var grain = avatar.Texture("Grain", 512, (x, y) => { byte v = (byte)(90 + (x / 32 + y / 32) % 3 * 40 + (x * 7919 ^ y * 104729) % 5); return new Color32(v, v, v, 255); });
            avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Skin", grain));
            string first = Uploaded(avatar);
            var importer = (TextureImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(grain));
            importer.ignoreMipmapLimit = !importer.ignoreMipmapLimit;
            importer.SaveAndReimport();
            string second = Uploaded(avatar);
            StringAssert.StartsWith(Cache + "/Compact/", second);
            Assert.AreNotEqual(first, second);
            Assert.AreEqual(importer.ignoreMipmapLimit, AssetDatabase.LoadAssetAtPath<Texture2D>(second).ignoreMipmapLimit);
        }

        // Up to 1.9.1 sizes a few bytes apart were compared by chance: ask again what that refused.
        [TestCase("Compact")]
        [TestCase("Capped")]
        public void ARefusalOfTheOldComparisonIsAskedAgain(string kind)
        {
            TestAvatar avatar;
            if (kind == "Capped") (avatar = WithHalfUsedTexture(out _, 2048, new Rect(0, 0, 1, 1))).Settings.textureSizeCap = TextureSizeCap.Size1024;
            else
            {
                (avatar = NewAvatar()).Settings.compactTextures = true;
                var grain = avatar.Texture("Grain", 512, (x, y) => { byte v = (byte)(90 + (x / 32 + y / 32) % 3 * 40 + (x * 7919 ^ y * 104729) % 5); return new Color32(v, v, v, 255); });
                avatar.Plain("Patch", avatar.Panel("Patch", new Vector3(0, 1, 0)), avatar.Root.transform, avatar.Material("Skin", grain));
            }
            string shipped = Uploaded(avatar), mark = AssetImporter.GetAtPath(shipped).userData;
            StringAssert.StartsWith(Cache + "/" + kind + "/", shipped);
            string hash = System.Text.RegularExpressions.Regex.Match(mark, "[0-9a-f]{64}").Value;
            Assert.AreEqual(64, hash.Length, mark);
            NotUniform.Add(kind == "Compact" ? "compact-v2:" + hash : mark.Substring(0, mark.IndexOf(hash) + 64) + "|" + EditorUserBuildSettings.activeBuildTarget);
            Assert.AreEqual(shipped, Uploaded(avatar));
        }
    }
}
