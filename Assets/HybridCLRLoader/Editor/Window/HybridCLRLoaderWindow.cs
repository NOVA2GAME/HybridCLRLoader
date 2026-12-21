using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using HybridCLR;
using Nova.VFS;
using UnityEditor;
using UnityEngine;

namespace Nova.HybridCLRLoader.Editor
{
    /// <summary>
    /// 供引导工作台复用 VFS 原生 VFSSceneReference Inspector 绘制器的内部轻量载体（HideAndDontSave，不落盘资产）。
    /// </summary>
    internal sealed class EntrySceneRefProxy : ScriptableObject
    {
        public VFSSceneReference entrySceneRef = new VFSSceneReference();
    }

    /// <summary>
    /// Nova HybridCLR 工程级 3 页签引导工作台（菜单：Nova > HybridCLR 引导工作台）：
    /// - Tab 0：配置与打包（读写 StreamingAssets/Nova/HybridCLR/loader_config.xml + 一键 AOT/Hotfix 打包 + 陈旧度/模式错配告警）
    /// - Tab 1：程序集管理（扫描全工程 .asmdef / Assembly-CSharp + 锁定 AOT + 双向同步 HybridCLRSettings + 反向依赖拦截 + 拓扑顺序预览）
    /// - Tab 2：容器检视与体检（ReadHeaderOnly 秒读 .bin 清单 + 一键 SHA256 自检 + 全量 HybridCLR 构建前体检）
    /// </summary>
    public sealed class HybridCLRLoaderWindow : EditorWindow
    {
        private static readonly string[] TabTitles = { "配置与打包", "程序集管理", "容器检视与体检" };
        private static readonly string[] PackInspectTitles = { "热更单文件 (hotfix_code.bin)", "AOT 随包 (aot_metadata.bin)" };

        private int activeTab;
        private int inspectPackIndex;
        private Vector2 scrollPos;

        // Tab 0: loader_config.xml 编辑器态
        private HybridCLRLoaderConfig editingConfig;
        private bool configDirty;
        private string configLoadError;
        private EntrySceneRefProxy sceneRefProxy;
        private SerializedObject sceneRefSerializedObj;

        // Tab 1: 程序集管理缓存
        private List<ProjectAssemblyInfo> scannedAssemblies;
        private bool showLockedAssemblies;

        // Tab 2: 容器检视与体检缓存
        private AssemblyPackHeader inspectedHeader;
        private string inspectedPath;
        private string inspectError;
        private string lastVerifyMessage;
        private MessageType lastVerifyMessageType = MessageType.None;
        private List<ValidationIssue> lastIssues;

        [MenuItem("Nova/HybridCLR 引导工作台", priority = 100)]
        public static void Open()
        {
            var window = GetWindow<HybridCLRLoaderWindow>("HybridCLR 引导工作台");
            window.minSize = new Vector2(640f, 560f);
            window.Show();
        }

        private void OnEnable()
        {
            EnsureSceneRefProxy();
            ReloadLoaderConfig();
            RefreshAssemblyScan();
            RefreshInspectedPack();
        }

        private void OnDisable()
        {
            if (sceneRefProxy != null)
            {
                DestroyImmediate(sceneRefProxy);
                sceneRefProxy = null;
            }
            sceneRefSerializedObj = null;
        }

        private void OnGUI()
        {
            BuildTarget activeTarget = EditorUserBuildSettings.activeBuildTarget;
            BuildTargetGroup activeGroup = BuildPipeline.GetBuildTargetGroup(activeTarget);

            DrawEnvironmentHeader(activeTarget, activeGroup);
            EditorGUILayout.Space(4f);

            int nextTab = GUILayout.Toolbar(activeTab, TabTitles, GUILayout.Height(26f));
            if (nextTab != activeTab)
            {
                activeTab = nextTab;
                if (activeTab == 1)
                    RefreshAssemblyScan();
                else if (activeTab == 2)
                    RefreshInspectedPack();
            }

            EditorGUILayout.Space(6f);
            scrollPos = EditorGUILayout.BeginScrollView(scrollPos);

            switch (activeTab)
            {
                case 0:
                    DrawConfigAndPackTab(activeTarget);
                    break;
                case 1:
                    DrawAssembliesTab();
                    break;
                case 2:
                    DrawInspectorAndAuditTab(activeTarget);
                    break;
            }

            EditorGUILayout.EndScrollView();
        }

