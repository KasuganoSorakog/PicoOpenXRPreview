# PICO OpenXR Preview

Windows 下用于 **Unity Editor + PICO Developer Center (PDC)** OpenXR 串流调试的工具包（UPM Package）。

## 核心功能

- **一键配置 Standalone OpenXR**：自动移除旧版 Live Preview Loader、启用 `OpenXRLoader`、开启 PICO 4 / PICO 4 Ultra 串流手柄 Profile、Oculus Touch / KHR Simple 回退、Hand Tracking 与 Single Pass Instanced 渲染。
- **PICO 4 / PICO 4 Ultra 原生串流手柄 Profile**：仅依赖 Unity OpenXR，避免与 Android 端 PICO SDK 条件编译冲突。
- **实时诊断面板（`SoraTools/PICO OpenXR Preview`）**：自动检测 PDC 安装路径、OpenXR Preview Runtime、串流服务端口与日志、头显连接状态（兼容旧版及新版 PDC 日志格式）、音频路由等，并支持一键复制诊断报告。
- **OpenXR Runtime 临时覆盖**：在 Editor Play 期间定向切换到 PICO OpenXR Preview Runtime，不影响系统默认设置。
- **串流健康看门狗（Stream Watchdog）**：监控串流会话启动、首帧状态、异常断连与清理恢复。
- **音频自动路由 & 手势抓握回退**：支持串流音频设备切换与手部追踪捏合/抓握（Grasp）输入回退。

## 前置要求

- **操作系统**：Windows
- **Unity 版本**：Unity 2022.3 及以上
- **桌面端软件**：已安装 **PICO Developer Center (PDC)** 并配置好串流环境
- **Git**：系统已安装 `git`（UPM 通过 Git URL 拉取本包）

以下 Unity 依赖包会由 Package Manager 自动解析安装：
- `com.unity.xr.openxr` (`>= 1.10.0`)
- `com.unity.xr.hands` (`>= 1.5.0`)
- `com.unity.xr.management` (`>= 4.4.0`)
- `com.unity.inputsystem` (`>= 1.7.0`)

## 安装（Unity Package Manager）

### 方式一：Package Manager 窗口安装（推荐）

1. 打开 Unity 顶部菜单 **Window → Package Manager**。
2. 点击左上角 **`+`** → **Add package from git URL...**。
3. 输入以下地址并点击 **Add**：

```text
https://github.com/KasuganoSorakog/PicoOpenXRPreview.git#release
```

> 如需锁定具体版本，可将 `#release` 替换为版本号 tag，例如 `#v1.0.0`。

### 方式二：手动编辑 `Packages/manifest.json`

在 `dependencies` 中添加：

```json
"com.sora.picoopenxrpreview": "https://github.com/KasuganoSorakog/PicoOpenXRPreview.git#release"
```

> **迁移提示**：如果原项目中已经在 `Assets/SoraTools/PicoOpenXRPreview` 下放过源码，安装本 UPM 包前请先删除 `Assets/` 中的旧目录，避免同名 `.asmdef` 与 `.meta` GUID 冲突。

## 快速上手

1. 安装完成后，在 Unity 顶部菜单打开 **SoraTools → PICO OpenXR Preview**。
2. 点击 **Apply Configuration**，一键应用推荐的 Standalone OpenXR 配置。
3. 连接头显并打开 PICO Developer Center（或点击面板中的 **Open PDC**）。
4. 点击 **Refresh** 确认各项诊断状态为正常，随后直接点击 Unity **Play** 开始串流预览。

## 目录结构

```text
PicoOpenXRPreview/
├── package.json        # UPM 包清单（com.sora.picoopenxrpreview）
├── Editor/             # 编辑器诊断窗口、一键配置、看门狗、音频路由、Runtime 覆盖与手势回退
├── Runtime/            # PICO 4 / PICO 4 Ultra OpenXR 串流手柄 Interaction Profile
└── Tests/
    └── Editor/         # EditMode 单元测试（NUnit）
```

## 版本与分支约定

- `release`：稳定发版分支，推荐通过 `#release` 跟踪，在 Package Manager 中点击 **Update** 即可升级。
- `vX.Y.Z`：版本 tag，用于固定版本或回滚。
- `main`：主开发分支。

## License

MIT License — 详见 [LICENSE](LICENSE)。
