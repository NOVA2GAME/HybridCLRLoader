# Changelog

All notable changes to this package will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.0] - 2026-12-21

### Added
- **零侵入热更引导核心（`HybridCLRBootstrapper`）**：
  - 自动读取随包配置 `StreamingAssets/Nova/HybridCLR/loader_config.xml`（全平台异步读取、UTF-8 去 BOM、Fail-Loud 校验）；
  - 对接 `Nova.VirtualFileSystem v1.2.0` 无参启动入口（`VirtualFileSystem.InitAsync`），引导层零 VFS 参数配置；
  - 无人值守加载随包 AOT 补充元数据（`StreamingAssets/Nova/HybridCLR/aot_metadata.bin`），并内置运行期 `Development / Release` 模式一致性硬校验；
  - 按固定 VFS 相对路径约定（默认 `Default/Hotfix/hotfix_code`）加载单文件热更程序集容器，防止文件重建导致 GUID 漂移；
  - 自动补偿触发热更程序集中的 `[RuntimeInitializeOnLoadMethod]`（覆盖 `BeforeSceneLoad` 与 `AfterSceneLoad` 阶段），并通过 `VFSSceneReference` 弱引用拉起原工程入口场景后自动销毁退场；
  - 支持失败重试幂等、重复组件实例防护、生命周期事件及 `IBootView` 扩展接口（内置零资源依赖的 `DefaultBootView`）。
- **统一二进制单文件程序集容器（`AssemblyPackFormat` / `HCLK v1`）**：
  - 零第三方依赖（.NET 原生 `BinaryReader` + `DeflateStream` + `SHA256`），AOT 元数据与热更代码包共用同一格式；
  - 支持 `ReadHeaderOnly` 零解压秒读清单头、`VerifyAllEntries` 全量完整性校验与 8 种结构化错误码 `AssemblyPackException`。
- **3 页签防呆工程工作台（`Nova > HybridCLR 引导工作台`）**：
  - **配置与打包**：可视化编辑保存 `loader_config.xml`（复用 VFS 原生场景弱引用选择器）、一键打包 AOT 元数据与热更单文件、实时高亮 AOT 模式错配与热更源码陈旧度告警；构建模式直接跟随 Unity 原生 `EditorUserBuildSettings.development`；
  - **程序集管理**：自动扫描工程 `.asmdef` 与 `Assembly-CSharp`，自动锁定核心 AOT/Editor 程序集防误选，勾选实时双向同步 `HybridCLRSettings`，静态拦截 AOT → Hotfix 反向依赖，实时预览拓扑加载顺序；
  - **容器检视与体检**：可视化检视 `hotfix_code.bin` / `aot_metadata.bin` 内部清单与压缩率、一键 SHA256 自检，以及涵盖环境、XML 配置、反向依赖、`extern/DllImport` 扫描、模式一致性、源码陈旧度与首包启用场景热更脚本误挂的全量体检。