        // =====================================================================
        // 顶部环境总览
        // =====================================================================

        private static void DrawEnvironmentHeader(BuildTarget target, BuildTargetGroup group)
        {
            EditorGUILayout.BeginVertical("box");
            bool installed = HybridCLRPrebuildValidator.HasInstalledHybridCLR();
            ScriptingImplementation backend = PlayerSettings.GetScriptingBackend(group);
            bool devBuild = EditorUserBuildSettings.development;
            int hotCount = SettingsUtil.HotUpdateAssemblyNamesExcludePreserved.Count;

            EditorGUILayout.LabelField(
                $"平台：{target}  |  后端：{backend}  |  构建模式：{(devBuild ? "Development" : "Release")}  |  HybridCLR：{(installed ? "已安装" : "未安装")}  |  热更程序集：{hotCount}",
                EditorStyles.boldLabel);

            if (backend != ScriptingImplementation.IL2CPP)
            {
                EditorGUILayout.Space(2f);
                if (GUILayout.Button("一键切换 Scripting Backend 为 IL2CPP", GUILayout.Width(240f), GUILayout.Height(22f)))
                    PlayerSettings.SetScriptingBackend(group, ScriptingImplementation.IL2CPP);
            }

            EditorGUILayout.EndVertical();
        }

        // =====================================================================
        // Tab 0：配置与打包
        // =====================================================================

        private void DrawConfigAndPackTab(BuildTarget activeTarget)
        {
            DrawRuntimeXmlConfigSection();
            EditorGUILayout.Space(8f);
            DrawPackOptionsAndActionsSection(activeTarget);
        }

        private void DrawRuntimeXmlConfigSection()
        {
            EditorGUILayout.BeginVertical("box");
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField($"运行时引导配置（StreamingAssets/{HybridCLRLoaderConfig.DefaultStreamingRelativePath}）", EditorStyles.boldLabel);
            if (configDirty)
            {
                Color prev = GUI.color;
                GUI.color = new Color(1f, 0.8f, 0.2f);
                GUILayout.Label("● 未保存", EditorStyles.boldLabel, GUILayout.Width(64f));
                GUI.color = prev;
            }
            EditorGUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(configLoadError))
                EditorGUILayout.HelpBox(configLoadError, MessageType.Warning);

            EnsureSceneRefProxy();
            sceneRefSerializedObj.Update();
            SerializedProperty sceneRefProp = sceneRefSerializedObj.FindProperty("entrySceneRef");

            EditorGUI.BeginChangeCheck();
            EditorGUILayout.PropertyField(sceneRefProp, new GUIContent("原工程入口场景（必填）", "支持拖拽 Scene 资产，或点击右侧圆圈按钮从 VFS 目录树挑选；仅保存 GUID，不产生壳包硬依赖。"));
            if (EditorGUI.EndChangeCheck())
                sceneRefSerializedObj.ApplyModifiedProperties();

