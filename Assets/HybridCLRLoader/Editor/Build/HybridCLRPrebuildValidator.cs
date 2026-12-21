using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using HybridCLR;
using HybridCLR.Settings;
using UnityEditor;
using UnityEngine;

namespace Nova.HybridCLRLoader.Editor
{
    public enum ValidationSeverity
    {
        Info,
        Warning,
        Error
    }

    public sealed class ValidationIssue
    {
        public ValidationSeverity Severity { get; set; }
        public string Category { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// HybridCLR 侧纯构建前体检器（不干预原生 BuildPipeline，不重复执行 VFS 弱引用/强引用检测）：
    /// 检查 HybridCLR 安装与 IL2CPP、loader_config.xml 合法性、程序集配置与反向依赖、extern 扫描、
    /// aot_metadata.bin 与当前 EditorUserBuildSettings.development 一致性、hotfix_code.bin 陈旧度以及启用场景热更脚本误挂。
    /// </summary>
    public static class HybridCLRPrebuildValidator
    {
        /// <summary>
        /// 无日志检测 HybridCLR 是否已完成安装（等价于 InstallerController.HasInstalledHybridCLR，避免实例化时打印 bestMatch 日志）。
        /// </summary>
        public static bool HasInstalledHybridCLR()
        {
            return Directory.Exists($"{SettingsUtil.LocalIl2CppDir}/libil2cpp/hybridclr");
        }

        public static List<ValidationIssue> ValidateAll(BuildTarget target)
        {
            var issues = new List<ValidationIssue>();
            var settings = HybridCLRLoaderEditorSettings.instance;
            BuildTargetGroup group = BuildPipeline.GetBuildTargetGroup(target);
            bool activeDev = EditorUserBuildSettings.development;

            // 1. HybridCLR 安装与启用状态
            if (!HasInstalledHybridCLR())
            {
                Add(issues, ValidationSeverity.Error, "环境", "HybridCLR 尚未完成安装初始化，请先执行菜单 HybridCLR/Installer。");
            }

            if (!HybridCLRSettings.instance.enable)
            {
                Add(issues, ValidationSeverity.Error, "环境", "HybridCLRSettings.enable 当前为 false，热更不会生效。");
            }

            // 2. Scripting Backend 检查
            ScriptingImplementation backend = PlayerSettings.GetScriptingBackend(group);
            if (backend != ScriptingImplementation.IL2CPP)
            {
                Add(issues, ValidationSeverity.Error, "环境", $"当前平台 ({group}) Scripting Backend 为 {backend}，HybridCLR 必须使用 IL2CPP。");
            }

            // 3. 运行时配置文件 StreamingAssets/Nova/HybridCLR/loader_config.xml 检查
            string configFullPath = HybridCLRLoaderConfig.DefaultFullPath;
            if (!File.Exists(configFullPath))
            {
                Add(issues, ValidationSeverity.Error, "引导配置",
                    $"尚未生成随包引导配置文件：Assets/StreamingAssets/{HybridCLRLoaderConfig.DefaultStreamingRelativePath}。请在「配置与打包」页签设置入口场景并保存。");
            }
            else
            {
                try
                {
                    HybridCLRLoaderConfig cfg = HybridCLRLoaderConfig.ParseXml(File.ReadAllText(configFullPath), configFullPath);
                    cfg.Validate(configFullPath);
                }
                catch (Exception ex)
                {
                    Add(issues, ValidationSeverity.Error, "引导配置", ex.Message);
                }
            }

            // 4. 热更程序集配置、核心 AOT 锁定防误选、AOT→Hotfix 反向依赖、extern 扫描、首包场景误挂热更脚本
            List<string> hotUpdateAssemblies = SettingsUtil.HotUpdateAssemblyNamesExcludePreserved;
            if (hotUpdateAssemblies == null || hotUpdateAssemblies.Count == 0)
            {
                Add(issues, ValidationSeverity.Error, "程序集", "尚未配置任何热更程序集，请在「程序集管理」页签勾选需要热更的程序集。");
            }
            else
            {
                List<ProjectAssemblyInfo> allAssemblies = AssemblyDependencyAnalyzer.ScanProjectAssemblies();
                var lockedSet = new HashSet<string>(
                    allAssemblies.Where(a => a.IsLockedAot).Select(a => a.AssemblyName),
                    StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < hotUpdateAssemblies.Count; i++)
                {
                    if (lockedSet.Contains(hotUpdateAssemblies[i]))
                    {
                        Add(issues, ValidationSeverity.Error, "程序集",
                            $"受保护的 AOT/Editor 程序集 '{hotUpdateAssemblies[i]}' 被误加入热更列表，请在「程序集管理」页签移除。");
                    }
                }

                List<ReverseDependencyFinding> reverseDeps = AssemblyDependencyAnalyzer.DetectAotToHotfixReverseDependencies(allAssemblies, hotUpdateAssemblies);
                for (int i = 0; i < reverseDeps.Count; i++)
                {
                    ReverseDependencyFinding r = reverseDeps[i];
                    Add(issues, ValidationSeverity.Error, "反向依赖",
                        $"AOT 程序集 [{r.AotAssemblyName}] 反向引用了热更程序集 [{r.ReferencedHotUpdateAssemblyName}]（HybridCLR 禁止 AOT 静态依赖热更程序集）。");
                }

                string dllDir = SettingsUtil.GetHotUpdateDllsOutputDirByTarget(target);
                if (Directory.Exists(dllDir))
                {
                    List<ExternMethodFinding> externs = AssemblyDependencyAnalyzer.ScanExternMethods(dllDir, hotUpdateAssemblies);
                    for (int i = 0; i < externs.Count; i++)
                    {
                        ExternMethodFinding f = externs[i];
                        Add(issues, ValidationSeverity.Error, "Extern 禁止",
                            $"热更程序集包含 HybridCLR 9.0+/10.0 禁止的 extern/DllImport：[{f.AssemblyName}] {f.TypeFullName}.{f.MethodName}");
                    }
                }

                List<SceneHotfixScriptFinding> sceneHotfixScripts = AssemblyDependencyAnalyzer.ScanBuildScenesForHotfixScripts(hotUpdateAssemblies);
                for (int i = 0; i < sceneHotfixScripts.Count; i++)
                {
                    SceneHotfixScriptFinding s = sceneHotfixScripts[i];
                    Add(issues, ValidationSeverity.Error, "首包场景审计",
                        $"Build Settings 启用场景 '{s.ScenePath}' 直接引用了热更脚本 '{s.ScriptPath}'（属于热更程序集 {s.HotUpdateAssemblyName}），构建首包会导致脚本丢失！");
                }
            }

            // 5. 随包 AOT 元数据单文件检查（使用 ReadHeaderOnly 秒读，校验平台与 Development/Release 一致性）
            string aotFullPath = Path.Combine(Application.streamingAssetsPath, AssemblyPackFormat.DefaultAotMetadataRelativePath);
            if (!File.Exists(aotFullPath))
            {
                Add(issues, ValidationSeverity.Warning, "AOT 随包",
                    $"尚未生成随包 AOT 补充元数据：Assets/StreamingAssets/{AssemblyPackFormat.DefaultAotMetadataRelativePath}。构建原生包前请先执行一键打包 AOT 元数据。");
            }
            else
            {
                try
                {
                    using (FileStream fs = File.OpenRead(aotFullPath))
                    {
                        AssemblyPackHeader header = AssemblyPackFormat.ReadHeaderOnly(fs, AssemblyPackKind.AotMetadata);
                        if (!string.Equals(header.Manifest.buildTarget, target.ToString(), StringComparison.OrdinalIgnoreCase))
                        {
                            Add(issues, ValidationSeverity.Error, "AOT 随包",
                                $"aot_metadata.bin 目标平台不匹配：包内={header.Manifest.buildTarget}，当前={target}，请重新打包 AOT 元数据。");
                        }

                        if (header.Manifest.developmentBuild != activeDev)
                        {
                            Add(issues, ValidationSeverity.Error, "AOT 随包",
                                $"aot_metadata.bin 构建模式与 Unity Build Settings 不一致：包内={(header.Manifest.developmentBuild ? "Development" : "Release")}，" +
                                $"当前 Build Settings={(activeDev ? "Development" : "Release")}！请重新打包 AOT 元数据以防 UniTask 等结构体布局错位崩溃。");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Add(issues, ValidationSeverity.Error, "AOT 随包", $"读取 aot_metadata.bin 失败：{ex.Message}");
                }
            }

            // 6. 热更代码单文件检查（平台 + 模式 + 源码陈旧度告警）
            string hotfixFullPath = string.IsNullOrWhiteSpace(settings.hotUpdatePackOutputAssetPath)
                ? string.Empty
                : HybridCLRPackBuilder.ToProjectFullPath(settings.hotUpdatePackOutputAssetPath);
            if (string.IsNullOrEmpty(hotfixFullPath) || !File.Exists(hotfixFullPath))
            {
                Add(issues, ValidationSeverity.Warning, "热更单文件",
                    $"尚未生成热更代码单文件：{settings.hotUpdatePackOutputAssetPath}（记得先打包并纳入 VFS 构建）。");
            }
            else
            {
                try
                {
                    using (FileStream fs = File.OpenRead(hotfixFullPath))
                    {
                        AssemblyPackHeader header = AssemblyPackFormat.ReadHeaderOnly(fs, AssemblyPackKind.HotUpdate);
                        if (!string.Equals(header.Manifest.buildTarget, target.ToString(), StringComparison.OrdinalIgnoreCase))
                        {
                            Add(issues, ValidationSeverity.Warning, "热更单文件",
                                $"hotfix_code.bin 目标平台为 {header.Manifest.buildTarget}，与当前平台 {target} 不一致，建议重新打包。");
                        }

                        if (DateTime.TryParse(header.Manifest.buildTimeUtc, null, DateTimeStyles.RoundtripKind, out DateTime packUtc))
                        {
                            DateTime? latestSrcUtc = AssemblyDependencyAnalyzer.GetLatestHotfixSourceWriteTimeUtc(hotUpdateAssemblies);
                            if (latestSrcUtc.HasValue && latestSrcUtc.Value > packUtc.AddSeconds(1))
                            {
                                Add(issues, ValidationSeverity.Warning, "热更陈旧",
                                    $"检测到热更 C# 源码最新修改时间（{latestSrcUtc.Value.ToLocalTime():HH:mm:ss}）晚于 hotfix_code.bin（{packUtc.ToLocalTime():HH:mm:ss}），请重新打包热更程序集。");
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Add(issues, ValidationSeverity.Error, "热更单文件", $"读取 hotfix_code.bin 失败：{ex.Message}");
                }
            }

            if (issues.Count == 0)
            {
                Add(issues, ValidationSeverity.Info, "通过",
                    $"全部 HybridCLR 侧体检项通过！（Target={target}, Mode={(activeDev ? "Development" : "Release")}, HotUpdateAssemblies={hotUpdateAssemblies?.Count ?? 0}）");
            }

            return issues;
        }

        private static void Add(List<ValidationIssue> list, ValidationSeverity severity, string category, string message)
        {
            list.Add(new ValidationIssue
            {
                Severity = severity,
                Category = category,
                Message = message
            });
        }
    }
}
