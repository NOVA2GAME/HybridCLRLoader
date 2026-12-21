using System.Collections.Generic;
using System.IO;
using System.Text;
using Nova.HybridCLRLoader;
using Nova.HybridCLRLoader.Editor;
using NUnit.Framework;

namespace MockGame.Lab.Tests.EditMode
{
    public sealed class HybridCLRLoaderEditModeTests
    {
        // =====================================================================
        // 1. AssemblyPackFormat 编解码、ReadHeaderOnly 与防篡改测试
        // =====================================================================

        [TestCase(true)]
        [TestCase(false)]
        public void AssemblyPack_Roundtrip_And_ReadHeaderOnly_Works(bool compress)
        {
            byte[] dllA = Encoding.UTF8.GetBytes("FAKE-DLL-CONTENT-CORE-1234567890");
            byte[] pdbA = Encoding.UTF8.GetBytes("FAKE-PDB-CORE");
            byte[] dllB = Encoding.UTF8.GetBytes("FAKE-DLL-CONTENT-BUSINESS-ABCDEFGHIJKLMN");

            byte[] payload;
            var manifest = new AssemblyPackManifest
            {
                buildTarget = "StandaloneWindows64",
                developmentBuild = true,
                buildTimeUtc = "2026-12-21T08:00:00Z",
                invokeRuntimeInitializeOnLoad = true,
                entries = new List<AssemblyPackEntry>()
            };

            using (var ms = new MemoryStream())
            {
                int dllAOff = (int)ms.Position;
                ms.Write(dllA, 0, dllA.Length);
                int pdbAOff = (int)ms.Position;
                ms.Write(pdbA, 0, pdbA.Length);
                manifest.entries.Add(new AssemblyPackEntry
                {
                    assemblyName = "Game.Core",
                    dllOffset = dllAOff,
                    dllLength = dllA.Length,
                    dllSha256 = AssemblyPackFormat.ComputeSha256Hex(dllA),
                    pdbOffset = pdbAOff,
                    pdbLength = pdbA.Length,
                    pdbSha256 = AssemblyPackFormat.ComputeSha256Hex(pdbA)
                });

                int dllBOff = (int)ms.Position;
                ms.Write(dllB, 0, dllB.Length);
                manifest.entries.Add(new AssemblyPackEntry
                {
                    assemblyName = "Game.Business",
                    dllOffset = dllBOff,
                    dllLength = dllB.Length,
                    dllSha256 = AssemblyPackFormat.ComputeSha256Hex(dllB)
                });

                payload = ms.ToArray();
            }

            byte[] packBytes = AssemblyPackFormat.Write(AssemblyPackKind.HotUpdate, manifest, payload, compress);

            // ReadHeaderOnly 验证（不解压即可拿到完整元信息）
            AssemblyPackHeader header = AssemblyPackFormat.ReadHeaderOnly(packBytes, AssemblyPackKind.HotUpdate);
            Assert.AreEqual(AssemblyPackFormat.CurrentVersion, header.FormatVersion);
            Assert.AreEqual(AssemblyPackKind.HotUpdate, header.Kind);
            Assert.AreEqual(compress, header.IsCompressed);
            Assert.IsTrue(header.Manifest.developmentBuild);
            Assert.AreEqual(2, header.Manifest.entries.Count);
            Assert.AreEqual(payload.Length, header.EstimatedRawPayloadLength);

            // 完整解包与条目 SHA256 校验
            AssemblyPackData data = AssemblyPackFormat.Read(packBytes, AssemblyPackKind.HotUpdate);
            Assert.DoesNotThrow(() => data.VerifyAllEntries());
            CollectionAssert.AreEqual(dllA, data.ExtractDllBytes(data.Manifest.entries[0]));
            CollectionAssert.AreEqual(pdbA, data.ExtractPdbBytes(data.Manifest.entries[0]));
            CollectionAssert.AreEqual(dllB, data.ExtractDllBytes(data.Manifest.entries[1]));
            Assert.IsNull(data.ExtractPdbBytes(data.Manifest.entries[1]));
        }

        [Test]
        public void AssemblyPack_Rejects_InvalidMagic_KindMismatch_And_TamperedHash()
        {
            byte[] dll = Encoding.UTF8.GetBytes("SAMPLE-DLL-BYTES");
            var manifest = new AssemblyPackManifest
            {
                buildTarget = "StandaloneWindows64",
                entries = new List<AssemblyPackEntry>
                {
                    new AssemblyPackEntry
                    {
                        assemblyName = "TestAsm",
                        dllOffset = 0,
                        dllLength = dll.Length,
                        dllSha256 = AssemblyPackFormat.ComputeSha256Hex(dll)
                    }
                }
            };

            byte[] packBytes = AssemblyPackFormat.Write(AssemblyPackKind.AotMetadata, manifest, dll, compress: false);

            // 1. Magic 损坏
            byte[] badMagic = (byte[])packBytes.Clone();
            badMagic[0] = (byte)'X';
            var exMagic = Assert.Throws<AssemblyPackException>(() => AssemblyPackFormat.ReadHeaderOnly(badMagic));
            Assert.AreEqual(AssemblyPackErrorCode.InvalidMagic, exMagic.ErrorCode);

            // 2. Kind 不匹配
            var exKind = Assert.Throws<AssemblyPackException>(() => AssemblyPackFormat.ReadHeaderOnly(packBytes, AssemblyPackKind.HotUpdate));
            Assert.AreEqual(AssemblyPackErrorCode.KindMismatch, exKind.ErrorCode);

            // 3. 负载单字节篡改 -> SHA256 拦截
            byte[] tampered = (byte[])packBytes.Clone();
            tampered[tampered.Length - 1] ^= 0xFF;
            AssemblyPackData data = AssemblyPackFormat.Read(tampered, AssemblyPackKind.AotMetadata);
            var exHash = Assert.Throws<AssemblyPackException>(() => data.VerifyAllEntries());
            Assert.AreEqual(AssemblyPackErrorCode.HashMismatch, exHash.ErrorCode);
        }

