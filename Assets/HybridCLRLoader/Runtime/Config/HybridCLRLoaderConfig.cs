using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Xml;
using Cysharp.Threading.Tasks;
using Nova.VFS;
using UnityEngine;
using UnityEngine.Networking;

namespace Nova.HybridCLRLoader
{
    /// <summary>
    /// 引导层运行时配置文件数据模型（与 VFS v1.2.0 同构的 XML 配置，存放于 StreamingAssets/Nova/HybridCLR/loader_config.xml）。
    /// 由引导工作台统一维护，运行时由 HybridCLRBootstrapper 自动异步读取，使 Boot 场景无需打开配置参数。
    /// </summary>
    public sealed class HybridCLRLoaderConfig
    {
        public const string DefaultStreamingRelativePath = "Nova/HybridCLR/loader_config.xml";
        public const string RootElementName = "HybridCLRLoaderConfig";

        public string EntrySceneGuid { get; set; } = string.Empty;
        public string HotUpdatePackVfsPath { get; set; } = AssemblyPackFormat.DefaultHotUpdatePackVfsPath;
        public bool InvokeRuntimeInitializeOnLoad { get; set; } = true;

        public VFSSceneReference EntrySceneRef => new VFSSceneReference(EntrySceneGuid);

        public static string DefaultFullPath => Path.Combine(Application.streamingAssetsPath, DefaultStreamingRelativePath);

        public static HybridCLRLoaderConfig CreateDefault() => new HybridCLRLoaderConfig();

        private sealed class Utf8StringWriter : StringWriter
        {
            public Utf8StringWriter(StringBuilder sb) : base(sb) { }
            public override Encoding Encoding => new UTF8Encoding(false);
        }

        /// <summary>
        /// 校验配置合法性（Fail-Loud：任何关键项缺失或非法时立即抛明确异常）。
        /// </summary>
        public void Validate(string sourcePath = null)
        {
            string location = string.IsNullOrEmpty(sourcePath) ? string.Empty : $" ({sourcePath})";

            if (string.IsNullOrWhiteSpace(EntrySceneGuid))
            {
                throw new InvalidDataException(
                    $"[HybridCLRLoader] 引导配置缺失必填项 EntrySceneGuid{location}。请打开菜单 'Nova > HybridCLR 引导工作台' 配置原工程入口场景并保存。");
            }

            if (string.IsNullOrWhiteSpace(HotUpdatePackVfsPath))
            {
                throw new InvalidDataException(
                    $"[HybridCLRLoader] 引导配置非法{location}：HotUpdatePackVfsPath 不能为空。");
            }
        }

        public string ToXml()
        {
            var sb = new StringBuilder(256);
            var settings = new XmlWriterSettings
            {
                Indent = true,
                IndentChars = "  ",
                Encoding = new UTF8Encoding(false),
                OmitXmlDeclaration = false
            };

            using (var sw = new Utf8StringWriter(sb))
            using (var writer = XmlWriter.Create(sw, settings))
            {
                writer.WriteStartDocument();
                writer.WriteStartElement(RootElementName);
                writer.WriteElementString("EntrySceneGuid", EntrySceneGuid?.Trim() ?? string.Empty);
                writer.WriteElementString(
                    "HotUpdatePackVfsPath",
                    string.IsNullOrWhiteSpace(HotUpdatePackVfsPath)
                        ? AssemblyPackFormat.DefaultHotUpdatePackVfsPath
                        : HotUpdatePackVfsPath.Trim());
                writer.WriteElementString("InvokeRuntimeInitializeOnLoad", InvokeRuntimeInitializeOnLoad ? "true" : "false");
                writer.WriteEndElement();
                writer.WriteEndDocument();
            }

            return sb.ToString();
        }

