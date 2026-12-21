using System;
using System.IO;
using System.Text;
using Cysharp.Threading.Tasks;
using MockGame.Core;
using Nova.VFS;
using UnityEngine;

namespace MockGame.Business
{
    /// <summary>
    /// 挂载在原工程入口场景 (MockEntry.unity) 上的热更 MonoBehaviour：
    /// 模拟“原有工程”入口框架（完全不引用 Nova.HybridCLRLoader），并输出全链路真机验证报告。
    /// </summary>
    public sealed class MockEntryController : MonoBehaviour
    {
        public string sceneLabel = "MockEntryScene-SerializedOK";
        public int expectedMagicNumber = 2026;
        public VFSAssetReference<GameObject> hotfixPrefabRef = new VFSAssetReference<GameObject>();
        public string hotfixPrefabFallbackVfsPath = "Default/MockProject/MockHotfixWidget";

        private string reportText = "正在执行 HybridCLR + VFS 验证...";
        private bool allPassed;

        private void Start()
        {
            RunValidationAsync().Forget();
        }

        private async UniTaskVoid RunValidationAsync()
        {
            var sb = new StringBuilder();
            bool passed = true;

            void Check(string name, bool ok, string detail)
            {
                if (!ok) passed = false;
                string line = $"[{(ok ? "PASS" : "FAIL")}] {name}: {detail}";
                sb.AppendLine(line);
                if (ok) Debug.Log("[MockValidation] " + line);
                else Debug.LogError("[MockValidation] " + line);
            }

            try
            {
                sb.AppendLine("=== HybridCLRLoader + Nova.VFS 真机闭环验证报告 ===");
                sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss} | Platform: {Application.platform} | Editor: {Application.isEditor}");
                sb.AppendLine($"HotfixBuildTag: {MockCoreService.HotfixBuildTag}");

                // 1. 场景上挂载的热更脚本序列化校验（直接验证 vfs_monoscripts 预加载对场景脚本绑定的影响）
                bool sceneFieldOk = string.Equals(sceneLabel, "MockEntryScene-SerializedOK", StringComparison.Ordinal);
                Check("1. VFS 场景热更 MonoBehaviour 挂载与序列化", sceneFieldOk, $"sceneLabel='{sceneLabel}'");

                // 2. 无参启动 VFS（验证 VFS v1.2.0 重复 InitAsync 自动忽略，原工程无需任何防重代码）
                bool alreadyInitByLoader = VirtualFileSystem.IsInitialized;
                await VirtualFileSystem.InitAsync();
                Check("2. VFS 运行时状态 (含重复 InitAsync 幂等验证)", VirtualFileSystem.IsInitialized,
                    $"InitializedByLoader={alreadyInitByLoader}, PlayMode={VirtualFileSystem.CurrentPlayMode}, Manifest={VirtualFileSystem.CurrentManifestVersion}");

                // 3. 跨热更程序集调用 + AOT 值类型泛型校验（v2.0 新方法 + 新计算逻辑）
                string genericResult = MockCoreService.RunValueTypeGenericCheck();
                string banner = MockCoreService.GetPatchBanner();
                bool genericOk = genericResult.Contains("SumWeight=10.0") && genericResult.Contains("LastTag=Gamma");
                Check("3. 跨热更程序集拓扑依赖 & AOT 值类型泛型 (v2.0 热更新逻辑)", genericOk, $"{genericResult} | Banner={banner}");

                // 4. 从 VFS 加载挂有热更脚本的 Prefab（直接验证 vfs_monoscripts 预加载对 Prefab 脚本绑定的影响）
                AsyncInstantiateHandle inst = hotfixPrefabRef != null && hotfixPrefabRef.IsValid
                    ? VirtualFileSystem.InstantiateAsync(hotfixPrefabRef)
                    : VirtualFileSystem.InstantiateAsync(hotfixPrefabFallbackVfsPath);

                await inst;
                if (!inst.IsSucceed || inst.Instance == null)
                {
                    Check("4. VFS 实例化热更 Prefab", false, $"加载失败：{inst.Error}");
                }
                else
                {
                    // 等一帧让 Start() 也跑完
                    await UniTask.Yield();
                    MockHotfixPrefabBehaviour comp = inst.Instance.GetComponent<MockHotfixPrefabBehaviour>();
                    bool prefabScriptOk = comp != null &&
                                          comp.AwakeExecuted &&
                                          comp.StartExecuted &&
                                          comp.magicNumber == expectedMagicNumber;
                    Check("4. VFS 热更 Prefab MonoBehaviour 挂载与反序列化 (vfs_monoscripts 关键验证)", prefabScriptOk,
                        comp == null
                            ? "GetComponent<MockHotfixPrefabBehaviour>() == null（脚本丢失/MissingScript！）"
                            : $"label='{comp.prefabLabel}', magic={comp.magicNumber}, Awake={comp.AwakeExecuted}, Start={comp.StartExecuted}");
                }

                // 5. RuntimeInitializeOnLoadMethod 补偿校验（多等一帧确保 PostScene 回调已完成）
                await UniTask.Yield();
                bool replayOk = MockCoreService.BeforeSceneLoadInvoked && MockCoreService.AfterSceneLoadInvoked;
                Check("5. 热更 [RuntimeInitializeOnLoadMethod] 补偿执行", replayOk,
                    $"BeforeSceneLoad={MockCoreService.BeforeSceneLoadInvoked}, AfterSceneLoad={MockCoreService.AfterSceneLoadInvoked}");
            }
            catch (Exception ex)
            {
                passed = false;
                sb.AppendLine($"[FAIL] 异常中断：{ex}");
                Debug.LogException(ex);
            }

            allPassed = passed;
            sb.AppendLine($"=== 最终结论: {(allPassed ? "ALL PASSED" : "FAILED")} ===");
            reportText = sb.ToString();
            Debug.Log(reportText);

            // 写出本地报告文件，方便 Windows 实机跑完直接查看结果
            try
            {
                string appRoot = Path.GetDirectoryName(Application.dataPath) ?? Application.dataPath;
                string reportPath = Path.Combine(appRoot, "HybridCLRValidationReport.txt");
                File.WriteAllText(reportPath, reportText, Encoding.UTF8);
                Debug.Log($"[MockValidation] 验证报告已写入：{reportPath}");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MockValidation] 写出报告文件失败：{ex.Message}");
            }

            // 支持自动化批处理验证参数 -auto-quit
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "-auto-quit", StringComparison.OrdinalIgnoreCase))
                {
                    await UniTask.Delay(TimeSpan.FromSeconds(0.5));
                    Application.Quit(allPassed ? 0 : 1);
                    break;
                }
            }
        }

        private void OnGUI()
        {
            GUILayout.BeginArea(new Rect(20f, 20f, Screen.width - 40f, Screen.height - 40f), GUI.skin.box);
            Color prev = GUI.color;
            GUI.color = allPassed ? new Color(0.4f, 1f, 0.5f) : Color.yellow;
            GUILayout.Label(allPassed ? "ALL VALIDATION PASSED" : "VALIDATION STATUS", GUI.skin.box);
            GUI.color = prev;
            GUILayout.TextArea(reportText, GUILayout.ExpandHeight(true));
            GUILayout.EndArea();
        }
    }
}
