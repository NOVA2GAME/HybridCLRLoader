using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using dnlib.DotNet;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditorInternal;
using UnityEngine;

namespace Nova.HybridCLRLoader.Editor
{
    public sealed class ExternMethodFinding
    {
        public string AssemblyName { get; set; }
        public string TypeFullName { get; set; }
        public string MethodName { get; set; }
        public string ModuleName { get; set; }
    }

    public sealed class ReverseDependencyFinding
    {
        public string AotAssemblyName { get; set; }
        public string ReferencedHotUpdateAssemblyName { get; set; }
    }

    public sealed class SceneHotfixScriptFinding
    {
        public string ScenePath { get; set; }
        public string ScriptPath { get; set; }
        public string HotUpdateAssemblyName { get; set; }
    }

    public sealed class ProjectAssemblyInfo
    {
        public string AssemblyName { get; set; }
        public string AsmdefAssetPath { get; set; }
        public AssemblyDefinitionAsset AsmdefAsset { get; set; }
        public bool IsPredefinedAssemblyCSharp { get; set; }
        public bool IsEditorOnly { get; set; }
        public bool IsLockedAot { get; set; }
        public string LockReason { get; set; }
        public List<string> References { get; set; } = new List<string>();
    }

    /// <summary>
    /// HybridCLR 静态分析引擎：
    /// 1. 基于 dnlib 对热更 DLL 进行精确拓扑排序；
    /// 2. 扫描热更 DLL 中 HybridCLR 9.0+/10.0 禁止的 extern / [DllImport]；
    /// 3. 解析 AOTGenericReferences.cs 中的 PatchedAOTAssemblyList；
    /// 4. 扫描工程 .asmdef 与 Assembly-CSharp、锁定核心 AOT 库、检测 AOT→Hotfix 反向依赖；
    /// 5. 检测热更源码陈旧度与首包场景误挂热更脚本。
    /// </summary>
    public static class AssemblyDependencyAnalyzer
    {
        private static readonly HashSet<string> BuiltInLockedAotAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Nova.HybridCLRLoader",
            "Nova.VirtualFileSystem",
            "HybridCLR.Runtime",
            "UniTask",
            "UniTask.Linq",
            "UniTask.Addressables",
            "UniTask.DOTween",
            "UniTask.TextMeshPro"
        };

        private static readonly Regex AotListBlockRegex = new Regex(
            @"PatchedAOTAssemblyList\s*=\s*new\s+List<string>\s*\{(?<body>[\s\S]*?)\}",
            RegexOptions.Compiled);

        private static readonly Regex QuotedStringRegex = new Regex(
            "\"([^\"]+)\"",
            RegexOptions.Compiled);

        [Serializable]
        private sealed class AsmdefJsonModel
        {
            public string name;
            public string[] references;
            public string[] includePlatforms;
        }

        /// <summary>
        /// 按 AssemblyRef 依赖进行拓扑排序（被依赖的程序集排在前面，确保 Assembly.Load 顺序正确）。
        /// </summary>
        public static List<string> SortHotUpdateAssemblies(string dllDirectory, IReadOnlyList<string> assemblyNames)
        {
            if (assemblyNames == null || assemblyNames.Count <= 1)
                return assemblyNames != null ? new List<string>(assemblyNames) : new List<string>();

            var dependencyMap = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < assemblyNames.Count; i++)
            {
                string asmName = NormalizeAssemblyName(assemblyNames[i]);
                if (string.IsNullOrEmpty(asmName))
                    continue;

                string dllPath = string.IsNullOrEmpty(dllDirectory) ? null : Path.Combine(dllDirectory, asmName + ".dll");
                if (string.IsNullOrEmpty(dllPath) || !File.Exists(dllPath))
                    continue;

                try
                {
                    using (ModuleDefMD module = ModuleDefMD.Load(dllPath))
                    {
                        var refs = new List<string>();
                        foreach (AssemblyRef asmRef in module.GetAssemblyRefs())
                            refs.Add(asmRef.Name.String);
                        dependencyMap[asmName] = refs;
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[HybridCLRLoader] 解析程序集引用失败（将按原始顺序处理）：{dllPath} -> {ex.Message}");
                }
            }

            return SortAssembliesByReferenceGraph(assemblyNames, dependencyMap);
        }

