using UnityEngine;

namespace MockGame.Business
{
    /// <summary>
    /// 挂载在 VFS 管理的 Prefab 上的热更 MonoBehaviour：
    /// 专门用于在真机 IL2CPP 下验证 vfs_monoscripts 预加载时机是否会影响热更 Prefab 脚本绑定与字段反序列化。
    /// </summary>
    public sealed class MockHotfixPrefabBehaviour : MonoBehaviour
    {
        public string prefabLabel = "DefaultPrefabLabel";
        public int magicNumber = 42;

        public bool AwakeExecuted { get; private set; }
        public bool StartExecuted { get; private set; }

        private void Awake()
        {
            AwakeExecuted = true;
            Debug.Log($"[MockGame.Business] MockHotfixPrefabBehaviour.Awake 触发！label='{prefabLabel}', magic={magicNumber}");
        }

        private void Start()
        {
            StartExecuted = true;
            Debug.Log($"[MockGame.Business] MockHotfixPrefabBehaviour.Start 触发！label='{prefabLabel}', magic={magicNumber}");
        }
    }
}
