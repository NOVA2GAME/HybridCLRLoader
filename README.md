<div align="center">

# Nova HybridCLR Loader

![Unity](https://img.shields.io/badge/Unity-2022.3%20LTS-000000?style=flat-square&logo=unity&logoColor=white)
![HybridCLR](https://img.shields.io/badge/HybridCLR-v10.0.0-0EA5E9?style=flat-square)
![VFS](https://img.shields.io/badge/Nova%20VFS-v1.2.0%2B-2563EB?style=flat-square)
![UPM](https://img.shields.io/badge/UPM-v1.0.0-16A34A?style=flat-square)
![Platform](https://img.shields.io/badge/Platform-Windows%20PC-7C3AED?style=flat-square)
![License](https://img.shields.io/badge/License-MIT-F59E0B?style=flat-square)

**面向 Unity 2022.3 + HybridCLR 10.0 + Nova VirtualFileSystem 的零侵入热更新引导层**
<br />
装上即热更，拆掉即普通工程；AOT 补充元数据随包单文件无人值守加载，热更程序集打包为单文件由 VFS 统一管理，内置 3 页签防呆工程工作台。

<p>
  <a href="#核心特性">核心特性</a> ·
  <a href="#整体启动流程">启动流程</a> ·
  <a href="#环境与前置依赖">环境依赖</a> ·
  <a href="#安装方式upm-via-git">UPM 安装</a> ·
  <a href="#快速开始四步接入">快速开始</a> ·
  <a href="#引导工作台说明">引导工作台</a> ·
  <a href="#单文件容器与目录约定">容器与目录</a> ·
  <a href="#扩展自定义引导-ui">自定义 UI</a> ·
  <a href="#已知边界与注意事项">注意事项</a>
</p>

</div>

---

## 核心特性

- **零侵入、可插拔架构**：原工程代码无需引用 `Nova.HybridCLRLoader`，也无需为了热更改造启动入口。安装本包并在 `Build Settings` 中仅启用极简引导场景即可实现全工程热更新；移除本包、将原场景加回 `Build Settings` 即恢复为普通 Unity 工程构建。
- **与 `Nova.VirtualFileSystem v1.2.0+` 无缝解耦**：引导层不管理程序版本号、不承载任何 VFS 启动参数，启动时直接调用 VFS 无参入口 `VirtualFileSystem.InitAsync(...)`（VFS 自身通过 `StreamingAssets/Nova/vfs_config.xml` 独立控制离线/远程模式与版本回退），原工程入口重复调用 `InitAsync()` 自动安全忽略。
- **双单文件二进制容器（`HCLK v1`）**：
  - **AOT 补充元数据**：随底包固定生成至 `StreamingAssets/Nova/HybridCLR/aot_metadata.bin`，无人值守加载，自动包含 `AOTGenericReferences` 与常用核心基础库；
  - **热更程序集包**：全部热更 DLL（按依赖拓扑排序）+ 可选 PDB + 清单头压缩打包为单一 `.bin` 文件（Unity 识别为 `DefaultAsset` 绝不参与编译，VFS 自动识别为 `RawFile`），按固定 VFS 相对路径（默认 `Default/Hotfix/hotfix_code`）原子热更与秒级回退，杜绝误删重建导致 GUID 漂移。
- **3 页签防呆工程工作台（`Nova > HybridCLR 引导工作台`）**：
  - **配置与打包**：读写 `StreamingAssets/Nova/HybridCLR/loader_config.xml`（复用 VFS 原生 `VFSSceneReference` 弱引用选择器）、一键打包 AOT 与热更单文件、打包模式直接遵循 Unity 原生 `EditorUserBuildSettings.development`，实时高亮模式错配与热更源码陈旧度告警；
  - **程序集管理**：扫描工程全部 `.asmdef` 与 `Assembly-CSharp`，自动锁定保护核心 AOT/Editor 程序集，勾选结果双向同步 `HybridCLRSettings`，静态拦截 **AOT → Hotfix 反向依赖**，实时预览拓扑加载顺序；
  - **容器检视与体检**：支持 `ReadHeaderOnly` 零解压秒读 `.bin` 清单与压缩率、一键解压校验全部条目 SHA256，以及覆盖 IL2CPP、XML 配置、`extern/DllImport`（HybridCLR 9.0+/10.0 禁用）、反向依赖、模式一致性与首包启用场景误挂热更脚本的全量构建前体检。
- **运行时硬防呆与特性补偿**：
  - 加载 AOT 元数据前强制比对容器 `developmentBuild` 与当前运行包 `Debug.isDebugBuild`，模式错配直接抛出清晰错误，杜绝 `UniTask` 等带 `#if DEBUG` 字段结构体布局错位导致的原生崩溃；
  - 自动补偿触发热更程序集中的 `[RuntimeInitializeOnLoadMethod]`（覆盖 `BeforeSceneLoad` 与 `AfterSceneLoad`）；
  - 失败重试幂等、重复引导组件防护、Editor 下自动跳过 `Assembly.Load` 避免双份 `Type`。

---

## 整体启动流程

```mermaid
flowchart TD
    Start["App 启动（Build Settings 仅启用 Boot.unity）"] --> Comp["HybridCLRBootstrapper"]
    Comp --> Cfg["1. 异步读取并校验\nStreamingAssets/Nova/HybridCLR/loader_config.xml"]
    Cfg --> Vfs["2. 无参启动 VFS\nVirtualFileSystem.InitAsync(WeakOnline UI 回调)"]
    Vfs --> Aot["3. 无人值守加载随包 AOT 元数据\nStreamingAssets/Nova/HybridCLR/aot_metadata.bin\n(含 Development/Release 硬校验)"]
    Aot --> Hot["4. 按固定 VFS 路径加载热更单文件\nDefault/Hotfix/hotfix_code -> 校验 SHA256 -> 按拓扑顺序 Assembly.Load"]
    Hot --> Replay["5. 补偿执行热更程序集\n[RuntimeInitializeOnLoadMethod] (PreScene)"]
    Replay --> Scene["6. 通过 VFSSceneReference 弱引用拉起原工程入口场景\nLoadSceneAsync(Single) -> 补调 AfterSceneLoad -> 销毁引导组件"]
    Scene --> Biz["原工程框架接管\n(再次调用 VirtualFileSystem.InitAsync 自动安全忽略)"]
```

> **Editor 下运行说明**：在 Unity Editor 中运行 `Boot.unity` 时，引导层会自动跳过步骤 3 与步骤 4 的 `Assembly.Load`（因为 Editor 已将全部程序集载入 `AppDomain`），直接拉起入口场景，保障日常开发零等待。

---

## 环境与前置依赖

| 依赖项 | 最低 / 验证版本 | 说明 |
| --- | --- | --- |
| **Unity** | `2022.3 LTS`（验证基准：`2022.3.53f1c1`） | Scripting Backend 需为 `IL2CPP` |
| **HybridCLR** | `com.code-philosophy.hybridclr` `v10.0.0+` | 需先在 `HybridCLR > Installer` 完成安装初始化 |
| **Nova VirtualFileSystem** | `cn.nova2.vfs` `v1.2.0+` | 依赖其无参启动与重复 `InitAsync` 忽略机制 |
| **UniTask** | `com.cysharp.unitask` | VFS 与引导层共用异步基础库（程序集名 `UniTask`） |
| **当前验证平台** | **Windows PC**（已预留 Android / WebGL 异步 `StreamingAssets` 读取分支） | 其他平台随 VFS 适配按需扩展 |

---

## 安装方式（UPM via Git）

本仓库以完整开发工程为根目录，纯净插件包位于子目录 `Assets/HybridCLRLoader`，通过 UPM `?path=` 参数按包安装，**不会**将测试沙盒（`Assets/HybridCLRLoaderLab`）引入业务工程。

### 前置依赖安装

请先在目标工程中安装 `UniTask`、`HybridCLR (v10.0.0+)` 与 `Nova VirtualFileSystem (v1.2.0+)`：

| 依赖包 | Git URL |
| --- | --- |
| **UniTask** | `https://github.com/Cysharp/UniTask.git?path=src/UniTask/Assets/Plugins/UniTask` |
| **HybridCLR** | `https://github.com/focus-creative-games/hybridclr_unity.git#v10.0.0` |
| **Nova VFS** | `https://github.com/NOVA2GAME/VirtualFileSystem.git?path=/Assets/VirtualFileSystem#v1.2.0` |

### 方式一：Unity Package Manager 界面安装
1. 打开 `Window > Package Manager` → 左上角 `+` → `Add package from git URL...`。
2. 输入仓库地址（GitHub 与 Gitee 镜像任选其一，可追加 `#v1.0.0` 锁定版本）：

```text
# GitHub
https://github.com/NOVA2GAME/HybridCLRLoader.git?path=/Assets/HybridCLRLoader#v1.0.0

# Gitee 镜像（国内推荐）
https://gitee.com/NOVA2GAME/HybridCLRLoader.git?path=/Assets/HybridCLRLoader#v1.0.0
```

### 方式二：编辑 `Packages/manifest.json`

```json
{
  "dependencies": {
    "com.cysharp.unitask": "https://github.com/Cysharp/UniTask.git?path=src/UniTask/Assets/Plugins/UniTask",
    "com.code-philosophy.hybridclr": "https://github.com/focus-creative-games/hybridclr_unity.git#v10.0.0",
    "cn.nova2.vfs": "https://github.com/NOVA2GAME/VirtualFileSystem.git?path=/Assets/VirtualFileSystem#v1.2.0",
    "cn.nova2.hybridclr-loader": "https://github.com/NOVA2GAME/HybridCLRLoader.git?path=/Assets/HybridCLRLoader#v1.0.0"
  }
}
```

### 程序集与命名空间
- 运行时程序集：`Nova.HybridCLRLoader`（命名空间 `Nova.HybridCLRLoader`，属 AOT 层，**禁止**加入热更列表）。
- 编辑器程序集：`Nova.HybridCLRLoader.Editor`（命名空间 `Nova.HybridCLRLoader.Editor`）。
- 原工程业务脚本**无需**引用上述任何程序集。

---

## 快速开始：四步接入

### 1. 创建极简引导场景
在工程内新建一个空场景（例如 `Boot.unity`），新建一个空物体并挂载组件 **`HybridCLRBootstrapper`**（无需在场景里手填业务参数，保存关闭后日常开发无需再打开该场景）。

### 2. 配置入口场景与热更程序集
打开顶部菜单 **`Nova > HybridCLR 引导工作台`**：
1. 在 **「配置与打包」** 页签：
   - 为 **「原工程入口场景（必填）」** 拖入或从 VFS 目录树挑选你的主工程入口场景（需先将入口场景加入 VFS）；
   - 点击 **「保存引导配置 (写入 XML)」**，自动生成 `Assets/StreamingAssets/Nova/HybridCLR/loader_config.xml`。
2. 切到 **「程序集管理」** 页签：
   - 勾选需要热更的业务 `.asmdef`（或 `Assembly-CSharp`），结果自动双向同步到 `HybridCLRSettings`，并实时校验是否存在 AOT → 热更反向依赖。

### 3. 打包程序集资产并纳入 VFS
回到 **「配置与打包」** 页签：
1. 点击 **「1. GenerateAll + 打包 AOT 元数据」**：自动生成随包单文件 `Assets/StreamingAssets/Nova/HybridCLR/aot_metadata.bin`（无需加入 VFS）；
2. 点击 **「2. 编译并打包热更程序集单文件」**：生成单文件 `hotfix_code.bin`（默认 `Assets/HotfixCode/hotfix_code.bin`）；
3. 打开 **`VFS > 虚拟文件系统`**，将生成的 `hotfix_code.bin` 放入虚拟路径 **`Default/Hotfix/hotfix_code`**（`DefaultAsset` 自动锁定为 `RawFile`）；
4. 打开 **`VFS > 构建与分析`** 完成资源构建与随包/远端部署（并确认已在 VFS「启动配置」保存 `StreamingAssets/Nova/vfs_config.xml`）。

### 4. 按需构建或纯热更发布
- **首次出底包 / AOT 变更**：在 Unity 原生 `File > Build Settings` 中**仅勾选 `Boot.unity`**，正常执行 Build 即可（打包前可在工作台「容器检视与体检」页签一键自检）。
- **日常纯代码热更（不重出 `.exe`）**：修改热更业务代码 → 工作台点击 **「2. 编译并打包热更程序集单文件」** → 使用 VFS 构建新资源版本并发布差量补丁即可，老底包重启自动生效；需要回退时修改 VFS `version.txt` 即可秒级回退代码与资源。
- **移除引导层恢复普通工程**：移除本 UPM 包，将原工程全部场景重新勾回 `Build Settings` 即可零报错恢复普通构建。

---

## 引导工作台说明

打开菜单 **`Nova > HybridCLR 引导工作台`**，包含 3 个功能页签：

1. **配置与打包**
   - 顶部状态条实时展示当前平台、Scripting Backend（非 IL2CPP 时提供一键切换）、Unity 原生 `Build Settings` 的 `Development / Release` 状态、HybridCLR 安装状态与热更程序集数量。
   - 直接可视化编辑并保存 `Assets/StreamingAssets/Nova/HybridCLR/loader_config.xml`。
   - 实时监测 `aot_metadata.bin` 是否与当前 `Build Settings` 平台/模式一致，以及热更 C# 源码是否晚于 `hotfix_code.bin`（陈旧度黄色告警）。
2. **程序集管理**
   - 扫描 `Assets/` 下所有 `.asmdef` 与默认 `Assembly-CSharp`，自动锁定保护 `Nova.HybridCLRLoader`、`Nova.VirtualFileSystem`、`HybridCLR.Runtime`、`UniTask` 及全部 Editor 程序集，防止误选进热更。
   - 静态解析 `.asmdef` 引用关系，实时红灯拦截 **AOT 程序集反向引用热更程序集**，并实时展示计算后的热更拓扑加载顺序。
3. **容器检视与体检**
   - **单文件容器检视器**：调用 `AssemblyPackFormat.ReadHeaderOnly` 零解压秒读 `hotfix_code.bin` / `aot_metadata.bin` 的目标平台、模式、压缩率、逐条 DLL/PDB 体积与 SHA256，支持一键解压执行全量 SHA256 自检。
   - **构建前全量体检**：一次扫描 HybridCLR 安装、IL2CPP、`loader_config.xml` 合法性、程序集锁定、反向依赖、`extern/DllImport` 禁用检查、AOT 模式一致性、热更源码陈旧度与当前 `Build Settings` 启用场景是否误挂热更脚本。

---

## 单文件容器与目录约定

### 随包目录结构（与 VFS v1.2.0 完全隔离、同构）

```text
Assets/StreamingAssets/Nova/
├── vfs_config.xml                  # VFS 启动配置（由 VFS 面板维护）
├── Windows/                        # VFS 随包资源（清空/覆盖随包仅作用于此目录）
└── HybridCLR/
    ├── loader_config.xml           # 引导层运行时配置（由引导工作台维护）
    └── aot_metadata.bin            # 随包 AOT 补充元数据单文件（无人值守生成）
```

### `loader_config.xml` 格式示例

```xml
<?xml version="1.0" encoding="utf-8"?>
<HybridCLRLoaderConfig>
  <EntrySceneGuid>c28a32965c1c1a64d9e77d44f537f676</EntrySceneGuid>
  <HotUpdatePackVfsPath>Default/Hotfix/hotfix_code</HotUpdatePackVfsPath>
  <InvokeRuntimeInitializeOnLoad>true</InvokeRuntimeInitializeOnLoad>
</HybridCLRLoaderConfig>
```

### 单文件二进制容器格式（`HCLK v1`）

`aot_metadata.bin` 与 `hotfix_code.bin` 共用同一格式（[AssemblyPackFormat.cs](Assets/HybridCLRLoader/Runtime/Pack/AssemblyPackFormat.cs)），纯 .NET 原生实现，零第三方依赖：

```text
[Magic: "HCLK" (4B)] [FormatVersion: uint16 (2B)] [Kind: AotMetadata=1 / HotUpdate=2 (1B)] [Flags: Deflate (1B)]
[ManifestJsonLen (4B)] [ManifestJson UTF-8 (未压缩，支持 ReadHeaderOnly 零解压秒读)]
[PayloadLen (4B)]      [Payload (顺序拼接的 DLL/PDB 原始字节，默认 Deflate 压缩，逐条带 SHA256)]
```

---

## 扩展：自定义引导 UI

默认情况下，引导层自动挂载零资源依赖的纯 IMGUI 视图 `DefaultBootView`（自动承接 `WeakOnline` 下载进度与跳过更新、以及异常报错的重试/退出弹窗）。

如需替换为项目自定义视觉界面：
1. 在一个 **AOT 程序集** 中编写 `MonoBehaviour` 实现 `Nova.HybridCLRLoader.IBootView` 接口：
   - `OnStageChanged(BootStage stage, string message, float progress)`
   - `OnWeakOnlineUpdateAsync(VFSDownloadHandle downloadHandle)`
   - `OnErrorAsync(BootStage stage, Exception exception)`（返回 `true` 重试，`false` 退出）
2. 将该组件挂载到 `Boot.unity` 中，并拖入 `HybridCLRBootstrapper` 的 **`自定义引导 UI (可选)`** 槽位（或与 `HybridCLRBootstrapper` 挂在同一物体上自动发现）。

---

## 已知边界与注意事项

| 项目 | 说明 |
| --- | --- |
| **`Development / Release` 必须一致** | `UniTask` 等基础库在 `#if DEBUG` 下包含额外调试字段。出底包前如切换了 `Build Settings > Development Build`，务必重新执行工作台「1. GenerateAll + 打包 AOT 元数据」再构建（运行时也已内置硬校验，模式错配会直接报错拦截而非崩溃）。 |
| **热更内禁止 `extern` / `[DllImport]`** | HybridCLR 9.0+ 已移除热更代码定义 `extern` 方法的支持，原生插件包装代码必须留在 AOT 层。打包器与体检器会在构建前自动扫描并拦截。 |
| **热更单文件务必匹配约定 VFS 路径** | 引导层默认按固定虚拟路径 `Default/Hotfix/hotfix_code` 从 VFS 读取热更单文件，避免使用 GUID 弱引用导致文件误删重建后老壳包失效。路径配置不一致时启动会给出明确错误日志。 |
| **离线包改配置切远程拉补丁建议用 `WeakOnline`** | 若需将离线交付包通过修改 `vfs_config.xml` 临时切到远程自动拉补丁再切回离线，请在 VFS 配置中使用 `WeakOnline`（全量落盘并更新 `AssetFiles/version.txt`）；`Online` 模式不会覆写离线指针。 |
| **自定义引导 UI 脚本必须位于 AOT 层** | 引导场景在热更程序集加载之前运行，任何挂载在 `Boot.unity` 上的脚本均不能放在热更程序集中（体检器会自动审计 `Build Settings` 启用场景是否误挂热更脚本）。 |