        // =====================================================================
        // 2. HybridCLRLoaderConfig XML 序列化、去 BOM 与 Fail-Loud 防呆测试
        // =====================================================================

        [Test]
        public void LoaderConfig_XmlRoundtrip_And_BomStripping_Works()
        {
            var original = new HybridCLRLoaderConfig
            {
                EntrySceneGuid = "c28a32965c1c1a64d9e77d44f537f676",
                HotUpdatePackVfsPath = "Default/Hotfix/hotfix_code",
                InvokeRuntimeInitializeOnLoad = false
            };

            string xmlWithBom = "\uFEFF" + original.ToXml();
            HybridCLRLoaderConfig parsed = HybridCLRLoaderConfig.ParseXml(xmlWithBom, "test_loader_config.xml");

            Assert.DoesNotThrow(() => parsed.Validate("test_loader_config.xml"));
            Assert.AreEqual(original.EntrySceneGuid, parsed.EntrySceneGuid);
            Assert.AreEqual(original.HotUpdatePackVfsPath, parsed.HotUpdatePackVfsPath);
            Assert.AreEqual(false, parsed.InvokeRuntimeInitializeOnLoad);
        }

        [Test]
        public void LoaderConfig_Validation_FailsLoudly_OnMissingGuid_Or_BadXml()
        {
            var missingGuid = new HybridCLRLoaderConfig
            {
                EntrySceneGuid = "",
                HotUpdatePackVfsPath = "Default/Hotfix/hotfix_code"
            };
            Assert.Throws<InvalidDataException>(() => missingGuid.Validate("loader_config.xml"));

            Assert.Throws<InvalidDataException>(() => HybridCLRLoaderConfig.ParseXml("<WrongRoot></WrongRoot>"));
            Assert.Throws<InvalidDataException>(() => HybridCLRLoaderConfig.ParseXml("<HybridCLRLoaderConfig><InvokeRuntimeInitializeOnLoad>notabool</InvokeRuntimeInitializeOnLoad></HybridCLRLoaderConfig>"));
        }

        // =====================================================================
        // 3. AssemblyDependencyAnalyzer 拓扑排序、反向依赖与 AOT 列表解析测试
        // =====================================================================

        [Test]
        public void DependencySorter_Orders_DiamondAndReversedDependencies_Correctly()
        {
            // 依赖关系：Entry -> UI, Entry -> Logic, UI -> Core, Logic -> Core
            // 输入刻意完全倒序
            var input = new[] { "Game.Entry", "Game.UI", "Game.Logic", "Game.Core" };
            var graph = new Dictionary<string, IReadOnlyList<string>>
            {
                ["Game.Entry"] = new[] { "Game.UI", "Game.Logic" },
                ["Game.UI"] = new[] { "Game.Core" },
                ["Game.Logic"] = new[] { "Game.Core" },
                ["Game.Core"] = new string[0]
            };

            List<string> sorted = AssemblyDependencyAnalyzer.SortAssembliesByReferenceGraph(input, graph);

            Assert.AreEqual(4, sorted.Count);
            Assert.AreEqual("Game.Core", sorted[0]);
            Assert.AreEqual("Game.Entry", sorted[3]);
            Assert.Less(sorted.IndexOf("Game.Core"), sorted.IndexOf("Game.UI"));
            Assert.Less(sorted.IndexOf("Game.Core"), sorted.IndexOf("Game.Logic"));
        }

        [Test]
        public void ReverseDependencyDetector_Flags_AotReferencingHotfix()
        {
            var assemblies = new List<ProjectAssemblyInfo>
            {
                new ProjectAssemblyInfo
                {
                    AssemblyName = "MyAotModule",
                    IsEditorOnly = false,
                    References = new List<string> { "Game.Hotfix" }
                },
                new ProjectAssemblyInfo
                {
                    AssemblyName = "Game.Hotfix",
                    IsEditorOnly = false,
                    References = new List<string> { "Nova.VirtualFileSystem" }
                },
                new ProjectAssemblyInfo
                {
                    AssemblyName = "MyEditorTool",
                    IsEditorOnly = true,
                    References = new List<string> { "Game.Hotfix" }
                }
            };

            List<ReverseDependencyFinding> findings = AssemblyDependencyAnalyzer.DetectAotToHotfixReverseDependencies(
                assemblies,
                new[] { "Game.Hotfix" });

            Assert.AreEqual(1, findings.Count);
            Assert.AreEqual("MyAotModule", findings[0].AotAssemblyName);
            Assert.AreEqual("Game.Hotfix", findings[0].ReferencedHotUpdateAssemblyName);
        }

        [Test]
        public void PatchedAotParser_ExtractsAssemblyDllNames()
        {
            const string sampleCs = @"
public class AOTGenericReferences : UnityEngine.MonoBehaviour
{
    public static readonly IReadOnlyList<string> PatchedAOTAssemblyList = new List<string>
    {
        ""Nova.VirtualFileSystem.dll"",
        ""UniTask.dll"",
        ""mscorlib.dll"",
    };
}";
            List<string> list = AssemblyDependencyAnalyzer.ParsePatchedAotAssemblyListFromText(sampleCs);
            CollectionAssert.AreEqual(new[] { "Nova.VirtualFileSystem.dll", "UniTask.dll", "mscorlib.dll" }, list);
        }
    }
}
