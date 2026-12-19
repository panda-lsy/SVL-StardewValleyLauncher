#nullable enable
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using K4os.Compression.LZ4;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class AndroidGameAssemblyStoreInspectorTests
{
    private static readonly string[] AssemblyNames =
        ["StardewValley.dll", "StardewValley.GameData.dll", "MonoGame.Framework.dll", "en-US/Example.resources.dll"];
    private const string Arm64Store = "lib/arm64-v8a/libassemblies.arm64-v8a.blob.so";
    private const int PayloadOffset = 4096;
    private const int DescriptorStart64 = PayloadOffset + 20 + 2 * 12 * 4;
    private const int NameStart64 = DescriptorStart64 + 28 * 4;

    [TestMethod]
    public void CombinesBaseArm64AndContentSplitsInEitherOrder()
    {
        WithDirectory(directory =>
        {
            var app = MakeApk(directory, "base.apk", ("AndroidManifest.xml", [1]));
            var assembly = MakeApk(directory, "split_config.arm64_v8a.apk", (Arm64Store, CreateStore()));
            var content = MakeApk(directory, "split_content.apk",
                ("assets/Content/Maps/Farm.xnb", [1, 2]), ("assets/Content/Data/Objects.xnb", [1]),
                ("assets/ContentExtra/Fake.xnb", [1]), ("assets/Content/Empty.xnb", []));

            var result = AndroidGameAssemblyStoreInspector.InspectInstalledArchives([content, app, assembly], "arm64-v8a");

            Assert.AreEqual(AndroidGameAssemblyLayout.AssemblyStoreV2, result.Layout);
            Assert.AreEqual("arm64-v8a", result.Abi);
            Assert.IsTrue(result.HasMatchingAbi);
            CollectionAssert.AreEqual(new[] { "arm64-v8a" }, result.AvailableAbis.ToArray());
            CollectionAssert.AreEquivalent(AssemblyNames, result.AssemblyNames.ToArray());
            Assert.AreEqual(2, result.ContentAssetCount);
            Assert.IsTrue(result.IsComplete);
            CollectionAssert.AreEquivalent(new[] { app, assembly, content }, Directory.GetFiles(directory));
        });
    }

    [TestMethod]
    public void ReadsElf32AndRecognizesAlternateGameAssemblyName()
    {
        WithDirectory(directory =>
        {
            var apk = MakeApk(directory, "x86.apk",
                ("lib/x86/libassemblies.x86.blob.so", CreateStore(elf64: false)),
                ("assets/Content/Data.xnb", [1]));

            var result = AndroidGameAssemblyStoreInspector.InspectInstalledArchives([apk], "x86");

            Assert.IsTrue(result.IsComplete);
            CollectionAssert.Contains(result.AssemblyNames.ToArray(), "Stardew Valley.dll");
        });
    }

    [TestMethod]
    public void ReportsMissingAbiAndContentWithoutReadingTheOtherArchitecture()
    {
        WithDirectory(directory =>
        {
            var other = MakeApk(directory, "other.apk",
                ("lib/x86/libassemblies.x86.blob.so", CreateStore(elf64: false)),
                ("assets/Content/../Outside.xnb", [1]), ("assets/Content/Empty.xnb", []));

            var result = AndroidGameAssemblyStoreInspector.InspectInstalledArchives([other], "arm64-v8a");

            Assert.AreEqual(AndroidGameAssemblyLayout.AssemblyStoreV2, result.Layout);
            Assert.IsFalse(result.HasMatchingAbi);
            CollectionAssert.AreEqual(new[] { "x86" }, result.AvailableAbis.ToArray());
            Assert.AreEqual(0, result.AssemblyNames.Count);
            Assert.IsFalse(result.HasContentAssets);
            Assert.IsFalse(result.IsComplete);
        });
    }

    [TestMethod]
    public void LooseAssembliesUseExactNamesAndDoNotReadOtherAbiEntries()
    {
        WithDirectory(directory =>
        {
            var apk = MakeApk(directory, "loose.apk",
                ("assemblies/Stardew Valley.dll", [1]), ("assemblies/StardewValley.GameData.dll", [1]),
                ("assemblies/en/MonoGame.Framework.dll", [1]), ("lib/x86/lib_MonoGame.Framework.dll.so", [1]),
                ("lib/arm64-v8a/libmonodroid.so", [1]), ("assets/Content/Farm.xnb", [1]));

            var arm = AndroidGameAssemblyStoreInspector.InspectInstalledArchives([apk], "arm64-v8a");
            Assert.AreEqual(AndroidGameAssemblyLayout.LooseAssemblies, arm.Layout);
            Assert.IsTrue(arm.HasMatchingAbi);
            Assert.IsTrue(arm.HasGameAssembly);
            Assert.IsTrue(arm.HasGameDataAssembly);
            Assert.IsFalse(arm.HasMonoGameAssembly);
            Assert.IsFalse(arm.IsComplete);
            Assert.IsTrue(AndroidGameAssemblyStoreInspector.InspectInstalledArchives([apk], "x86").IsComplete);
        });
    }

    [TestMethod]
    public void RecognizesLegacyStoreWithoutTreatingItAsReady()
    {
        WithDirectory(directory =>
        {
            var apk = MakeApk(directory, "legacy.apk", ("assemblies/assemblies.blob", [1]),
                ("lib/arm64-v8a/libmonodroid.so", [1]), ("assets/Content/Farm.xnb", [1]));

            var result = AndroidGameAssemblyStoreInspector.InspectInstalledArchives([apk], "arm64-v8a");

            Assert.AreEqual(AndroidGameAssemblyLayout.AssemblyStoreV1, result.Layout);
            Assert.IsTrue(result.HasContentAssets);
            Assert.IsFalse(result.IsComplete);
        });
    }

    [TestMethod]
    [DataRow("elf-machine")]
    [DataRow("elf-endian")]
    [DataRow("elf-section-table")]
    [DataRow("xaba-magic")]
    [DataRow("xaba-abi")]
    [DataRow("index-oversized")]
    [DataRow("descriptor-unmapped")]
    [DataRow("descriptor-outside")]
    [DataRow("descriptor-overlap")]
    [DataRow("name-too-long")]
    [DataRow("name-bad-utf8")]
    public void RejectsMalformedStoreBeforeReturningEvidence(string corruption)
    {
        WithDirectory(directory =>
        {
            var store = CreateStore();
            switch (corruption)
            {
                case "elf-machine": Set16(store, 18, 62); break;
                case "elf-endian": store[5] = 2; break;
                case "elf-section-table": Set64(store, 40, ulong.MaxValue); break;
                case "xaba-magic": Set32(store, PayloadOffset, 0); break;
                case "xaba-abi": Set32(store, PayloadOffset + 4, 0x80030002); break;
                case "index-oversized": Set32(store, PayloadOffset + 8, uint.MaxValue); break;
                case "descriptor-unmapped": Set32(store, PayloadOffset + 28, 4); break;
                case "descriptor-outside": Set32(store, DescriptorStart64 + 4, uint.MaxValue); break;
                case "descriptor-overlap": store.AsSpan(DescriptorStart64 + 4, 4).CopyTo(store.AsSpan(DescriptorStart64 + 32)); break;
                case "name-too-long": Set32(store, NameStart64, uint.MaxValue); break;
                case "name-bad-utf8": store[NameStart64 + 4] = 0xFF; break;
                default: throw new ArgumentException(nameof(corruption));
            }
            var apk = MakeApk(directory, "damaged.apk", (Arm64Store, store));
            Assert.ThrowsException<InvalidDataException>(() =>
                AndroidGameAssemblyStoreInspector.InspectInstalledArchives([apk], "arm64-v8a"));
        });
    }

    [TestMethod]
    public void RejectsAmbiguousStoresAndAllowsTheSamePathOnce()
    {
        WithDirectory(directory =>
        {
            var first = MakeApk(directory, "base.apk", (Arm64Store, CreateStore()));
            var second = MakeApk(directory, "split.apk", (Arm64Store, CreateStore()));
            var result = AndroidGameAssemblyStoreInspector.InspectInstalledArchives([first, first], "arm64-v8a");
            Assert.IsTrue(result.HasMatchingAbi);
            Assert.IsFalse(result.IsComplete);
            Assert.ThrowsException<InvalidDataException>(() =>
                AndroidGameAssemblyStoreInspector.InspectInstalledArchives([first, second], "arm64-v8a"));
        });
    }

    [TestMethod]
    public void RejectsInvalidZipDirectoryAndOverlargeArchiveSet()
    {
        WithDirectory(directory =>
        {
            var apk = MakeApk(directory, "invalid.apk", (Arm64Store, CreateStore()));
            var bytes = File.ReadAllBytes(apk);
            Set32(bytes, bytes.Length - 10, uint.MaxValue);
            File.WriteAllBytes(apk, bytes);
            Assert.ThrowsException<InvalidDataException>(() =>
                AndroidGameAssemblyStoreInspector.InspectInstalledArchives([apk], "arm64-v8a"));
            Assert.ThrowsException<InvalidDataException>(() =>
                AndroidGameAssemblyStoreInspector.InspectInstalledArchives(Enumerable.Repeat(apk, 33).ToArray(), "arm64-v8a"));
        });
    }

    [TestMethod]
    public void HonorsCancellationBeforeOpeningAnArchive()
    {
        Assert.ThrowsException<OperationCanceledException>(() =>
            AndroidGameAssemblyStoreInspector.InspectInstalledArchives(["missing.apk"], "arm64-v8a", new CancellationToken(true)));
    }

    private static string MakeApk(string directory, string name, params (string Name, byte[] Bytes)[] contents)
    {
        var path = Path.Combine(directory, name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entryName, bytes) in contents)
        {
            using var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal).Open();
            entry.Write(bytes);
        }
        return path;
    }

    private static void WithDirectory(Action<string> inspect)
    {
        var directory = Directory.CreateTempSubdirectory("svl-assembly-store-test-");
        try { inspect(directory.FullName); }
        finally { directory.Delete(recursive: true); }
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StagesRawAndXalzImagesReopensAndPreservesActiveVersionOnFailedUpdate(bool v3)
    {
        var directory = Directory.CreateTempSubdirectory("svl-android-runtime-");
        try
        {
            var root = Path.Combine(directory.FullName, "runtime");
            var game = AndroidSmapiBundleTests.CreateAssembly(false, "StardewValley");
            var compressed = new byte[12 + LZ4Codec.MaximumOutputSize(game.Length)];
            "XALZ"u8.CopyTo(compressed);
            Set32(compressed, 8, (uint)game.Length);
            var length = LZ4Codec.Encode(game, compressed.AsSpan(12));
            var payloads = new byte[][] { compressed[..(12 + length)],
                AndroidSmapiBundleTests.CreateAssembly(false, "StardewValley.GameData"),
                AndroidSmapiBundleTests.CreateAssembly(false, "MonoGame.Framework"), [0] };
            var package = MakeApk(directory.FullName, "split.apk", (Arm64Store, CreateStore(images: payloads, v3: v3)));
            var assets = MakeApk(directory.FullName, "assets.apk", ("assets/Content/Maps/Farm.xnb",
                [88, 78, 66, 97, 5, 0, 10, 0, 0, 0]));
            using var zip = AndroidSmapiBundleTests.CreateZip("android/", true);
            var result = await AndroidSmapiRuntime.PrepareAsync(zip, [package, assets], root, () => { });
            Assert.AreEqual(result, AndroidSmapiRuntime.Inspect(root, 1));
            Assert.AreEqual(result, AndroidSmapiRuntime.InspectInstalled(root, [assets, package]));
            var changed = payloads.ToArray();
            changed[1] = AndroidSmapiBundleTests.CreateAssembly(false, "StardewValley.GameData");
            var updated = MakeApk(directory.FullName, "changed.apk", (Arm64Store, CreateStore(images: changed, v3: v3)));
            Assert.ThrowsException<InvalidDataException>(() => AndroidSmapiRuntime.InspectInstalled(root, [assets, updated]));
            Assert.ThrowsException<InvalidDataException>(() => AndroidSmapiRuntime.InspectInstalled(root, [package]));
            Assert.ThrowsException<OperationCanceledException>(() =>
                AndroidSmapiRuntime.InspectInstalled(root, [assets, package], new CancellationToken(true)));
            Assert.AreEqual(result, AndroidSmapiRuntime.InspectInstalled(root, [package, assets]));
            Assert.AreEqual(1, result.ContentCount);
            var main = Path.Combine(result.Directory, "game", "StardewValley.dll");
            CollectionAssert.AreEqual(game, await File.ReadAllBytesAsync(main));
            Assert.AreEqual(3, Directory.GetFiles(Path.Combine(result.Directory, "game")).Length);
            using var content = new AndroidGameContentSource([assets, package]);
            using var xnb = content.OpenXnb("maps/FARM");
            Assert.AreEqual(0L, xnb.Position);
            Assert.AreEqual(88, xnb.ReadByte());
            Assert.ThrowsException<ArgumentException>(() => content.OpenXnb("../Maps/Farm"));
            zip.Position = 0;
            await Assert.ThrowsExceptionAsync<IOException>(() => AndroidSmapiRuntime.PrepareAsync(zip,
                [package, assets], root, () => throw new IOException("package updated")));
            Assert.AreEqual(result, AndroidSmapiRuntime.Inspect(root, 1));
            Assert.AreEqual(1, Directory.GetDirectories(root).Length);
            await File.AppendAllTextAsync(main, "changed");
            Assert.ThrowsException<InvalidDataException>(() => AndroidSmapiRuntime.Inspect(root, 1));
            zip.Position = 0;
            await AndroidSmapiRuntime.PrepareAsync(zip, [package, assets], root, () => { });
            Assert.AreEqual(result, AndroidSmapiRuntime.Inspect(root, 1));
        }
        finally { directory.Delete(recursive: true); }
    }

    [DataTestMethod]
    [DataRow("overflow")]
    [DataRow("truncated")]
    [DataRow("mismatch")]
    [DataRow("wrong-name")]
    public async Task RejectsCorruptOrMisnamedGameImagesBeforeCommit(string scenario)
    {
        var directory = Directory.CreateTempSubdirectory("svl-android-reject-");
        try
        {
            var image = new byte[scenario == "truncated" ? 7 : 18];
            "XALZ"u8.CopyTo(image);
            if (image.Length > 8) Set32(image, 8, scenario == "overflow" ? uint.MaxValue : 4096);
            if (scenario == "wrong-name") image = AndroidSmapiBundleTests.CreateAssembly(false, "Unrelated");
            var apk = MakeApk(directory.FullName, "base.apk", (Arm64Store, CreateStore(images: [image, [0], [0], [0]])));
            using var zip = AndroidSmapiBundleTests.CreateZip("", true);
            var root = Path.Combine(directory.FullName, "runtime");
            var error = await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
                AndroidSmapiRuntime.PrepareAsync(zip, [apk], root, () => { }));
            StringAssert.Contains(error.Message, "StardewValley.dll");
            Assert.AreEqual(0, Directory.GetFileSystemEntries(root).Length);
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestMethod]
    public void NativeTitleContentPath_RejectsTraversalBeforeNormalization()
    {
        Assert.IsTrue(AndroidGameContentSource.TryGetTitleContentPath("Content/XACT/FarmerSounds.xgs", out var raw));
        Assert.AreEqual("XACT/FarmerSounds.xgs", raw);
        Assert.IsTrue(AndroidGameContentSource.TryGetTitleContentPath(@"content\Maps\Farm.xnb", out var map));
        Assert.AreEqual("Maps/Farm.xnb", map);
        Assert.IsFalse(AndroidGameContentSource.TryGetTitleContentPath("host/asset.bin", out _));
        foreach (var path in new[] { "Content/../Save", "Content//Maps/Farm.xnb",
                     "/Content/XACT/FarmerSounds.xgs", @"C:\Content\Maps\Farm.xnb", "Content/./Maps/Farm.xnb" })
            Assert.ThrowsException<ArgumentException>(() => AndroidGameContentSource.TryGetTitleContentPath(path, out _));
    }

    [TestMethod]
    public void NativeContent_ExposesBoundedReadOnlyRawAndXnbStreams()
    {
        WithDirectory(directory =>
        {
            var raw = new byte[] { 1, 2, 3 };
            var apk = MakeApk(directory, "content.apk",
                ("assets/Content/Maps/Farm.xnb", [88, 78, 66, 97, 5, 0, 10, 0, 0, 0]),
                ("assets/Content/Audio/example.bin", raw), ("assets/Other/file.bin", [4]));
            using var source = new AndroidGameContentSource([apk]);
            Assert.AreEqual(1, source.Count);
            Assert.AreEqual(2, source.RawAssetCount);
            Assert.AreEqual(1, source.NonXnbAssetCount);
            using var audio = source.OpenAsset("Audio/example.bin");
            Assert.IsTrue(audio.CanSeek);
            Assert.IsFalse(audio.CanWrite);
            using var buffer = new MemoryStream();
            audio.CopyTo(buffer);
            CollectionAssert.AreEqual(raw, buffer.ToArray());
            using var map = source.OpenAsset("Maps/Farm.xnb");
            Assert.AreEqual(0L, map.Position);
            Assert.AreEqual(88, map.ReadByte());
            Assert.ThrowsException<ArgumentException>(() => source.OpenAsset("../Other/file.bin"));
            Assert.ThrowsException<ArgumentException>(() => source.OpenAsset("C:/file.bin"));
            Assert.ThrowsException<FileNotFoundException>(() => source.OpenAsset("Other/file.bin"));
        });
    }

    [TestMethod]
    public void NativeContent_RejectsDuplicateRawPathsAcrossSplits()
    {
        WithDirectory(directory =>
        {
            var first = MakeApk(directory, "first.apk", ("assets/Content/Audio/example.bin", [1]));
            var second = MakeApk(directory, "second.apk", ("assets/Content/audio/EXAMPLE.BIN", [2]));
            Assert.ThrowsException<InvalidDataException>(() => new AndroidGameContentSource([first, second]));
        });
    }

    [TestMethod]
    public void SelectiveDependencies_ExtractsOnlyAllowedAndReferencedIdentity()
    {
        WithDirectory(directory =>
        {
            var scratch = Directory.CreateDirectory(Path.Combine(directory, "scratch")).FullName;
            var bm = AndroidSmapiBundleTests.CreateAssembly(false, "BmFont");
            var apk = MakeApk(directory, "base.apk", (Arm64Store, CreateStore(
                images: [bm, [0], [0], [0]],
                customNames: ["BmFont.dll", "System.Runtime.dll", "LicensingServiceHelper.dll", "Lidgren.Network.dll"])));
            var result = AndroidSmapiApkDependencies.Extract([apk], ["BmFont", "System.Runtime", "LicensingServiceHelper"], scratch);
            Assert.AreEqual(1, result.Count);
            Assert.AreEqual("BmFont.dll", result[0].FileName);
            CollectionAssert.AreEqual(bm, File.ReadAllBytes(Path.Combine(scratch, "BmFont.dll")));
            Assert.AreEqual(1, Directory.GetFiles(scratch).Length);
            Assert.IsTrue(AndroidSmapiApkDependencies.IsAllowed("xTile.dll"));
            Assert.IsFalse(AndroidSmapiApkDependencies.IsAllowed("System.Runtime.dll"));
        });
    }

    [TestMethod]
    public void SelectiveClosure_FollowsAllowedEdgesTerminatesCyclesAndReportsMissing()
    {
        WithDirectory(directory =>
        {
            var scratch = Directory.CreateDirectory(Path.Combine(directory, "scratch")).FullName;
            var root = Directory.CreateDirectory(Path.Combine(directory, "root")).FullName;
            File.WriteAllBytes(Path.Combine(root, "Root.dll"), AndroidSmapiBundleTests.CreateAssembly(false, "Root", "BmFont"));
            var apk = MakeApk(directory, "closure.apk", (Arm64Store, CreateStore(
                images: [AndroidSmapiBundleTests.CreateAssembly(false, "BmFont", "System.Data.HashFunction.Core", "System.Runtime"),
                    AndroidSmapiBundleTests.CreateAssembly(false, "System.Data.HashFunction.Core", "BmFont", "Lidgren.Network"), [0]],
                customNames: ["BmFont.dll", "System.Data.HashFunction.Core.dll", "System.Runtime.dll"])));
            var report = AndroidSmapiHostDependencyAudit.Inspect(root);
            var closure = AndroidSmapiApkDependencies.ExtractClosure([apk], report, scratch);
            Assert.AreEqual(3, closure.ScanRounds);
            CollectionAssert.AreEqual(new[] { "BmFont.dll", "System.Data.HashFunction.Core.dll" },
                closure.Extracted.Select(item => item.FileName).ToArray());
            CollectionAssert.AreEqual(new[] { "Lidgren.Network.dll" }, closure.MissingAllowedFiles.ToArray());
            Assert.IsTrue(closure.Audit.ExternalAssemblyNames.Contains("System.Runtime"));
            Assert.IsFalse(File.Exists(Path.Combine(scratch, "System.Runtime.dll")));
            Assert.AreEqual(1, Directory.GetFiles(root).Length);
            Assert.ThrowsException<InvalidDataException>(() =>
                AndroidSmapiApkDependencies.ExtractClosure([apk], report, scratch));
        });
    }

    [TestMethod]
    public void SelectiveClosure_HonorsCancellation()
    {
        WithDirectory(directory =>
        {
            var report = AndroidSmapiHostDependencyAudit.Inspect(directory);
            Assert.ThrowsException<OperationCanceledException>(() =>
                AndroidSmapiApkDependencies.ExtractClosure([], report, directory, new CancellationToken(true)));
        });
    }

    [TestMethod]
    public void V3IgnoredGameAssemblyIsNotAvailableEvenWhenListedByName()
    {
        WithDirectory(directory =>
        {
            var store = CreateStore(v3: true);
            const int firstFlag = PayloadOffset + 20 + 12;
            store[firstFlag] = store[firstFlag + 13] = 1;
            Array.Clear(store, DescriptorStart64 + 8 + 4, 24);
            var apk = MakeApk(directory, "ignored.apk", (Arm64Store, store));
            var report = AndroidGameAssemblyStoreInspector.InspectInstalledArchives([apk], "arm64-v8a");
            Assert.AreEqual(AndroidGameAssemblyLayout.AssemblyStoreV3, report.Layout);
            Assert.IsFalse(report.HasGameAssembly);
            Assert.IsTrue(report.HasMonoGameAssembly);
            store[firstFlag] = 0;
            var corrupt = MakeApk(directory, "corrupt.apk", (Arm64Store, store));
            Assert.ThrowsException<InvalidDataException>(() =>
                AndroidGameAssemblyStoreInspector.InspectInstalledArchives([corrupt], "arm64-v8a"));
        });
    }

    private static byte[] CreateStore(bool elf64 = true, byte[][]? images = null, bool v3 = false, string[]? customNames = null)
    {
        var names = customNames?.ToArray() ?? AssemblyNames.ToArray();
        if (!elf64) names[0] = "Stardew Valley.dll";
        var encoded = names.Select(Encoding.UTF8.GetBytes).ToArray();
        var indexSize = ((elf64 ? 12 : 8) + (v3 ? 1 : 0)) * 2 * names.Length;
        var descriptorSize = 28 * names.Length;
        var nameTableSize = encoded.Sum(name => 4 + name.Length);
        var dataStart = 20 + indexSize + descriptorSize + nameTableSize;
        images ??= names.Select(_ => new byte[1]).ToArray();
        var payloadSize = dataStart + images.Sum(image => image.Length);
        var nameTableOffset = PayloadOffset + payloadSize;
        var sectionNames = "\0payload\0.shstrtab\0"u8;
        var sectionOffset = nameTableOffset + sectionNames.Length;
        var sectionSize = elf64 ? 64 : 40;
        var elf = new byte[sectionOffset + 3 * sectionSize];
        "\x7F"u8.CopyTo(elf);
        "ELF"u8.CopyTo(elf.AsSpan(1));
        elf[4] = (byte)(elf64 ? 2 : 1);
        elf[5] = elf[6] = 1;
        Set16(elf, 16, 3);
        Set16(elf, 18, elf64 ? (ushort)183 : (ushort)3);
        Set32(elf, 20, 1);
        if (elf64) Set64(elf, 40, (ulong)sectionOffset);
        else Set32(elf, 32, (uint)sectionOffset);
        Set16(elf, elf64 ? 52 : 40, (ushort)(elf64 ? 64 : 52));
        Set16(elf, elf64 ? 58 : 46, (ushort)sectionSize);
        Set16(elf, elf64 ? 60 : 48, 3);
        Set16(elf, elf64 ? 62 : 50, 2);
        sectionNames.CopyTo(elf.AsSpan(nameTableOffset));
        WriteSection(sectionOffset + sectionSize, 1, 1, PayloadOffset, payloadSize);
        WriteSection(sectionOffset + 2 * sectionSize, 9, 3, nameTableOffset, sectionNames.Length);

        Set32(elf, PayloadOffset, 0x41424158);
        Set32(elf, PayloadOffset + 4, (elf64 ? 0x80010002u : 0x00040002u) + (v3 ? 1u : 0u));
        Set32(elf, PayloadOffset + 8, (uint)names.Length);
        Set32(elf, PayloadOffset + 12, (uint)names.Length * 2);
        Set32(elf, PayloadOffset + 16, (uint)indexSize);
        var cursor = PayloadOffset + 20;
        for (var slot = 0; slot < 2 * names.Length; slot++)
        {
            if (elf64) Set64(elf, cursor, (ulong)slot);
            else Set32(elf, cursor, (uint)slot);
            cursor += elf64 ? 8 : 4;
            Set32(elf, cursor, (uint)(slot / 2));
            cursor += 4;
            if (v3) cursor++;
        }
        for (var row = 0; row < names.Length; row++)
        {
            Set32(elf, cursor, (uint)row);
            Set32(elf, cursor + 4, (uint)dataStart);
            Set32(elf, cursor + 8, (uint)images[row].Length);
            images[row].CopyTo(elf, PayloadOffset + dataStart);
            dataStart += images[row].Length;
            cursor += 28;
        }
        foreach (var name in encoded)
        {
            Set32(elf, cursor, (uint)name.Length);
            name.CopyTo(elf.AsSpan(cursor + 4));
            cursor += 4 + name.Length;
        }
        return elf;

        void WriteSection(int rowOffset, uint name, uint type, int offset, int size)
        {
            Set32(elf, rowOffset, name);
            Set32(elf, rowOffset + 4, type);
            if (elf64)
            {
                Set64(elf, rowOffset + 24, (ulong)offset);
                Set64(elf, rowOffset + 32, (ulong)size);
            }
            else
            {
                Set32(elf, rowOffset + 16, (uint)offset);
                Set32(elf, rowOffset + 20, (uint)size);
            }
        }
    }

    private static void Set16(byte[] target, int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(target.AsSpan(offset), value);
    private static void Set32(byte[] target, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(target.AsSpan(offset), value);
    private static void Set64(byte[] target, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(target.AsSpan(offset), value);
}
