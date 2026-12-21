using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Nova.HybridCLRLoader
{
    /// <summary>
    /// 补偿执行热更程序集中的 [RuntimeInitializeOnLoadMethod] 静态方法。
    /// Unity 引擎仅在冷启动时扫描 AOT 程序集，后加载的热更 DLL 需要由引导层按阶段补偿触发。
    /// </summary>
    public static class RuntimeInitializeReplay
    {
        private static readonly RuntimeInitializeLoadType[] PreSceneStages =
        {
            RuntimeInitializeLoadType.SubsystemRegistration,
            RuntimeInitializeLoadType.AfterAssembliesLoaded,
            RuntimeInitializeLoadType.BeforeSplashScreen,
            RuntimeInitializeLoadType.BeforeSceneLoad
        };

        private static readonly RuntimeInitializeLoadType[] PostSceneStages =
        {
            RuntimeInitializeLoadType.AfterSceneLoad
        };

        public sealed class CollectedCallbacks
        {
            private readonly Dictionary<RuntimeInitializeLoadType, List<MethodInfo>> stageMap =
                new Dictionary<RuntimeInitializeLoadType, List<MethodInfo>>();

            public int TotalCount { get; private set; }

            internal void Add(RuntimeInitializeLoadType loadType, MethodInfo method)
            {
                if (!stageMap.TryGetValue(loadType, out List<MethodInfo> list))
                {
                    list = new List<MethodInfo>();
                    stageMap[loadType] = list;
                }
                list.Add(method);
                TotalCount++;
            }

            public void InvokePreSceneCallbacks()
            {
                InvokeStages(PreSceneStages);
            }

            public void InvokePostSceneCallbacks()
            {
                InvokeStages(PostSceneStages);
            }

            private void InvokeStages(RuntimeInitializeLoadType[] stages)
            {
                for (int s = 0; s < stages.Length; s++)
                {
                    RuntimeInitializeLoadType stage = stages[s];
                    if (!stageMap.TryGetValue(stage, out List<MethodInfo> methods))
                        continue;

                    for (int i = 0; i < methods.Count; i++)
                    {
                        MethodInfo method = methods[i];
                        try
                        {
                            method.Invoke(null, null);
                        }
                        catch (Exception ex)
                        {
                            Debug.LogException(ex);
                        }
                    }
                }
            }
        }

        public static CollectedCallbacks Collect(IReadOnlyList<Assembly> assemblies)
        {
            var result = new CollectedCallbacks();
            if (assemblies == null || assemblies.Count == 0)
                return result;

            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

            for (int a = 0; a < assemblies.Count; a++)
            {
                Assembly assembly = assemblies[a];
                if (assembly == null)
                    continue;

                Type[] types;
                try
                {
                    types = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    types = ex.Types;
                }

                if (types == null)
                    continue;

                for (int t = 0; t < types.Length; t++)
                {
                    Type type = types[t];
                    if (type == null || type.IsGenericTypeDefinition)
                        continue;

                    MethodInfo[] methods = type.GetMethods(flags);
                    for (int m = 0; m < methods.Length; m++)
                    {
                        MethodInfo method = methods[m];
                        if (method.IsGenericMethodDefinition || method.GetParameters().Length != 0)
                            continue;

                        object[] attrs = method.GetCustomAttributes(typeof(RuntimeInitializeOnLoadMethodAttribute), inherit: false);
                        if (attrs == null || attrs.Length == 0)
                            continue;

                        for (int k = 0; k < attrs.Length; k++)
                        {
                            if (attrs[k] is RuntimeInitializeOnLoadMethodAttribute attr)
                                result.Add(attr.loadType, method);
                        }
                    }
                }
            }

            return result;
        }
    }
}
