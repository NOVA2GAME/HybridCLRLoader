using System;
using Cysharp.Threading.Tasks;
using Nova.VFS;

namespace Nova.HybridCLRLoader
{
    public enum BootStage
    {
        InitializingConfig,
        InitializingVFS,
        UpdatingResources,
        LoadingAotMetadata,
        LoadingHotUpdateAssemblies,
        InvokingRuntimeInitializers,
        LoadingEntryScene,
        Completed,
        Failed
    }

    /// <summary>
    /// 引导界面视图接口（允许业务工程在 Boot 场景替换为自定义 AOT UI）。
    /// </summary>
    public interface IBootView
    {
        void OnStageChanged(BootStage stage, string message, float progress);
        UniTask OnWeakOnlineUpdateAsync(VFSDownloadHandle downloadHandle);
        UniTask<bool> OnErrorAsync(BootStage stage, Exception exception);
    }
}
