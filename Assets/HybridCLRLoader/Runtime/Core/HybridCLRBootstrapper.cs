using System;
using System.IO;
using System.Threading;
using Cysharp.Threading.Tasks;
using Nova.VFS;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Nova.HybridCLRLoader
{
    /// <summary>
    /// 挂在 Boot 空场景上的唯一引导入口组件：
    /// 1. 读取 StreamingAssets/Nova/HybridCLR/loader_config.xml（无需在 Boot 场景手填参数）；
    /// 2. 无参启动 VFS（完全不关心 VFS 配置）；
    /// 3. 无人值守加载随包 AOT 补充元数据（StreamingAssets/Nova/HybridCLR/aot_metadata.bin）；
    /// 4. 按约定 VFS 相对路径加载单文件热更程序集；
    /// 5. 补偿启动特性并按配置中的入口场景弱引用拉起原工程，随后销毁自身退场。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class HybridCLRBootstrapper : MonoBehaviour
    {
        private static HybridCLRBootstrapper activeInstance;

        [Tooltip("可选自定义引导 UI（需位于 AOT 程序集并实现 IBootView 接口）；留空时自动挂载内置 DefaultBootView。")]
        [SerializeField] private MonoBehaviour customBootView;
        [SerializeField] private bool autoStartOnAwake = true;

        private IBootView bootView;
        private CancellationTokenSource bootCts;
        private bool isTransitioningToEntryScene;
        private bool preSceneCallbacksInvoked;
        private RuntimeInitializeReplay.CollectedCallbacks pendingPostSceneCallbacks;

        public bool IsRunning { get; private set; }
        public BootStage CurrentStage { get; private set; } = BootStage.InitializingConfig;

        public event Action<BootStage, string, float> StageChanged;
        public event Action BootCompleted;
        public event Action<BootStage, Exception> BootFailed;

        private void Awake()
        {
            if (activeInstance != null && activeInstance != this)
            {
                Debug.LogWarning("[HybridCLRLoader] 检测到场景中存在重复的 HybridCLRBootstrapper 实例，已忽略当前多余实例。", this);
                enabled = false;
                return;
            }
            activeInstance = this;

            bootView = customBootView as IBootView;
            if (bootView == null)
            {
                bootView = GetComponent<IBootView>();
                if (bootView == null)
                    bootView = gameObject.AddComponent<DefaultBootView>();
            }
        }

        private void Start()
        {
            if (autoStartOnAwake && enabled)
                StartBootAsync().Forget();
        }

        private void OnDestroy()
        {
            if (activeInstance == this)
                activeInstance = null;

            if (!isTransitioningToEntryScene)
                bootCts?.Cancel();
            bootCts?.Dispose();
            bootCts = null;
        }

        public async UniTask StartBootAsync()
        {
            if (IsRunning)
                return;

            IsRunning = true;
            bootCts?.Cancel();
            bootCts?.Dispose();
            bootCts = new CancellationTokenSource();
            CancellationToken ct = bootCts.Token;

            while (!ct.IsCancellationRequested)
            {
                BootStage currentStage = BootStage.InitializingConfig;
                try
                {
                    // 1. 读取 StreamingAssets/Nova/HybridCLR/loader_config.xml
                    Report(BootStage.InitializingConfig, "读取引导配置...", 0.05f);
                    HybridCLRLoaderConfig config = await HybridCLRLoaderConfig.LoadFromStreamingAssetsAsync(ct);

                    // 2. 无参启动 VFS（引导层不关心 VFS 启动配置，仅传入可选 WeakOnline 进度 UI 回调）
                    currentStage = BootStage.InitializingVFS;
                    Report(BootStage.InitializingVFS, "初始化文件系统...", 0.15f);
                    await VirtualFileSystem.InitAsync(HandleWeakOnlineUpdateAsync, ct);
                    Debug.Log($"[HybridCLRLoader] VFS 已就绪：Mode={VirtualFileSystem.CurrentPlayMode}, Manifest={VirtualFileSystem.CurrentManifestVersion}, FallbackOffline={VirtualFileSystem.IsFallbackOffline}");

                    // 3. 无人值守加载随包 AOT 补充元数据
                    currentStage = BootStage.LoadingAotMetadata;
                    Report(BootStage.LoadingAotMetadata, "加载 AOT 补充元数据...", 0.45f);
                    await HybridCLRAssemblyLoader.LoadAotMetadataPackAsync(ct);

                    // 4. 按约定 VFS 相对路径加载热更程序集单文件容器
                    currentStage = BootStage.LoadingHotUpdateAssemblies;
                    Report(BootStage.LoadingHotUpdateAssemblies, "加载热更程序集...", 0.65f);
                    HotUpdateLoadResult hotfixResult = await HybridCLRAssemblyLoader.LoadHotUpdatePackFromVfsAsync(config.HotUpdatePackVfsPath, ct);

                    // 5. 补偿执行热更程序集中的 [RuntimeInitializeOnLoadMethod]（幂等，重试不重复执行）
                    currentStage = BootStage.InvokingRuntimeInitializers;
                    bool shouldReplay = config.InvokeRuntimeInitializeOnLoad &&
                                        (hotfixResult?.Manifest == null || hotfixResult.Manifest.invokeRuntimeInitializeOnLoad);
                    if (shouldReplay && !preSceneCallbacksInvoked &&
                        hotfixResult != null && !hotfixResult.SkippedInEditor && hotfixResult.NewlyLoadedAssemblies.Count > 0)
                    {
                        Report(BootStage.InvokingRuntimeInitializers, "初始化热更模块...", 0.80f);
                        pendingPostSceneCallbacks = RuntimeInitializeReplay.Collect(hotfixResult.NewlyLoadedAssemblies);
                        preSceneCallbacksInvoked = true;
                        if (pendingPostSceneCallbacks.TotalCount > 0)
                        {
                            Debug.Log($"[HybridCLRLoader] 补偿执行 PreScene RuntimeInitializeOnLoadMethod（共收集 {pendingPostSceneCallbacks.TotalCount} 个方法）。");
                            pendingPostSceneCallbacks.InvokePreSceneCallbacks();
                        }
                    }

                    // 6. 拉起原工程入口场景（临时跨场景保活，完成后触发 AfterSceneLoad 回调并销毁自身）
                    currentStage = BootStage.LoadingEntryScene;
                    Report(BootStage.LoadingEntryScene, "进入主工程入口场景...", 0.90f);
                    isTransitioningToEntryScene = true;
                    DontDestroyOnLoad(gameObject);
                    await LoadEntrySceneAsync(config, hotfixResult?.Manifest);

                    if (pendingPostSceneCallbacks != null)
                    {
                        RuntimeInitializeReplay.CollectedCallbacks postCallbacks = pendingPostSceneCallbacks;
                        pendingPostSceneCallbacks = null;
                        postCallbacks.InvokePostSceneCallbacks();
                    }

                    Report(BootStage.Completed, "启动完成", 1.0f);
                    BootCompleted?.Invoke();
                    IsRunning = false;
                    Destroy(gameObject);
                    return;
                }
                catch (OperationCanceledException)
                {
                    IsRunning = false;
                    return;
                }
                catch (Exception ex)
                {
                    isTransitioningToEntryScene = false;
                    Debug.LogError($"[HybridCLRLoader] 引导阶段 {currentStage} 发生异常：\n{ex}");
                    Report(BootStage.Failed, ex.Message, 0f);
                    BootFailed?.Invoke(currentStage, ex);

                    bool retry = await bootView.OnErrorAsync(currentStage, ex);
                    if (!retry)
                    {
                        IsRunning = false;
                        QuitApplication();
                        return;
                    }
                }
            }

            IsRunning = false;
        }

        private UniTask HandleWeakOnlineUpdateAsync(VFSDownloadHandle dl)
        {
            Report(BootStage.UpdatingResources, "检测到资源更新...", 0.25f);
            return bootView.OnWeakOnlineUpdateAsync(dl);
        }

        private static async UniTask LoadEntrySceneAsync(HybridCLRLoaderConfig config, AssemblyPackManifest manifest)
        {
            // 优先级：热更容器清单内显式覆写的入口场景路径 > loader_config.xml 中的入口场景弱引用
            string overrideScenePath = manifest != null ? manifest.entryScenePathOverride : null;
            VFSSceneReference entrySceneRef = config.EntrySceneRef;

            AsyncSceneHandle sceneHandle;
            if (!string.IsNullOrWhiteSpace(overrideScenePath))
            {
                Debug.Log($"[HybridCLRLoader] 使用热更清单覆写路径拉起入口场景：{overrideScenePath}");
                sceneHandle = VirtualFileSystem.LoadSceneAsync(overrideScenePath.Trim(), LoadSceneMode.Single, allowSceneActivation: true);
            }
            else if (entrySceneRef != null && entrySceneRef.IsValid)
            {
                Debug.Log($"[HybridCLRLoader] 通过 VFS 场景弱引用拉起入口场景：{entrySceneRef}");
                sceneHandle = VirtualFileSystem.LoadSceneAsync(entrySceneRef, LoadSceneMode.Single, allowSceneActivation: true);
            }
            else
            {
                throw new InvalidOperationException("[HybridCLRLoader] loader_config.xml 中未配置有效的入口场景 GUID。");
            }

            await sceneHandle.ToUniTask();
            if (!sceneHandle.IsSucceed)
                throw new IOException($"[HybridCLRLoader] 拉起入口场景失败：{sceneHandle.Error}");
        }

        private void Report(BootStage stage, string message, float progress)
        {
            CurrentStage = stage;
            bootView?.OnStageChanged(stage, message, progress);
            StageChanged?.Invoke(stage, message, progress);
        }

        private static void QuitApplication()
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
        }
    }
}