            // VFS Picker 弹窗通过异步回调写回 SerializedObject，这里每帧对比同步以确保弹窗选完立即标脏
            string currentProxyGuid = sceneRefProxy.entrySceneRef?.Guid ?? string.Empty;
            if (!string.Equals(currentProxyGuid, editingConfig.EntrySceneGuid ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            {
                editingConfig.EntrySceneGuid = currentProxyGuid;
                configDirty = true;
            }

            EditorGUI.BeginChangeCheck();
            editingConfig.HotUpdatePackVfsPath = EditorGUILayout.TextField(
                new GUIContent("热更包 VFS 相对路径（约定）", "固定 VFS 虚拟路径字符串（从磁盘名开始，默认 Default/Hotfix/hotfix_code），防止文件重建导致 GUID 漂移。"),
                editingConfig.HotUpdatePackVfsPath);
            editingConfig.InvokeRuntimeInitializeOnLoad = EditorGUILayout.Toggle(
                new GUIContent("补偿 RuntimeInitializeOnLoad", "热更程序集加载后自动按阶段补调 [RuntimeInitializeOnLoadMethod] 静态方法。"),
                editingConfig.InvokeRuntimeInitializeOnLoad);
            if (EditorGUI.EndChangeCheck())
                configDirty = true;

            if (string.IsNullOrWhiteSpace(editingConfig.EntrySceneGuid))
            {
                EditorGUILayout.HelpBox("请先选择「原工程入口场景」并点击下方「保存引导配置」。", MessageType.Error);
            }

            EditorGUILayout.Space(4f);
            EditorGUILayout.BeginHorizontal();
            GUI.backgroundColor = configDirty ? new Color(0.35f, 0.85f, 0.45f) : Color.white;
            if (GUILayout.Button("保存引导配置 (写入 XML)", GUILayout.Height(26f)))
            {
                ExecuteSafely(() =>
                {
                    HybridCLRLoaderConfig.SaveToFile(editingConfig);
                    AssetDatabase.Refresh();
                    configDirty = false;
                    configLoadError = null;
                    Debug.Log($"[HybridCLRLoader] 已保存引导配置：{HybridCLRLoaderConfig.DefaultFullPath}");
                });
            }
            GUI.backgroundColor = Color.white;

            if (GUILayout.Button("重新加载", GUILayout.Width(80f), GUILayout.Height(26f)))
                ReloadLoaderConfig();

            if (GUILayout.Button("定位 XML", GUILayout.Width(80f), GUILayout.Height(26f)))
            {
                string full = HybridCLRLoaderConfig.DefaultFullPath;
                if (File.Exists(full))
                    EditorUtility.RevealInFinder(full);
                else
                    EditorUtility.DisplayDialog("定位 XML", $"尚未生成配置文件：\n{full}", "确定");
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.EndVertical();
        }

        private void DrawPackOptionsAndActionsSection(BuildTarget activeTarget)
        {
            var settings = HybridCLRLoaderEditorSettings.instance;

            EditorGUILayout.BeginVertical("box");
            EditorGUILayout.LabelField("程序集打包配置与状态", EditorStyles.boldLabel);

            EditorGUI.BeginChangeCheck();
            settings.hotUpdatePackOutputAssetPath = EditorGUILayout.TextField("热更单文件输出路径", settings.hotUpdatePackOutputAssetPath);
            settings.includePdbInHotUpdatePack = EditorGUILayout.Toggle("热更包附带 PDB 符号", settings.includePdbInHotUpdatePack);
            settings.includeCommonCoreAotAssemblies = EditorGUILayout.Toggle("AOT 元数据包含常用核心库", settings.includeCommonCoreAotAssemblies);
            settings.entryScenePathOverride = EditorGUILayout.TextField("热更清单覆写入口路径（可选）", settings.entryScenePathOverride);
            if (EditorGUI.EndChangeCheck())
                HybridCLRLoaderEditorSettings.SaveSettings();

            EditorGUILayout.Space(4f);
            DrawAotPackStatusBanner(activeTarget);
            DrawHotfixPackStatusBanner(activeTarget, settings);

            EditorGUILayout.Space(8f);
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("1. GenerateAll + 打包 AOT 元数据\n(→ StreamingAssets 随包)", GUILayout.Height(42f)))
            {
                ExecuteSafely(() =>
                {
                    HybridCLRPackBuilder.BuildAotMetadataPack(activeTarget, runGenerateAllFirst: true);
                    RefreshInspectedPack();
                });
            }

            GUI.backgroundColor = new Color(0.35f, 0.8f, 0.45f, 1f);
            if (GUILayout.Button("2. 编译并打包热更程序集单文件\n(→ hotfix_code.bin 交由 VFS 管理)", GUILayout.Height(42f)))
            {
                ExecuteSafely(() =>
                {
                    HybridCLRPackBuilder.BuildHotUpdatePack(activeTarget, compileFirst: true);
                    RefreshInspectedPack();
                });
            }
            GUI.backgroundColor = Color.white;
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(4f);
            EditorGUILayout.HelpBox(
                "标准节奏（最终构建完全走 Unity 原生 Build Settings）：\n" +
                "• 首次出底包 / AOT 变更：点击 [1] 打包 AOT 元数据 → 点击 [2] 打包热更单文件 → VFS 构建资源包 → 在 Unity Build Settings 勾选引导场景正常 Build。\n" +
                "• 日常纯代码热更：只需点击 [2] 重新打包 hotfix_code.bin → VFS 打包发布新资源版本即可，无需重出底包。",
                MessageType.Info);

            EditorGUILayout.EndVertical();
        }

        private static void DrawAotPackStatusBanner(BuildTarget activeTarget)
        {
            string aotPath = Path.Combine(Application.streamingAssetsPath, AssemblyPackFormat.DefaultAotMetadataRelativePath);
            if (!File.Exists(aotPath))
            {
                EditorGUILayout.HelpBox($"AOT 随包（无人值守）：尚未生成（StreamingAssets/{AssemblyPackFormat.DefaultAotMetadataRelativePath}）", MessageType.Warning);
                return;
            }

            try
            {
                using (FileStream fs = File.OpenRead(aotPath))
                {
                    AssemblyPackHeader header = AssemblyPackFormat.ReadHeaderOnly(fs, AssemblyPackKind.AotMetadata);
                    bool devMismatch = header.Manifest.developmentBuild != EditorUserBuildSettings.development;
                    bool targetMismatch = !string.Equals(header.Manifest.buildTarget, activeTarget.ToString(), StringComparison.OrdinalIgnoreCase);

                    string timeText = FormatUtcToLocal(header.Manifest.buildTimeUtc);
                    string summary = $"AOT 随包：{header.Manifest.entries.Count} 个程序集 | {header.TotalFileLength / 1024.0:F1} KB | " +
                                     $"{header.Manifest.buildTarget} / {(header.Manifest.developmentBuild ? "Development" : "Release")} | {timeText}";

                    if (devMismatch || targetMismatch)
                    {
                        EditorGUILayout.HelpBox(summary + "\n⚠ 与当前 Unity Build Settings 的平台或 Development/Release 模式不一致，请重新执行 [1]！", MessageType.Error);
                    }
                    else
                    {
                        EditorGUILayout.LabelField(summary, EditorStyles.miniLabel);
                    }
                }
            }
            catch (Exception ex)
            {
                EditorGUILayout.HelpBox($"AOT 随包损坏或无法读取：{ex.Message}", MessageType.Error);
            }
        }

        private static void DrawHotfixPackStatusBanner(BuildTarget activeTarget, HybridCLRLoaderEditorSettings settings)
        {
            string hotfixPath = string.IsNullOrWhiteSpace(settings.hotUpdatePackOutputAssetPath)
                ? string.Empty
                : HybridCLRPackBuilder.ToProjectFullPath(settings.hotUpdatePackOutputAssetPath);

            if (string.IsNullOrEmpty(hotfixPath) || !File.Exists(hotfixPath))
            {
                EditorGUILayout.HelpBox($"热更单文件：尚未生成（{settings.hotUpdatePackOutputAssetPath}）", MessageType.Warning);
                return;
            }

            try
            {
                using (FileStream fs = File.OpenRead(hotfixPath))
                {
                    AssemblyPackHeader header = AssemblyPackFormat.ReadHeaderOnly(fs, AssemblyPackKind.HotUpdate);
                    string timeText = FormatUtcToLocal(header.Manifest.buildTimeUtc);
                    string summary = $"热更单文件：{header.Manifest.entries.Count} 个程序集 | {header.TotalFileLength / 1024.0:F1} KB | " +
                                     $"{header.Manifest.buildTarget} / {(header.Manifest.developmentBuild ? "Development" : "Release")} | {timeText}";

                    bool isStale = false;
                    if (DateTime.TryParse(header.Manifest.buildTimeUtc, null, DateTimeStyles.RoundtripKind, out DateTime packUtc))
                    {
                        DateTime? latestSrc = AssemblyDependencyAnalyzer.GetLatestHotfixSourceWriteTimeUtc(SettingsUtil.HotUpdateAssemblyNamesExcludePreserved);
                        if (latestSrc.HasValue && latestSrc.Value > packUtc.AddSeconds(1))
                            isStale = true;
                    }

                    if (isStale)
                    {
                        EditorGUILayout.HelpBox(summary + "\n⚠ 检测到热更 C# 源码已修改，建议重新执行 [2] 打包热更单文件。", MessageType.Warning);
                    }
                    else
                    {
                        EditorGUILayout.LabelField(summary, EditorStyles.miniLabel);
                    }
                }
            }
            catch (Exception ex)
            {
                EditorGUILayout.HelpBox($"热更单文件损坏或无法读取：{ex.Message}", MessageType.Error);
            }
        }

        // =====================================================================
        // Tab 1：程序集管理（双向同步 HybridCLRSettings + 反向依赖拦截）
        // =====================================================================

        private void DrawAssembliesTab()
        {
            if (scannedAssemblies == null)
                RefreshAssemblyScan();

            var selectedSet = new HashSet<string>(
                SettingsUtil.HotUpdateAssemblyNamesExcludePreserved.Select(AssemblyDependencyAnalyzer.NormalizeAssemblyName),
                StringComparer.OrdinalIgnoreCase);

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("工程程序集列表（勾选结果实时双向同步至 HybridCLRSettings）", EditorStyles.boldLabel);
            if (GUILayout.Button("刷新扫描", GUILayout.Width(80f)))
                RefreshAssemblyScan();
            EditorGUILayout.EndHorizontal();

            // 1. 反向依赖实时红灯拦截
            List<ReverseDependencyFinding> reverseDeps = AssemblyDependencyAnalyzer.DetectAotToHotfixReverseDependencies(scannedAssemblies, selectedSet);
            if (reverseDeps.Count > 0)
            {
                string lines = string.Join("\n", reverseDeps.Select(r => $"• AOT [{r.AotAssemblyName}] → 引用了热更 [{r.ReferencedHotUpdateAssemblyName}]"));
                EditorGUILayout.HelpBox($"检测到非法反向依赖（HybridCLR 禁止 AOT 静态引用热更程序集）：\n{lines}", MessageType.Error);
            }

            // 2. 实时静态拓扑加载顺序预览
            var refGraph = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < scannedAssemblies.Count; i++)
                refGraph[scannedAssemblies[i].AssemblyName] = scannedAssemblies[i].References;

            List<string> orderedPreview = AssemblyDependencyAnalyzer.SortAssembliesByReferenceGraph(selectedSet.ToList(), refGraph);
            EditorGUILayout.BeginVertical("box");
            EditorGUILayout.LabelField(
                orderedPreview.Count > 0
                    ? $"预计拓扑加载顺序 ({orderedPreview.Count})：{string.Join("  →  ", orderedPreview)}"
                    : "预计拓扑加载顺序：（尚未勾选任何热更程序集）",
                EditorStyles.miniBoldLabel);
            EditorGUILayout.EndVertical();

            EditorGUILayout.Space(4f);

            // 3. 可选业务程序集
            bool selectionChanged = false;
            EditorGUILayout.BeginVertical("box");
            EditorGUILayout.LabelField("可热更程序集", EditorStyles.boldLabel);

            int selectableCount = 0;
            for (int i = 0; i < scannedAssemblies.Count; i++)
            {
                ProjectAssemblyInfo info = scannedAssemblies[i];
                if (info.IsLockedAot)
                    continue;

                selectableCount++;
                bool wasSelected = selectedSet.Contains(info.AssemblyName);
                EditorGUILayout.BeginHorizontal();
                bool nowSelected = EditorGUILayout.ToggleLeft(info.AssemblyName, wasSelected, GUILayout.Width(240f));
                EditorGUILayout.LabelField(info.AsmdefAssetPath, EditorStyles.miniLabel);
                EditorGUILayout.EndHorizontal();

                if (nowSelected != wasSelected)
                {
                    if (nowSelected) selectedSet.Add(info.AssemblyName);
                    else selectedSet.Remove(info.AssemblyName);
                    selectionChanged = true;
                }
            }

            if (selectableCount == 0)
                EditorGUILayout.HelpBox("当前 Assets/ 下未扫描到可选业务程序集。", MessageType.Info);

            EditorGUILayout.EndVertical();

            if (selectionChanged)
            {
                HybridCLRPackBuilder.SyncHotUpdateAssembliesToHybridCLRSettings(scannedAssemblies, selectedSet);
                Debug.Log($"[HybridCLRLoader] 已同步热更程序集至 HybridCLRSettings：[{string.Join(", ", selectedSet)}]");
            }

            EditorGUILayout.Space(6f);

            // 4. 锁定 AOT / Editor 程序集（防误选）
            int lockedCount = scannedAssemblies.Count(a => a.IsLockedAot);
            EditorGUILayout.BeginVertical("box");
            showLockedAssemblies = EditorGUILayout.Foldout(showLockedAssemblies, $"已锁定保护的 AOT / Editor 程序集 ({lockedCount}，不可勾选为热更)", true);
            if (showLockedAssemblies)
            {
                EditorGUI.BeginDisabledGroup(true);
                for (int i = 0; i < scannedAssemblies.Count; i++)
                {
                    ProjectAssemblyInfo info = scannedAssemblies[i];
                    if (!info.IsLockedAot)
                        continue;

                    EditorGUILayout.BeginHorizontal();
                    EditorGUILayout.ToggleLeft(info.AssemblyName, false, GUILayout.Width(240f));
                    EditorGUILayout.LabelField($"[{info.LockReason}] {info.AsmdefAssetPath}", EditorStyles.miniLabel);
                    EditorGUILayout.EndHorizontal();
                }
                EditorGUI.EndDisabledGroup();
            }
            EditorGUILayout.EndVertical();
        }

