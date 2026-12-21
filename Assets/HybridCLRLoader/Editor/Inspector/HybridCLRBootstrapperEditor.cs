using System.IO;
using UnityEditor;
using UnityEngine;

namespace Nova.HybridCLRLoader.Editor
{
    /// <summary>
    /// HybridCLRBootstrapper 极简检视面板：
    /// 引导参数已统一收敛至 StreamingAssets/Nova/HybridCLR/loader_config.xml，
    /// 打包操作也已统一收敛至独立工作台窗口，本面板仅保留自定义引导 UI 绑定与跳转工作台入口。
    /// </summary>
    [CustomEditor(typeof(HybridCLRBootstrapper))]
    public sealed class HybridCLRBootstrapperEditor : UnityEditor.Editor
    {
        private SerializedProperty customBootViewProp;
        private SerializedProperty autoStartOnAwakeProp;

        private void OnEnable()
        {
            customBootViewProp = serializedObject.FindProperty("customBootView");
            autoStartOnAwakeProp = serializedObject.FindProperty("autoStartOnAwake");
        }

        public override void OnInspectorGUI()
        {
            serializedObject.Update();

            EditorGUILayout.BeginVertical("box");
            EditorGUILayout.LabelField("组件设置", EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(customBootViewProp, new GUIContent("自定义引导 UI (可选)", "留空时自动使用内置零依赖默认视图；自定义 UI 脚本必须位于 AOT 程序集并实现 IBootView 接口。"));
            if (customBootViewProp.objectReferenceValue != null && !(customBootViewProp.objectReferenceValue is IBootView))
            {
                EditorGUILayout.HelpBox("当前绑定的脚本未实现 IBootView 接口，运行时将被忽略并回退到内置默认视图。", MessageType.Warning);
            }
            EditorGUILayout.PropertyField(autoStartOnAwakeProp, new GUIContent("启动时自动运行"));
            EditorGUILayout.EndVertical();

            serializedObject.ApplyModifiedProperties();

            EditorGUILayout.Space(6f);

            string xmlPath = HybridCLRLoaderConfig.DefaultFullPath;
            if (!File.Exists(xmlPath))
            {
                EditorGUILayout.HelpBox(
                    $"尚未生成随包引导配置文件：Assets/StreamingAssets/{HybridCLRLoaderConfig.DefaultStreamingRelativePath}\n请打开「HybridCLR 引导工作台」配置原工程入口场景并保存。",
                    MessageType.Warning);
            }
            else
            {
                EditorGUILayout.HelpBox(
                    $"运行时引导参数统一由 StreamingAssets/{HybridCLRLoaderConfig.DefaultStreamingRelativePath} 管理，日常开发无需打开本引导场景。",
                    MessageType.Info);
            }

            if (GUILayout.Button("打开 HybridCLR 引导工作台", GUILayout.Height(28f)))
            {
                HybridCLRLoaderWindow.Open();
            }
        }
    }
}
