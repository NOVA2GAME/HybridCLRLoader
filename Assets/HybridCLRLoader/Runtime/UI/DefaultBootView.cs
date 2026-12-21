using System;
using Cysharp.Threading.Tasks;
using Nova.VFS;
using UnityEngine;

namespace Nova.HybridCLRLoader
{
    /// <summary>
    /// 零依赖默认引导视图（纯 IMGUI，不引入额外字体/UGUI 预制体资源）。
    /// 业务工程可在 Boot 场景中挂载自定义 MonoBehaviour 实现 IBootView 替换。
    /// </summary>
    public sealed class DefaultBootView : MonoBehaviour, IBootView
    {
        private string statusText = "正在启动...";
        private float progress;
        private bool isVisible = true;

        private VFSDownloadHandle activeDownload;
        private bool hasError;
        private string errorMessage;
        private UniTaskCompletionSource<bool> errorDecisionTcs;

        public void OnStageChanged(BootStage stage, string message, float stageProgress)
        {
            statusText = message;
            progress = Mathf.Clamp01(stageProgress);
            if (stage == BootStage.Completed)
                isVisible = false;
        }

        public async UniTask OnWeakOnlineUpdateAsync(VFSDownloadHandle downloadHandle)
        {
            activeDownload = downloadHandle;
            try
            {
                statusText = $"正在更新资源（{downloadHandle.PendingPackageCount} 个包，{FormatBytes(downloadHandle.TotalBytes)}）...";
                downloadHandle.Start();
                while (!downloadHandle.IsDone)
                {
                    progress = downloadHandle.Progress;
                    statusText = $"正在更新资源 {progress * 100f:F1}% ({FormatBytes((ulong)Mathf.Max(0, (float)downloadHandle.SpeedBytesPerSecond))}/s)";
                    await UniTask.Yield();
                }
            }
            finally
            {
                activeDownload = null;
            }
        }

        public UniTask<bool> OnErrorAsync(BootStage stage, Exception exception)
        {
            hasError = true;
            errorMessage = $"启动失败 [{stage}]：{exception.Message}";
            errorDecisionTcs = new UniTaskCompletionSource<bool>();
            return errorDecisionTcs.Task;
        }

        private void OnGUI()
        {
            if (!isVisible)
                return;

            float width = Mathf.Min(560f, Screen.width - 40f);
            float height = hasError ? 220f : 130f;
            Rect boxRect = new Rect((Screen.width - width) * 0.5f, (Screen.height - height) * 0.5f, width, height);

            GUI.Box(boxRect, "Nova HybridCLR Bootstrap");

            GUILayout.BeginArea(new Rect(boxRect.x + 16f, boxRect.y + 32f, boxRect.width - 32f, boxRect.height - 44f));
            GUILayout.Label(hasError ? errorMessage : statusText);
            GUILayout.Space(8f);

            if (!hasError)
            {
                Rect barBg = GUILayoutUtility.GetRect(boxRect.width - 32f, 20f);
                GUI.Box(barBg, string.Empty);
                Rect barFill = new Rect(barBg.x + 2f, barBg.y + 2f, (barBg.width - 4f) * Mathf.Clamp01(progress), barBg.height - 4f);
                Color prev = GUI.color;
                GUI.color = new Color(0.2f, 0.7f, 0.35f, 1f);
                GUI.DrawTexture(barFill, Texture2D.whiteTexture);
                GUI.color = prev;

                if (activeDownload != null && !activeDownload.IsDone)
                {
                    GUILayout.Space(8f);
                    if (GUILayout.Button("跳过更新（使用本地版本）", GUILayout.Height(26f)))
                        activeDownload.Cancel();
                }
            }
            else
            {
                GUILayout.FlexibleSpace();
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("重试", GUILayout.Height(30f)))
                {
                    hasError = false;
                    errorDecisionTcs?.TrySetResult(true);
                }
                if (GUILayout.Button("退出", GUILayout.Height(30f)))
                {
                    hasError = false;
                    errorDecisionTcs?.TrySetResult(false);
                }
                GUILayout.EndHorizontal();
            }

            GUILayout.EndArea();
        }

        private static string FormatBytes(ulong bytes)
        {
            if (bytes < 1024UL) return $"{bytes} B";
            if (bytes < 1024UL * 1024UL) return $"{bytes / 1024.0:F1} KB";
            return $"{bytes / (1024.0 * 1024.0):F2} MB";
        }
    }
}
