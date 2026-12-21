using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using Cysharp.Threading.Tasks;
using HybridCLR;
using Nova.VFS;
using UnityEngine;
using UnityEngine.Networking;

namespace Nova.HybridCLRLoader
{
    public sealed class HotUpdateLoadResult
    {
        public AssemblyPackManifest Manifest { get; set; }
        public IReadOnlyList<Assembly> NewlyLoadedAssemblies { get; set; } = Array.Empty<Assembly>();
        public bool SkippedInEditor { get; set; }
    }

    /// <summary>
    /// 隔离封装 HybridCLR 10.0 运行时加载 API 与单文件容器读取逻辑。
    /// - AOT 补充元数据固定从 StreamingAssets/Nova/HybridCLR/aot_metadata.bin 无人值守加载；
    /// - 热更程序集单文件按约定 VFS 相对路径（默认 Default/Hotfix/hotfix_code）加载，防 GUID 漂移。
    /// </summary>
    public static class HybridCLRAssemblyLoader
    {
        private static readonly List<Assembly> loadedHotUpdateAssemblies = new List<Assembly>();
        private static readonly HashSet<string> loadedAssemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static bool IsAotMetadataLoaded { get; private set; }
        public static AssemblyPackManifest CachedHotUpdateManifest { get; private set; }
        public static IReadOnlyList<Assembly> LoadedHotUpdateAssemblies => loadedHotUpdateAssemblies;

        /// <summary>
        /// 从固定随包路径 StreamingAssets/Nova/HybridCLR/aot_metadata.bin 加载 AOT 补充元数据并注入 HybridCLR。
        /// </summary>
        public static async UniTask<int> LoadAotMetadataPackAsync(CancellationToken ct = default)
        {
#if UNITY_EDITOR
            IsAotMetadataLoaded = true;
            Debug.Log("[HybridCLRLoader] Editor 环境下跳过 AOT 补充元数据加载。");
            await UniTask.CompletedTask;
            return 0;
#else
            if (IsAotMetadataLoaded)
                return 0;

            string relativePath = AssemblyPackFormat.DefaultAotMetadataRelativePath;
            byte[] packBytes = await ReadStreamingAssetBytesAsync(relativePath, ct);
            if (packBytes == null || packBytes.Length == 0)
            {
                Debug.LogWarning($"[HybridCLRLoader] 未找到随包 AOT 补充元数据文件：StreamingAssets/{relativePath}（如热更代码使用了 AOT 泛型，可能出现运行时异常）。");
                return 0;
            }

            AssemblyPackData pack = AssemblyPackFormat.Read(packBytes, AssemblyPackKind.AotMetadata);

            // 硬防呆：校验 AOT 元数据包与当前壳包的 Development/Release 模式必须一致，杜绝 UniTask 等 #if DEBUG 结构体布局错位崩溃
            bool runtimeIsDev = Debug.isDebugBuild;
            if (pack.Manifest.developmentBuild != runtimeIsDev)
            {
                throw new InvalidOperationException(
                    $"[HybridCLRLoader] AOT 补充元数据包与当前壳包构建模式不匹配！" +
                    $"aot_metadata.bin={(pack.Manifest.developmentBuild ? "Development" : "Release")}，" +
                    $"当前壳包={(runtimeIsDev ? "Development" : "Release")}。" +
                    $"请使用统一模式重新执行 AOT 元数据打包并重建壳包。");
            }

            int loadedCount = 0;
            for (int i = 0; i < pack.Manifest.entries.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                AssemblyPackEntry entry = pack.Manifest.entries[i];
                byte[] dllBytes = pack.ExtractDllBytes(entry, verifyHash: true);

                LoadImageErrorCode err = RuntimeApi.LoadMetadataForAOTAssembly(dllBytes, HomologousImageMode.SuperSet);
                if (err != LoadImageErrorCode.OK)
                    throw new InvalidOperationException($"[HybridCLRLoader] 加载 AOT 补充元数据失败：{entry.assemblyName} -> {err}");

                loadedCount++;
            }

            IsAotMetadataLoaded = true;
            Debug.Log($"[HybridCLRLoader] AOT 补充元数据加载完成，共 {loadedCount} 个程序集（Mode={(runtimeIsDev ? "Development" : "Release")}）。");
            return loadedCount;
#endif
        }