        // =====================================================================
        // Tab 2：容器检视与全量体检
        // =====================================================================

        private void DrawInspectorAndAuditTab(BuildTarget activeTarget)
        {
            DrawPackInspectorSection();
            EditorGUILayout.Space(10f);
            DrawPrebuildAuditSection(activeTarget);
        }

        private void DrawPackInspectorSection()
        {
            EditorGUILayout.BeginVertical("box");
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("单文件容器检视器（仅读头，不解压负载）", EditorStyles.boldLabel);
            if (GUILayout.Button("刷新", GUILayout.Width(60f)))
                RefreshInspectedPack();
            EditorGUILayout.EndHorizontal();

            int nextIdx = GUILayout.Toolbar(inspectPackIndex, PackInspectTitles, GUILayout.Height(22f));
            if (nextIdx != inspectPackIndex)
            {
                inspectPackIndex = nextIdx;
                lastVerifyMessage = null;
                RefreshInspectedPack();
            }

            EditorGUILayout.LabelField($"文件：{inspectedPath}", EditorStyles.miniLabel);

            if (!string.IsNullOrEmpty(inspectError))
            {
                EditorGUILayout.HelpBox(inspectError, MessageType.Warning);
            }
            else if (inspectedHeader != null)
            {
                long rawLen = inspectedHeader.EstimatedRawPayloadLength;
                float ratio = rawLen > 0 ? (inspectedHeader.TotalFileLength * 100f / rawLen) : 100f;

                EditorGUILayout.LabelField(
                    $"类型：{inspectedHeader.Kind}  |  格式 v{inspectedHeader.FormatVersion}  |  目标：{inspectedHeader.Manifest.buildTarget}  |  " +
                    $"模式：{(inspectedHeader.Manifest.developmentBuild ? "Development" : "Release")}");
                EditorGUILayout.LabelField(
                    $"体积：{inspectedHeader.TotalFileLength / 1024.0:F1} KB（原始 {rawLen / 1024.0:F1} KB，压缩率 {ratio:F1}%）  |  " +
                    $"构建时间：{FormatUtcToLocal(inspectedHeader.Manifest.buildTimeUtc)}");

                EditorGUILayout.Space(4f);
                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("一键完整性自检 (解压校验全部 SHA256)", GUILayout.Height(24f)))
                    VerifyInspectedPackIntegrity();
                if (GUILayout.Button("在资源管理器定位", GUILayout.Width(130f), GUILayout.Height(24f)) && File.Exists(inspectedPath))
                    EditorUtility.RevealInFinder(inspectedPath);
                EditorGUILayout.EndHorizontal();

                if (!string.IsNullOrEmpty(lastVerifyMessage))
                    EditorGUILayout.HelpBox(lastVerifyMessage, lastVerifyMessageType);

                EditorGUILayout.Space(4f);
                EditorGUILayout.LabelField($"包内程序集清单（按加载顺序，共 {inspectedHeader.Manifest.entries.Count} 项）：", EditorStyles.miniBoldLabel);

                for (int i = 0; i < inspectedHeader.Manifest.entries.Count; i++)
                {
                    AssemblyPackEntry e = inspectedHeader.Manifest.entries[i];
                    string shortHash = string.IsNullOrEmpty(e.dllSha256)
                        ? "-"
                        : e.dllSha256.Substring(0, Math.Min(12, e.dllSha256.Length));
                    string pdbPart = e.pdbLength > 0 ? $"  |  PDB {e.pdbLength / 1024.0:F1} KB" : string.Empty;
                    EditorGUILayout.LabelField($"  #{i + 1:D2}  {e.assemblyName}   (DLL {e.dllLength / 1024.0:F1} KB{pdbPart}  |  SHA256:{shortHash}...)", EditorStyles.miniLabel);
                }
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawPrebuildAuditSection(BuildTarget activeTarget)
        {
            EditorGUILayout.BeginVertical("box");
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("HybridCLR 构建前全量体检", EditorStyles.boldLabel);
            if (GUILayout.Button("立即执行体检", GUILayout.Width(120f), GUILayout.Height(24f)))
            {
                lastIssues = HybridCLRPrebuildValidator.ValidateAll(activeTarget);
            }
            EditorGUILayout.EndHorizontal();

            if (lastIssues == null || lastIssues.Count == 0)
            {
                EditorGUILayout.HelpBox("点击「立即执行体检」检查环境、loader_config.xml、反向依赖、extern、模式一致性、源码陈旧度与首包场景热更脚本误挂。", MessageType.Info);
            }
            else
            {
                for (int i = 0; i < lastIssues.Count; i++)
                {
                    ValidationIssue issue = lastIssues[i];
                    MessageType msgType = issue.Severity == ValidationSeverity.Error
                        ? MessageType.Error
                        : issue.Severity == ValidationSeverity.Warning
                            ? MessageType.Warning
                            : MessageType.Info;
                    EditorGUILayout.HelpBox($"[{issue.Category}] {issue.Message}", msgType);
                }
            }

            EditorGUILayout.EndVertical();
        }

        // =====================================================================
        // 内部辅助方法
        // =====================================================================

        private void EnsureSceneRefProxy()
        {
            if (sceneRefProxy == null)
            {
                sceneRefProxy = CreateInstance<EntrySceneRefProxy>();
                // 注意：禁止使用 HideAndDontSave（它内部包含 HideFlags.NotEditable，会导致 PropertyField 变灰禁用）
                sceneRefProxy.hideFlags = HideFlags.DontSave;
                sceneRefSerializedObj = new SerializedObject(sceneRefProxy);
            }
        }

        private void ReloadLoaderConfig()
        {
            EnsureSceneRefProxy();
            configLoadError = null;
            configDirty = false;

            string fullPath = HybridCLRLoaderConfig.DefaultFullPath;
            if (!File.Exists(fullPath))
            {
                editingConfig = HybridCLRLoaderConfig.CreateDefault();
            }
            else
            {
                try
                {
                    editingConfig = HybridCLRLoaderConfig.ParseXml(File.ReadAllText(fullPath), fullPath);
                }
                catch (Exception ex)
                {
                    editingConfig = HybridCLRLoaderConfig.CreateDefault();
                    configLoadError = $"现有 loader_config.xml 解析失败（已加载默认值，重新保存可修复）：{ex.Message}";
                }
            }

            sceneRefProxy.entrySceneRef = new VFSSceneReference(editingConfig.EntrySceneGuid);
            sceneRefSerializedObj.Update();
        }

        private void RefreshAssemblyScan()
        {
            scannedAssemblies = AssemblyDependencyAnalyzer.ScanProjectAssemblies();
        }

        private void RefreshInspectedPack()
        {
            inspectedHeader = null;
            inspectError = null;

            var settings = HybridCLRLoaderEditorSettings.instance;
            AssemblyPackKind expectedKind;
            if (inspectPackIndex == 0)
            {
                inspectedPath = string.IsNullOrWhiteSpace(settings.hotUpdatePackOutputAssetPath)
                    ? string.Empty
                    : HybridCLRPackBuilder.ToProjectFullPath(settings.hotUpdatePackOutputAssetPath);
                expectedKind = AssemblyPackKind.HotUpdate;
            }
            else
            {
                inspectedPath = Path.Combine(Application.streamingAssetsPath, AssemblyPackFormat.DefaultAotMetadataRelativePath);
                expectedKind = AssemblyPackKind.AotMetadata;
            }

            if (string.IsNullOrEmpty(inspectedPath) || !File.Exists(inspectedPath))
            {
                inspectError = "目标容器文件尚未生成，请先在「配置与打包」页签执行对应打包操作。";
                return;
            }

            try
            {
                using (FileStream fs = File.OpenRead(inspectedPath))
                    inspectedHeader = AssemblyPackFormat.ReadHeaderOnly(fs, expectedKind);
            }
            catch (Exception ex)
            {
                inspectError = $"读取容器头失败：{ex.Message}";
            }
        }

        private void VerifyInspectedPackIntegrity()
        {
            if (string.IsNullOrEmpty(inspectedPath) || !File.Exists(inspectedPath))
                return;

            try
            {
                AssemblyPackKind expectedKind = inspectPackIndex == 0 ? AssemblyPackKind.HotUpdate : AssemblyPackKind.AotMetadata;
                AssemblyPackData data = AssemblyPackFormat.Read(File.ReadAllBytes(inspectedPath), expectedKind);
                data.VerifyAllEntries();
                lastVerifyMessage = $"完整性自检通过！全部 {data.Manifest.entries.Count} 个程序集条目解压及 SHA256 校验均一致。";
                lastVerifyMessageType = MessageType.Info;
            }
            catch (Exception ex)
            {
                lastVerifyMessage = $"完整性自检失败：{ex.Message}";
                lastVerifyMessageType = MessageType.Error;
            }
        }

        private static string FormatUtcToLocal(string utcIso)
        {
            if (DateTime.TryParse(utcIso, null, DateTimeStyles.RoundtripKind, out DateTime dt))
                return dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            return string.IsNullOrEmpty(utcIso) ? "-" : utcIso;
        }

        private void ExecuteSafely(Action action)
        {
            // 延迟到当前 OnGUI 帧结束后再执行（避免 BuildPipeline / AssetDatabase.Refresh / DisplayDialog 打断 IMGUI 布局栈导致 EndLayoutGroup 报错）
            EditorApplication.delayCall += () =>
            {
                try
                {
                    action();
                    lastIssues = HybridCLRPrebuildValidator.ValidateAll(EditorUserBuildSettings.activeBuildTarget);
                    if (this != null)
                        Repaint();
                }
                catch (Exception ex)
                {
                    Debug.LogError(ex);
                    EditorUtility.DisplayDialog("HybridCLR 引导工作台", ex.Message, "确定");
                }
            };
        }
    }
}