        public static HybridCLRLoaderConfig ParseXml(string xmlText, string sourcePath = null)
        {
            string location = string.IsNullOrEmpty(sourcePath) ? string.Empty : $" ({sourcePath})";
            if (string.IsNullOrWhiteSpace(xmlText))
                throw new InvalidDataException($"[HybridCLRLoader] 引导配置文件内容为空{location}。");

            // 剥离 Windows 记事本可能写入的 UTF-8 BOM
            string cleaned = xmlText.Length > 0 && xmlText[0] == '\uFEFF'
                ? xmlText.Substring(1)
                : xmlText;

            var doc = new XmlDocument();
            try
            {
                doc.LoadXml(cleaned);
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"[HybridCLRLoader] 引导配置 XML 语法错误{location}：{ex.Message}", ex);
            }

            XmlElement root = doc.DocumentElement;
            if (root == null || !string.Equals(root.Name, RootElementName, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"[HybridCLRLoader] 引导配置根节点非法{location}：期望 <{RootElementName}>，实际 <{root?.Name ?? "null"}>。");
            }

            var config = CreateDefault();
            foreach (XmlNode child in root.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element)
                    continue;

                string value = child.InnerText?.Trim() ?? string.Empty;
                switch (child.Name)
                {
                    case "EntrySceneGuid":
                        config.EntrySceneGuid = value;
                        break;
                    case "HotUpdatePackVfsPath":
                        config.HotUpdatePackVfsPath = value;
                        break;
                    case "InvokeRuntimeInitializeOnLoad":
                        if (!bool.TryParse(value, out bool replay))
                        {
                            throw new InvalidDataException(
                                $"[HybridCLRLoader] 引导配置字段 InvokeRuntimeInitializeOnLoad 值非法{location}：'{value}'（应为 true 或 false）。");
                        }
                        config.InvokeRuntimeInitializeOnLoad = replay;
                        break;
                }
            }

            return config;
        }

        /// <summary>
        /// 跨平台异步读取 StreamingAssets/Nova/HybridCLR/loader_config.xml 并执行严格校验。
        /// </summary>
        public static async UniTask<HybridCLRLoaderConfig> LoadFromStreamingAssetsAsync(CancellationToken ct = default)
        {
            string fullPath = DefaultFullPath;
            string xmlText;

#if (UNITY_ANDROID || UNITY_WEBGL) && !UNITY_EDITOR
            string url = fullPath.Contains("://") ? fullPath : "file://" + fullPath;
            using (UnityWebRequest request = UnityWebRequest.Get(url))
            {
                await request.SendWebRequest().ToUniTask(cancellationToken: ct);
                if (request.result != UnityWebRequest.Result.Success)
                {
                    throw new FileNotFoundException(
                        $"[HybridCLRLoader] 无法读取随包引导配置文件：{fullPath} ({request.error})。请在编辑器打开 'Nova > HybridCLR 引导工作台' 配置入口场景并保存。",
                        fullPath);
                }
                xmlText = request.downloadHandler.text;
            }
#else
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException(
                    $"[HybridCLRLoader] 未找到随包引导配置文件：{fullPath}。请在编辑器打开 'Nova > HybridCLR 引导工作台' 配置原工程入口场景并保存。",
                    fullPath);
            }

            await UniTask.CompletedTask;
            ct.ThrowIfCancellationRequested();
            xmlText = File.ReadAllText(fullPath, Encoding.UTF8);
#endif

            HybridCLRLoaderConfig config = ParseXml(xmlText, fullPath);
            config.Validate(fullPath);
            return config;
        }

        public static void SaveToFile(HybridCLRLoaderConfig config, string fullPath = null)
        {
            if (config == null)
                throw new ArgumentNullException(nameof(config));

            string targetPath = string.IsNullOrWhiteSpace(fullPath) ? DefaultFullPath : fullPath;
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath) ?? Application.streamingAssetsPath);
            File.WriteAllText(targetPath, config.ToXml(), new UTF8Encoding(false));
        }
    }
}
