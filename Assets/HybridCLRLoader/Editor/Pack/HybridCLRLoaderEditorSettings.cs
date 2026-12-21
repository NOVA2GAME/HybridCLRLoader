using UnityEditor;
using UnityEngine;

namespace Nova.HybridCLRLoader.Editor
{
    /// <summary>
    /// HybridCLR 打包工具链的工程级持久化配置（保存在 ProjectSettings，不进入运行包）。
    /// 运行时配置统一位于 Assets/StreamingAssets/Nova/HybridCLR/loader_config.xml；
    /// Development / Release 构建模式统一跟随 Unity 原生 EditorUserBuildSettings.development。
    /// </summary>
    [FilePath("ProjectSettings/HybridCLRLoaderSettings.asset", FilePathAttribute.Location.ProjectFolder)]
    public sealed class HybridCLRLoaderEditorSettings : ScriptableSingleton<HybridCLRLoaderEditorSettings>
    {
        [Header("热更单文件输出路径（DefaultAsset 放入 VFS 后自动识别为 RawFile）")]
        public string hotUpdatePackOutputAssetPath = "Assets/HotfixCode/hotfix_code.bin";

        [Header("打包选项")]
        public bool includePdbInHotUpdatePack = true;
        public bool includeCommonCoreAotAssemblies = true;
        public string[] extraAotMetadataAssemblies = new string[0];

        [Tooltip("可选：写入 hotfix_code.bin 清单的入口场景 VFS 路径覆写；常规留空，直接使用 loader_config.xml 中的入口场景。")]
        public string entryScenePathOverride = string.Empty;

        public static readonly string[] CommonCoreAotAssemblies =
        {
            "mscorlib.dll",
            "System.dll",
            "System.Core.dll",
            "UniTask.dll",
            "Nova.VirtualFileSystem.dll"
        };

        public static void SaveSettings()
        {
            instance.Save(true);
        }
    }
}
