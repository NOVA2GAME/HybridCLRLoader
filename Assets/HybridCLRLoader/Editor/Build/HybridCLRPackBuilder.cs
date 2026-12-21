using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HybridCLR;
using HybridCLR.Commands;
using HybridCLR.Settings;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace Nova.HybridCLRLoader.Editor
{
    public sealed class PackBuildReport
    {
        public string OutputPath { get; set; }
        public int AssemblyCount { get; set; }
        public long RawBytes { get; set; }
        public long FinalBytes { get; set; }
        public bool DevelopmentBuild { get; set; }
        public List<string> OrderedAssemblies { get; set; } = new List<string>();
    }

    /// <summary>
    /// 统一事务作用域：安全临时切换 EditorUserBuildSettings.development 并在结束时无条件还原。
    /// </summary>
    public sealed class EditorDevelopmentFlagScope : IDisposable
    {
        private readonly bool previousValue;
        private readonly bool changed;

        public EditorDevelopmentFlagScope(bool? overrideDevelopment)
        {
            previousValue = EditorUserBuildSettings.development;
            if (overrideDevelopment.HasValue && overrideDevelopment.Value != previousValue)
            {
                EditorUserBuildSettings.development = overrideDevelopment.Value;
                changed = true;
            }
        }

        public void Dispose()
        {
            if (changed)
                EditorUserBuildSettings.development = previousValue;
        }
    }

    /// <summary>
    /// HybridCLR 程序集打包工具链：
    /// - 构建模式默认直接遵循 Unity 原生 EditorUserBuildSettings.development，与原生 Build Settings 天然一致；
    /// - 一键生成随包 AOT 元数据单文件（StreamingAssets/Nova/HybridCLR/aot_metadata.bin，无人值守）；
    /// - 一键编译并按拓扑顺序打包热更程序集单文件（hotfix_code.bin，交由 VFS 管理）；
    /// - 提供双向同步热更程序集列表至 HybridCLRSettings 的辅助方法。
    /// </summary>
    public static class HybridCLRPackBuilder
    {
        /// <summary>
        /// 编译（可选）并按依赖拓扑顺序打包所有热更程序集 + 清单为单个二进制文件。
        /// </summary>
        public static PackBuildReport BuildHotUpdatePack(
            BuildTarget target,
            bool? developmentBuildOverride = null,
            bool compileFirst = true,
            string outputAssetPathOverride = null)
        {
            var settings = HybridCLRLoaderEditorSettings.instance;
            bool isDev = developmentBuildOverride ?? EditorUserBuildSettings.development;
            string outputAssetPath = string.IsNullOrWhiteSpace(outputAssetPathOverride)
                ? settings.hotUpdatePackOutputAssetPath
                : outputAssetPathOverride;

            if (string.IsNullOrWhiteSpace(outputAssetPath))
                throw new InvalidOperationException("[HybridCLRLoader] 请先在引导工作台配置热更代码包输出路径。");

            using (new EditorDevelopmentFlagScope(isDev))
            {
                if (compileFirst)
                    CompileDllCommand.CompileDll(target, isDev);
            }

            string dllDir = SettingsUtil.GetHotUpdateDllsOutputDirByTarget(target);
            List<string> configuredAssemblies = SettingsUtil.HotUpdateAssemblyNamesExcludePreserved;
            if (configuredAssemblies == null || configuredAssemblies.Count == 0)
                throw new InvalidOperationException("[HybridCLRLoader] 尚未配置任何热更程序集，请在「程序集管理」页签勾选热更程序集。");

            // 反向依赖拦截
            List<ProjectAssemblyInfo> allAssemblies = AssemblyDependencyAnalyzer.ScanProjectAssemblies();
            List<ReverseDependencyFinding> reverseDeps = AssemblyDependencyAnalyzer.DetectAotToHotfixReverseDependencies(allAssemblies, configuredAssemblies);
            if (reverseDeps.Count > 0)
            {
                string detail = string.Join("\n", reverseDeps.Select(r => $"  - AOT 程序集 [{r.AotAssemblyName}] 引用了热更程序集 [{r.ReferencedHotUpdateAssemblyName}]"));
                throw new InvalidOperationException($"[HybridCLRLoader] 检测到非法的 AOT → 热更反向依赖，已中止打包：\n{detail}");
            }

            List<string> ordered = AssemblyDependencyAnalyzer.SortHotUpdateAssemblies(dllDir, configuredAssemblies);

            // 检查 HybridCLR 9.0+/10.0 禁止的 extern / DllImport
            List<ExternMethodFinding> externFindings = AssemblyDependencyAnalyzer.ScanExternMethods(dllDir, ordered);
            if (externFindings.Count > 0)
            {
                string detail = string.Join("\n", externFindings.Select(f => $"  - [{f.AssemblyName}] {f.TypeFullName}.{f.MethodName} (DllImport: {f.ModuleName})"));
                throw new InvalidOperationException($"[HybridCLRLoader] 检测到热更程序集包含 extern/DllImport（HybridCLR 9.0+ 已禁止）：\n{detail}");
            }

            var manifest = new AssemblyPackManifest
            {
                buildTarget = target.ToString(),
                developmentBuild = isDev,
                buildTimeUtc = DateTime.UtcNow.ToString("O"),
                entryScenePathOverride = settings.entryScenePathOverride?.Trim() ?? string.Empty,
                invokeRuntimeInitializeOnLoad = true,
                entries = new List<AssemblyPackEntry>(ordered.Count)
            };

            long rawTotal = 0;
            using (var payloadStream = new MemoryStream())
            {
                for (int i = 0; i < ordered.Count; i++)
                {
                    string asmName = ordered[i];
                    string dllPath = Path.Combine(dllDir, asmName + ".dll");
                    if (!File.Exists(dllPath))
                        throw new FileNotFoundException($"[HybridCLRLoader] 未找到编译后的热更 DLL：{dllPath}", dllPath);

                    byte[] dllBytes = File.ReadAllBytes(dllPath);
                    int dllOffset = (int)payloadStream.Position;
                    payloadStream.Write(dllBytes, 0, dllBytes.Length);
                    rawTotal += dllBytes.Length;

                    int pdbOffset = 0;
                    int pdbLength = 0;
                    string pdbSha256 = string.Empty;

                    if (settings.includePdbInHotUpdatePack)
                    {
                        string pdbPath = Path.Combine(dllDir, asmName + ".pdb");
                        if (File.Exists(pdbPath))
                        {
                            byte[] pdbBytes = File.ReadAllBytes(pdbPath);
                            pdbOffset = (int)payloadStream.Position;
                            pdbLength = pdbBytes.Length;
                            payloadStream.Write(pdbBytes, 0, pdbBytes.Length);
                            pdbSha256 = AssemblyPackFormat.ComputeSha256Hex(pdbBytes);
                            rawTotal += pdbBytes.Length;
                        }
                    }

                    manifest.entries.Add(new AssemblyPackEntry
                    {
                        assemblyName = asmName,
                        dllOffset = dllOffset,
                        dllLength = dllBytes.Length,
                        dllSha256 = AssemblyPackFormat.ComputeSha256Hex(dllBytes),
                        pdbOffset = pdbOffset,
                        pdbLength = pdbLength,
                        pdbSha256 = pdbSha256
                    });
                }

                byte[] finalBytes = AssemblyPackFormat.Write(
                    AssemblyPackKind.HotUpdate,
                    manifest,
                    payloadStream.ToArray(),
                    compress: true);

                string fullOutputPath = ToProjectFullPath(outputAssetPath);
                Directory.CreateDirectory(Path.GetDirectoryName(fullOutputPath) ?? SettingsUtil.ProjectDir);
                File.WriteAllBytes(fullOutputPath, finalBytes);

                if (outputAssetPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
                    outputAssetPath.StartsWith("Assets\\", StringComparison.OrdinalIgnoreCase))
                {
                    AssetDatabase.ImportAsset(outputAssetPath.Replace('\\', '/'), ImportAssetOptions.ForceUpdate);
                }
                else
                {
                    AssetDatabase.Refresh();
                }

                Debug.Log($"[HybridCLRLoader] 热更代码单文件打包成功：{outputAssetPath} | Mode={(isDev ? "Development" : "Release")} | 程序集({ordered.Count})=[{string.Join(" -> ", ordered)}] | 原始={rawTotal}B -> 产出={finalBytes.Length}B");

                return new PackBuildReport
                {
                    OutputPath = outputAssetPath,
                    AssemblyCount = ordered.Count,
                    RawBytes = rawTotal,
                    FinalBytes = finalBytes.Length,
                    DevelopmentBuild = isDev,
                    OrderedAssemblies = ordered
                };
            }
        }

        /// <summary>
        /// 走 HybridCLR GenerateAll 工作流并收集裁剪后的 AOT 补充元数据 DLL，无人值守打包至 StreamingAssets/Nova/HybridCLR/aot_metadata.bin。
        /// </summary>
        public static PackBuildReport BuildAotMetadataPack(
            BuildTarget target,
            bool runGenerateAllFirst = true,
            bool? developmentBuildOverride = null)
        {
            var settings = HybridCLRLoaderEditorSettings.instance;
            bool isDev = developmentBuildOverride ?? EditorUserBuildSettings.development;

            if (runGenerateAllFirst)
            {
                using (new EditorDevelopmentFlagScope(isDev))
                {
                    PrebuildCommand.GenerateAll();
                }
            }

            string strippedDir = SettingsUtil.GetAssembliesPostIl2CppStripDir(target);
            if (!Directory.Exists(strippedDir))
            {
                throw new DirectoryNotFoundException(
                    $"[HybridCLRLoader] 未找到裁剪后的 AOT DLL 目录：{strippedDir}。请先执行 HybridCLR GenerateAll。");
            }

            List<string> aotDllFiles = CollectAotMetadataDllFiles(strippedDir, settings);
            if (aotDllFiles.Count == 0)
                throw new InvalidOperationException($"[HybridCLRLoader] 未在 {strippedDir} 中收集到任何可用的 AOT 补充元数据 DLL。");

            var manifest = new AssemblyPackManifest
            {
                buildTarget = target.ToString(),
                developmentBuild = isDev,
                buildTimeUtc = DateTime.UtcNow.ToString("O"),
                entries = new List<AssemblyPackEntry>(aotDllFiles.Count)
            };

            long rawTotal = 0;
            var loadedNames = new List<string>(aotDllFiles.Count);

            using (var payloadStream = new MemoryStream())
            {
                for (int i = 0; i < aotDllFiles.Count; i++)
                {
                    string dllFile = aotDllFiles[i];
                    string dllPath = Path.Combine(strippedDir, dllFile);
                    if (!File.Exists(dllPath))
                        continue;

                    byte[] dllBytes = File.ReadAllBytes(dllPath);
                    int offset = (int)payloadStream.Position;
                    payloadStream.Write(dllBytes, 0, dllBytes.Length);
                    rawTotal += dllBytes.Length;

                    string asmName = Path.GetFileNameWithoutExtension(dllFile);
                    loadedNames.Add(asmName);
                    manifest.entries.Add(new AssemblyPackEntry
                    {
                        assemblyName = asmName,
                        dllOffset = offset,
                        dllLength = dllBytes.Length,
                        dllSha256 = AssemblyPackFormat.ComputeSha256Hex(dllBytes)
                    });
                }

                byte[] finalBytes = AssemblyPackFormat.Write(
                    AssemblyPackKind.AotMetadata,
                    manifest,
                    payloadStream.ToArray(),
                    compress: true);

                string relPath = AssemblyPackFormat.DefaultAotMetadataRelativePath;
                string fullOutputPath = Path.Combine(Application.streamingAssetsPath, relPath);
                Directory.CreateDirectory(Path.GetDirectoryName(fullOutputPath) ?? Application.streamingAssetsPath);
                File.WriteAllBytes(fullOutputPath, finalBytes);
                AssetDatabase.Refresh();

                string assetRelPath = $"Assets/StreamingAssets/{relPath}";
                Debug.Log($"[HybridCLRLoader] AOT 补充元数据单文件打包成功：{assetRelPath} | Mode={(isDev ? "Development" : "Release")} | 程序集({loadedNames.Count})=[{string.Join(", ", loadedNames)}] | 原始={rawTotal}B -> 产出={finalBytes.Length}B");

                return new PackBuildReport
                {
                    OutputPath = assetRelPath,
                    AssemblyCount = loadedNames.Count,
                    RawBytes = rawTotal,
                    FinalBytes = finalBytes.Length,
                    DevelopmentBuild = isDev,
                    OrderedAssemblies = loadedNames
                };
            }
        }

        /// <summary>
        /// 将工作台勾选的热更程序集实时双向同步到 HybridCLRSettings。
        /// </summary>
        public static void SyncHotUpdateAssembliesToHybridCLRSettings(
            IReadOnlyList<ProjectAssemblyInfo> allAssemblies,
            IReadOnlyCollection<string> selectedHotUpdateNames)
        {
            var selectedSet = new HashSet<string>(
                (selectedHotUpdateNames ?? Array.Empty<string>()).Select(AssemblyDependencyAnalyzer.NormalizeAssemblyName),
                StringComparer.OrdinalIgnoreCase);

            var asmdefs = new List<AssemblyDefinitionAsset>();
            var rawNames = new List<string>();

            for (int i = 0; i < allAssemblies.Count; i++)
            {
                ProjectAssemblyInfo info = allAssemblies[i];
                if (info.IsLockedAot || !selectedSet.Contains(info.AssemblyName))
                    continue;

                if (info.AsmdefAsset != null)
                    asmdefs.Add(info.AsmdefAsset);
                else
                    rawNames.Add(info.AssemblyName);
            }

            HybridCLRSettings.instance.hotUpdateAssemblyDefinitions = asmdefs.ToArray();
            HybridCLRSettings.instance.hotUpdateAssemblies = rawNames.ToArray();
            HybridCLRSettings.Save();
        }

        private static List<string> CollectAotMetadataDllFiles(string strippedDir, HybridCLRLoaderEditorSettings settings)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAdd(string name)
            {
                if (string.IsNullOrWhiteSpace(name))
                    return;
                string file = name.Trim();
                if (!file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    file += ".dll";
                if (File.Exists(Path.Combine(strippedDir, file)) && seen.Add(file))
                    result.Add(file);
            }

            string aotRefCsPath = Path.Combine(Application.dataPath, HybridCLRSettings.instance.outputAOTGenericReferenceFile);
            List<string> patchedList = AssemblyDependencyAnalyzer.ParsePatchedAotAssemblyList(aotRefCsPath);
            for (int i = 0; i < patchedList.Count; i++)
                TryAdd(patchedList[i]);

            if (settings.includeCommonCoreAotAssemblies)
            {
                for (int i = 0; i < HybridCLRLoaderEditorSettings.CommonCoreAotAssemblies.Length; i++)
                    TryAdd(HybridCLRLoaderEditorSettings.CommonCoreAotAssemblies[i]);
            }

            if (settings.extraAotMetadataAssemblies != null)
            {
                for (int i = 0; i < settings.extraAotMetadataAssemblies.Length; i++)
                    TryAdd(settings.extraAotMetadataAssemblies[i]);
            }

            return result;
        }

        public static string ToProjectFullPath(string assetOrRelativePath)
        {
            if (Path.IsPathRooted(assetOrRelativePath))
                return assetOrRelativePath;
            return Path.GetFullPath(Path.Combine(SettingsUtil.ProjectDir, assetOrRelativePath));
        }
    }
}