        /// <summary>
        /// 按约定 VFS 相对路径读取热更程序集单文件容器，校验 SHA256 并按拓扑顺序加载（包内有 PDB 自动一并加载）。
        /// </summary>
        public static async UniTask<HotUpdateLoadResult> LoadHotUpdatePackFromVfsAsync(
            string hotUpdatePackVfsPath,
            CancellationToken ct = default)
        {
            string effectivePath = string.IsNullOrWhiteSpace(hotUpdatePackVfsPath)
                ? AssemblyPackFormat.DefaultHotUpdatePackVfsPath
                : hotUpdatePackVfsPath.Trim();

#if UNITY_EDITOR
            // Editor 下所有脚本程序集已由 Unity 载入 AppDomain，禁止重复 Assembly.Load 以免产生双份 Type。
            AssemblyPackManifest validatedManifest = await TryValidatePackInEditorAsync(effectivePath, ct);
            CachedHotUpdateManifest = validatedManifest;
            Debug.Log("[HybridCLRLoader] Editor 环境下跳过 Assembly.Load（程序集已由 Unity Editor 加载）。");
            return new HotUpdateLoadResult
            {
                Manifest = validatedManifest,
                NewlyLoadedAssemblies = Array.Empty<Assembly>(),
                SkippedInEditor = true
            };
#else
            if (CachedHotUpdateManifest != null && loadedHotUpdateAssemblies.Count > 0)
            {
                return new HotUpdateLoadResult
                {
                    Manifest = CachedHotUpdateManifest,
                    NewlyLoadedAssemblies = Array.Empty<Assembly>(),
                    SkippedInEditor = false
                };
            }

            byte[] packBytes = await LoadHotUpdatePackBytesFromVfsAsync(effectivePath, ct);
            AssemblyPackData pack = AssemblyPackFormat.Read(packBytes, AssemblyPackKind.HotUpdate);
            CachedHotUpdateManifest = pack.Manifest;

            var existingInDomain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Assembly[] domainAssemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < domainAssemblies.Length; i++)
            {
                string n = domainAssemblies[i]?.GetName()?.Name;
                if (!string.IsNullOrEmpty(n))
                    existingInDomain.Add(n);
            }

            var newlyLoaded = new List<Assembly>(pack.Manifest.entries.Count);
            for (int i = 0; i < pack.Manifest.entries.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                AssemblyPackEntry entry = pack.Manifest.entries[i];
                if (loadedAssemblyNames.Contains(entry.assemblyName) || existingInDomain.Contains(entry.assemblyName))
                    continue;

                byte[] dllBytes = pack.ExtractDllBytes(entry, verifyHash: true);
                byte[] pdbBytes = pack.ExtractPdbBytes(entry, verifyHash: true);

                Assembly assembly = (pdbBytes != null && pdbBytes.Length > 0)
                    ? Assembly.Load(dllBytes, pdbBytes)
                    : Assembly.Load(dllBytes);

                loadedAssemblyNames.Add(entry.assemblyName);
                loadedHotUpdateAssemblies.Add(assembly);
                newlyLoaded.Add(assembly);
                Debug.Log($"[HybridCLRLoader] 已加载热更程序集：{entry.assemblyName} (DLL={dllBytes.Length}B, PDB={(pdbBytes?.Length ?? 0)}B)");
            }

            return new HotUpdateLoadResult
            {
                Manifest = pack.Manifest,
                NewlyLoadedAssemblies = newlyLoaded,
                SkippedInEditor = false
            };
#endif
        }

        private static async UniTask<AssemblyPackManifest> TryValidatePackInEditorAsync(string vfsPath, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(vfsPath) || !VirtualFileSystem.Contains(vfsPath))
                return null;

            try
            {
                byte[] packBytes = await LoadHotUpdatePackBytesFromVfsAsync(vfsPath, ct);
                AssemblyPackData pack = AssemblyPackFormat.Read(packBytes, AssemblyPackKind.HotUpdate);
                Debug.Log($"[HybridCLRLoader] Editor 校验热更包成功 ({vfsPath})：共 {pack.Manifest.entries.Count} 个程序集（构建时间 {pack.Manifest.buildTimeUtc}）。");
                return pack.Manifest;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[HybridCLRLoader] Editor 校验热更包时出现提示（不阻塞 Editor 直连运行）：{ex.Message}");
                return null;
            }
        }

        private static async UniTask<byte[]> LoadHotUpdatePackBytesFromVfsAsync(string vfsPath, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(vfsPath))
                throw new InvalidOperationException("[HybridCLRLoader] 热更程序集单文件的 VFS 相对路径为空。");

            AsyncRawAssetHandle handle = VirtualFileSystem.LoadRawFileAsync(vfsPath);
            using (handle)
            {
                await handle.ToUniTask(ct);
                if (!handle.IsSucceed)
                    throw new IOException($"[HybridCLRLoader] 从 VFS 约定路径 '{vfsPath}' 加载热更程序集容器失败：{handle.Error}");

                return handle.ReadAllBytes();
            }
        }

        private static async UniTask<byte[]> ReadStreamingAssetBytesAsync(string relativePath, CancellationToken ct)
        {
            string normalized = relativePath.Replace('\\', '/').TrimStart('/');
            string fullPath = Path.Combine(Application.streamingAssetsPath, normalized);

#if (UNITY_ANDROID || UNITY_WEBGL) && !UNITY_EDITOR
            string url = fullPath.Contains("://") ? fullPath : "file://" + fullPath;
            using (UnityWebRequest request = UnityWebRequest.Get(url))
            {
                await request.SendWebRequest().ToUniTask(cancellationToken: ct);
                if (request.result != UnityWebRequest.Result.Success)
                    return null;
                return request.downloadHandler.data;
            }
#else
            if (!File.Exists(fullPath))
                return null;

            await UniTask.CompletedTask;
            ct.ThrowIfCancellationRequested();
            return File.ReadAllBytes(fullPath);
#endif
        }
    }
}
