using System;
using System.Collections.Generic;
using UnityEngine;

namespace MockGame.Core
{
    /// <summary>
    /// 用于验证 AOT 值类型泛型（Dictionary / List）与热更跨程序集依赖的基础值类型。
    /// </summary>
    public struct MockValuePayload
    {
        public int Id;
        public float Weight;
        public string Tag;
    }

    /// <summary>
    /// 模拟原工程底层热更核心模块（被 MockGame.Business 依赖，用于验证拓扑加载顺序与特性补偿）。
    /// 注意：完全不引用 Nova.HybridCLRLoader！
    /// </summary>
    public static class MockCoreService
    {
        public const string HotfixBuildTag = "Hotfix-v2.0-NoExeRebuild";

        public static bool BeforeSceneLoadInvoked { get; private set; }
        public static bool AfterSceneLoadInvoked { get; private set; }

        public static string GetPatchBanner() => "这是不重出 exe、仅通过 VFS 差量补丁热更进来的新逻辑！(v2.0)";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void OnBeforeSceneLoad()
        {
            BeforeSceneLoadInvoked = true;
            Debug.Log($"[MockGame.Core] RuntimeInitializeOnLoadMethod(BeforeSceneLoad) 已触发！Tag={HotfixBuildTag}");
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void OnAfterSceneLoad()
        {
            AfterSceneLoadInvoked = true;
            Debug.Log($"[MockGame.Core] RuntimeInitializeOnLoadMethod(AfterSceneLoad) 已触发！Tag={HotfixBuildTag}");
        }

        /// <summary>
        /// 验证热更代码对 AOT 值类型泛型的实例化与操作（验证 AOT 补充元数据生效）。
        /// </summary>
        public static string RunValueTypeGenericCheck()
        {
            var dict = new Dictionary<int, MockValuePayload>
            {
                [1] = new MockValuePayload { Id = 1, Weight = 1.5f, Tag = "Alpha" },
                [2] = new MockValuePayload { Id = 2, Weight = 2.5f, Tag = "Beta" },
                [3] = new MockValuePayload { Id = 3, Weight = 6.0f, Tag = "Gamma" }
            };

            var list = new List<MockValuePayload>(dict.Values);
            float sum = 0f;
            for (int i = 0; i < list.Count; i++)
                sum += list[i].Weight;

            return $"Count={list.Count}, SumWeight={sum:F1}, LastTag={list[list.Count - 1].Tag}";
        }
    }
}