        /// <summary>
        /// 纯内存依赖图拓扑排序（Kahn 算法，保持原始顺序稳定；可供工作台静态预览与单元测试直接调用）。
        /// </summary>
        public static List<string> SortAssembliesByReferenceGraph(
            IReadOnlyList<string> assemblyNames,
            IReadOnlyDictionary<string, IReadOnlyList<string>> referencesByAssembly)
        {
            if (assemblyNames == null || assemblyNames.Count == 0)
                return new List<string>();

            var uniqueNames = new List<string>();
            var nameSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var canonicalMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < assemblyNames.Count; i++)
            {
                string name = NormalizeAssemblyName(assemblyNames[i]);
                if (string.IsNullOrEmpty(name))
                    continue;
                if (nameSet.Add(name))
                {
                    uniqueNames.Add(name);
                    canonicalMap[name] = name;
                }
            }

            if (uniqueNames.Count <= 1)
                return uniqueNames;

            var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var originalOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < uniqueNames.Count; i++)
            {
                string name = uniqueNames[i];
                inDegree[name] = 0;
                dependents[name] = new List<string>();
                originalOrder[name] = i;
            }

            if (referencesByAssembly != null)
            {
                for (int i = 0; i < uniqueNames.Count; i++)
                {
                    string asmName = uniqueNames[i];
                    if (!referencesByAssembly.TryGetValue(asmName, out IReadOnlyList<string> refs) || refs == null)
                        continue;

                    var addedRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int r = 0; r < refs.Count; r++)
                    {
                        string refName = NormalizeAssemblyName(refs[r]);
                        if (string.IsNullOrEmpty(refName) || string.Equals(refName, asmName, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!canonicalMap.TryGetValue(refName, out string depCanonical))
                            continue;
                        if (!addedRefs.Add(depCanonical))
                            continue;

                        dependents[depCanonical].Add(asmName);
                        inDegree[asmName]++;
                    }
                }
            }

            var ready = uniqueNames.Where(n => inDegree[n] == 0).OrderBy(n => originalOrder[n]).ToList();
            var sorted = new List<string>(uniqueNames.Count);

            while (ready.Count > 0)
            {
                string current = ready[0];
                ready.RemoveAt(0);
                sorted.Add(current);

                foreach (string next in dependents[current])
                {
                    inDegree[next]--;
                    if (inDegree[next] == 0)
                    {
                        ready.Add(next);
                        ready.Sort((a, b) => originalOrder[a].CompareTo(originalOrder[b]));
                    }
                }
            }

            if (sorted.Count < uniqueNames.Count)
            {
                var remaining = uniqueNames.Where(n => !sorted.Contains(n)).ToList();
                Debug.LogWarning($"[HybridCLRLoader] 检测到热更程序集存在循环引用：{string.Join(", ", remaining)}，已附加在末尾。");
                sorted.AddRange(remaining);
            }

            return sorted;
        }

        /// <summary>
        /// 扫描热更程序集中是否定义了 extern / [DllImport] 方法（HybridCLR 9.0+ 已禁止）。
        /// </summary>
        public static List<ExternMethodFinding> ScanExternMethods(string dllDirectory, IReadOnlyList<string> assemblyNames)
        {
            var findings = new List<ExternMethodFinding>();
            if (assemblyNames == null || string.IsNullOrEmpty(dllDirectory))
                return findings;

            for (int i = 0; i < assemblyNames.Count; i++)
            {
                string asmName = NormalizeAssemblyName(assemblyNames[i]);
                if (string.IsNullOrEmpty(asmName))
                    continue;

                string dllPath = Path.Combine(dllDirectory, asmName + ".dll");
                if (!File.Exists(dllPath))
                    continue;

                try
                {
                    using (ModuleDefMD module = ModuleDefMD.Load(dllPath))
                    {
                        foreach (TypeDef type in module.GetTypes())
                        {
                            foreach (MethodDef method in type.Methods)
                            {
                                if (method.IsPinvokeImpl || method.HasImplMap)
                                {
                                    findings.Add(new ExternMethodFinding
                                    {
                                        AssemblyName = asmName,
                                        TypeFullName = type.FullName,
                                        MethodName = method.Name.String,
                                        ModuleName = method.ImplMap?.Module?.Name.String ?? string.Empty
                                    });
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[HybridCLRLoader] 扫描 extern 方法失败：{dllPath} -> {ex.Message}");
                }
            }

            return findings;
        }

        /// <summary>
        /// 从 HybridCLR 生成的 AOTGenericReferences.cs 解析 PatchedAOTAssemblyList（返回带 .dll 后缀的文件名）。
        /// </summary>
        public static List<string> ParsePatchedAotAssemblyList(string aotGenericRefCsPath)
        {
            if (string.IsNullOrEmpty(aotGenericRefCsPath) || !File.Exists(aotGenericRefCsPath))
                return new List<string>();
            return ParsePatchedAotAssemblyListFromText(File.ReadAllText(aotGenericRefCsPath));
        }

        public static List<string> ParsePatchedAotAssemblyListFromText(string sourceText)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(sourceText))
                return result;

            Match blockMatch = AotListBlockRegex.Match(sourceText);
            if (!blockMatch.Success)
                return result;

            string body = blockMatch.Groups["body"].Value;
            MatchCollection matches = QuotedStringRegex.Matches(body);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < matches.Count; i++)
            {
                string dllFile = matches[i].Groups[1].Value.Trim();
                if (string.IsNullOrEmpty(dllFile))
                    continue;
                if (!dllFile.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    dllFile += ".dll";
                if (seen.Add(dllFile))
                    result.Add(dllFile);
            }

            return result;
        }

        /// <summary>
        /// 扫描 Assets/ 下的全部 .asmdef（以及存在散落脚本时的 Assembly-CSharp），标记锁定 AOT 层与引用关系。
        /// </summary>
        public static List<ProjectAssemblyInfo> ScanProjectAssemblies()
        {
            var result = new List<ProjectAssemblyInfo>();
            var guidToName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var parsedModels = new List<(string path, string guid, AssemblyDefinitionAsset asset, AsmdefJsonModel model)>();

            string[] guids = AssetDatabase.FindAssets("t:AssemblyDefinitionAsset", new[] { "Assets" });
            for (int i = 0; i < guids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                if (string.IsNullOrEmpty(path))
                    continue;

                var asset = AssetDatabase.LoadAssetAtPath<AssemblyDefinitionAsset>(path);
                if (asset == null || string.IsNullOrWhiteSpace(asset.text))
                    continue;

                AsmdefJsonModel model = JsonUtility.FromJson<AsmdefJsonModel>(asset.text);
                if (model == null || string.IsNullOrWhiteSpace(model.name))
                    continue;

                guidToName[guids[i]] = model.name.Trim();
                parsedModels.Add((path, guids[i], asset, model));
            }

            // 预解析 Packages 中的 asmdef GUID，确保 GUID 引用能正确还原为程序集名
            string[] pkgGuids = AssetDatabase.FindAssets("t:AssemblyDefinitionAsset", new[] { "Packages" });
            for (int i = 0; i < pkgGuids.Length; i++)
            {
                if (guidToName.ContainsKey(pkgGuids[i]))
                    continue;
                string pkgPath = AssetDatabase.GUIDToAssetPath(pkgGuids[i]);
                var pkgAsset = AssetDatabase.LoadAssetAtPath<AssemblyDefinitionAsset>(pkgPath);
                if (pkgAsset == null || string.IsNullOrWhiteSpace(pkgAsset.text))
                    continue;
                AsmdefJsonModel pkgModel = JsonUtility.FromJson<AsmdefJsonModel>(pkgAsset.text);
                if (pkgModel != null && !string.IsNullOrWhiteSpace(pkgModel.name))
                    guidToName[pkgGuids[i]] = pkgModel.name.Trim();
            }

            for (int i = 0; i < parsedModels.Count; i++)
            {
                var item = parsedModels[i];
                string asmName = item.model.name.Trim();
                bool isEditorOnly = item.model.includePlatforms != null &&
                                    item.model.includePlatforms.Length == 1 &&
                                    string.Equals(item.model.includePlatforms[0], "Editor", StringComparison.OrdinalIgnoreCase);

                bool isCoreLocked = BuiltInLockedAotAssemblies.Contains(asmName) ||
                                    asmName.StartsWith("Nova.HybridCLRLoader", StringComparison.OrdinalIgnoreCase) ||
                                    asmName.StartsWith("Nova.VirtualFileSystem", StringComparison.OrdinalIgnoreCase);

                var resolvedRefs = new List<string>();
                if (item.model.references != null)
                {
                    for (int r = 0; r < item.model.references.Length; r++)
                    {
                        string rawRef = item.model.references[r]?.Trim();
                        if (string.IsNullOrEmpty(rawRef))
                            continue;

                        if (rawRef.StartsWith("GUID:", StringComparison.OrdinalIgnoreCase))
                        {
                            string refGuid = rawRef.Substring(5).Trim();
                            if (guidToName.TryGetValue(refGuid, out string resolved))
                                resolvedRefs.Add(resolved);
                        }
                        else
                        {
                            resolvedRefs.Add(rawRef);
                        }
                    }
                }

                result.Add(new ProjectAssemblyInfo
                {
                    AssemblyName = asmName,
                    AsmdefAssetPath = item.path,
                    AsmdefAsset = item.asset,
                    IsPredefinedAssemblyCSharp = false,
                    IsEditorOnly = isEditorOnly,
                    IsLockedAot = isEditorOnly || isCoreLocked,
                    LockReason = isEditorOnly ? "Editor 专用程序集" : isCoreLocked ? "核心 AOT 生态层（禁止热更）" : string.Empty,
                    References = resolvedRefs
                });
            }

            // 检测工程内是否存在默认 Assembly-CSharp 程序集
            Assembly[] playerAssemblies = CompilationPipeline.GetAssemblies(AssembliesType.PlayerWithoutTestAssemblies);
            Assembly defaultAsmCSharp = playerAssemblies.FirstOrDefault(
                a => string.Equals(a.name, "Assembly-CSharp", StringComparison.Ordinal));
            if (defaultAsmCSharp != null && defaultAsmCSharp.sourceFiles != null && defaultAsmCSharp.sourceFiles.Length > 0)
            {
                var refs = defaultAsmCSharp.assemblyReferences != null
                    ? defaultAsmCSharp.assemblyReferences.Select(r => r.name).ToList()
                    : new List<string>();
                result.Add(new ProjectAssemblyInfo
                {
                    AssemblyName = "Assembly-CSharp",
                    AsmdefAssetPath = "(Unity 默认程序集)",
                    AsmdefAsset = null,
                    IsPredefinedAssemblyCSharp = true,
                    IsEditorOnly = false,
                    IsLockedAot = false,
                    LockReason = string.Empty,
                    References = refs
                });
            }

            result.Sort((a, b) =>
            {
                int cmp = a.IsLockedAot.CompareTo(b.IsLockedAot);
                if (cmp != 0) return cmp;
                return string.Compare(a.AssemblyName, b.AssemblyName, StringComparison.OrdinalIgnoreCase);
            });

            return result;
        }

        /// <summary>
        /// 静态检测：是否存在任意 AOT 运行时程序集反向引用了被选中的热更程序集（HybridCLR 绝对禁止）。
        /// </summary>
        public static List<ReverseDependencyFinding> DetectAotToHotfixReverseDependencies(
            IReadOnlyList<ProjectAssemblyInfo> allAssemblies,
            IReadOnlyCollection<string> hotUpdateAssemblyNames)
        {
            var findings = new List<ReverseDependencyFinding>();
            if (allAssemblies == null || hotUpdateAssemblyNames == null || hotUpdateAssemblyNames.Count == 0)
                return findings;

            var hotSet = new HashSet<string>(hotUpdateAssemblyNames.Select(NormalizeAssemblyName), StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < allAssemblies.Count; i++)
            {
                ProjectAssemblyInfo info = allAssemblies[i];
                if (info.IsEditorOnly || hotSet.Contains(info.AssemblyName))
                    continue;

                for (int r = 0; r < info.References.Count; r++)
                {
                    string refName = NormalizeAssemblyName(info.References[r]);
                    if (hotSet.Contains(refName))
                    {
                        findings.Add(new ReverseDependencyFinding
                        {
                            AotAssemblyName = info.AssemblyName,
                            ReferencedHotUpdateAssemblyName = refName
                        });
                    }
                }
            }

            return findings;
        }

        /// <summary>
        /// 计算当前所有已配置热更程序集的 C# 源文件最新修改时间（UTC），用于提示热更代码包是否已过期。
        /// </summary>
        public static DateTime? GetLatestHotfixSourceWriteTimeUtc(IReadOnlyCollection<string> hotUpdateAssemblyNames)
        {
            if (hotUpdateAssemblyNames == null || hotUpdateAssemblyNames.Count == 0)
                return null;

            var hotSet = new HashSet<string>(hotUpdateAssemblyNames.Select(NormalizeAssemblyName), StringComparer.OrdinalIgnoreCase);
            Assembly[] playerAssemblies = CompilationPipeline.GetAssemblies(AssembliesType.PlayerWithoutTestAssemblies);
            DateTime? latest = null;

            for (int i = 0; i < playerAssemblies.Length; i++)
            {
                Assembly asm = playerAssemblies[i];
                if (!hotSet.Contains(asm.name) || asm.sourceFiles == null)
                    continue;

                for (int f = 0; f < asm.sourceFiles.Length; f++)
                {
                    string fullPath = HybridCLRPackBuilder.ToProjectFullPath(asm.sourceFiles[f]);
                    if (!File.Exists(fullPath))
                        continue;

                    DateTime writeUtc = File.GetLastWriteTimeUtc(fullPath);
                    if (!latest.HasValue || writeUtc > latest.Value)
                        latest = writeUtc;
                }
            }

            return latest;
        }

        /// <summary>
        /// 审计当前 EditorBuildSettings 中所有已启用的随包场景，拦截误挂热更程序集脚本的问题。
        /// </summary>
        public static List<SceneHotfixScriptFinding> ScanBuildScenesForHotfixScripts(IReadOnlyCollection<string> hotUpdateAssemblyNames)
        {
            var findings = new List<SceneHotfixScriptFinding>();
            if (hotUpdateAssemblyNames == null || hotUpdateAssemblyNames.Count == 0)
                return findings;

            var hotSet = new HashSet<string>(hotUpdateAssemblyNames.Select(NormalizeAssemblyName), StringComparer.OrdinalIgnoreCase);
            EditorBuildSettingsScene[] scenes = EditorBuildSettings.scenes;
            for (int i = 0; i < scenes.Length; i++)
            {
                if (!scenes[i].enabled || string.IsNullOrEmpty(scenes[i].path))
                    continue;

                string scenePath = scenes[i].path;
                string[] deps = AssetDatabase.GetDependencies(scenePath, recursive: true);
                for (int d = 0; d < deps.Length; d++)
                {
                    string dep = deps[d];
                    if (!dep.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string asmDllName = CompilationPipeline.GetAssemblyNameFromScriptPath(dep);
                    if (string.IsNullOrEmpty(asmDllName))
                        continue;

                    string asmName = NormalizeAssemblyName(asmDllName);
                    if (hotSet.Contains(asmName))
                    {
                        findings.Add(new SceneHotfixScriptFinding
                        {
                            ScenePath = scenePath,
                            ScriptPath = dep,
                            HotUpdateAssemblyName = asmName
                        });
                    }
                }
            }

            return findings;
        }

        public static string NormalizeAssemblyName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return string.Empty;
            string trimmed = name.Trim();
            return trimmed.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? trimmed.Substring(0, trimmed.Length - 4)
                : trimmed;
        }
    }
}
