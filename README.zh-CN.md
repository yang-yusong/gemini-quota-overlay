# GeminiQuotaOverlay

[English](README.md) | 简体中文

面向官方 Google Gemini 桌面客户端（`Gemini.exe`）的轻量、零注入、零抢焦点 Windows 额度悬浮窗。

GeminiQuotaOverlay 通过外部 Win32 窗口跟踪，将精简的 5 小时 / 7 天额度微胶囊自然附着在官方 Gemini 客户端窗口上；悬停即可展开详情浮卡，查看剩余比例、本地重置时间与实时倒计时，全程不注入、不修改官方客户端进程。

---

## 开箱即用下载

请前往 [GitHub Releases](https://github.com/yang-yusong/gemini-quota-overlay/releases/latest) 下载便携压缩包：

| 压缩包 | 体积 | 运行时依赖 | 适用人群 |
| --- | --- | --- | --- |
| `GeminiQuotaOverlay-<version>-win-x64-standalone.zip` | 约 73 MB | 无需预装 .NET（自包含便携版，内置 .NET 10 运行时，复用系统 Edge WebView2） | **推荐** — 解压后直接双击 `GeminiQuotaOverlay.exe` 运行 |
| `GeminiQuotaOverlay-<version>-win-x64-framework-dependent.zip` | 约 0.5 MB（~537 KB 压缩包，解压后约 1.5 MB） | 需本机已安装 [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) 与 Edge WebView2 | 本机已有 .NET 10 桌面运行时、追求极小体积的用户 |

### 完整性校验（`SHA256SUMS.txt`）

下载对应压缩包与 `SHA256SUMS.txt` 后，可在 PowerShell 中核对 SHA-256 哈希：

```powershell
Get-FileHash .\GeminiQuotaOverlay-<version>-win-x64-standalone.zip -Algorithm SHA256
Get-Content .\SHA256SUMS.txt
```

确认输出的小写 SHA-256 摘要与 `SHA256SUMS.txt` 中对应文件名一致。

### 运行环境要求

- Windows 10 / Windows 11（x64）
- Microsoft Edge WebView2 Runtime（Windows 11 及新版 Windows 10 默认预装）
- 官方 Google Gemini 桌面客户端（`Gemini.exe`）

---

## 界面预览

| 浅色主题（Light） | 深色主题（Dark） |
| :---: | :---: |
| ![GeminiQuotaOverlay 浅色主题预览](docs/assets/preview-light.png) | ![GeminiQuotaOverlay 深色主题预览](docs/assets/preview-dark.png) |

---

## 核心特性与交互说明

- **零注入、零抢焦点附着**：基于 `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE` 与 `WM_MOUSEACTIVATE -> MA_NOACTIVATE` 实现外部跟随，点击胶囊、展开浮卡或弹出菜单均不会打断 Gemini 输入焦点。
- **5h / 7d 双池微胶囊与悬停详情浮卡**：
  - 111×34 DIP 精简胶囊实时展示 5 小时与 7 天剩余额度及分级配色（>35% 正常、15%–35% 偏低、<15% 告警）。
  - 悬停 150 ms 弹出详情浮卡，展示本地重置时间、1 秒级倒计时；当检测到附加额度可用（`if_extra_usage_enabled`）时自动显示附加额度生效标记。
  - 采用固定底边容器与 180 ms / 150 ms 状态抽屉展开动效，刷新或提示横幅出现时浮卡底边零跳动。
- **点击刷新与防抖冷却**：点击详情浮卡刷新按钮即可手动同步（含 10 秒冷却保护），也可通过胶囊右键或托盘菜单触发刷新。
- **位置微调（`Alt + 左键` 拖动）**：按住 `Alt` 键加鼠标左键拖动微胶囊，按屏幕 DPI 精确调整相对 Gemini 窗口左下角的偏移并持久化保存；可随时通过右键/托盘菜单选择「重置默认位置」。
- **外观主题**：支持 **跟随系统**（监听 Windows `AppsUseLightTheme`）、**浅色** 与 **深色** 三种模式。
- **系统托盘与右键菜单**：
  - 托盘图标左键双击快速切换微胶囊显隐（若处于需重新登录状态，则直接打开 Google 登录窗口）。
  - 胶囊右键与托盘菜单同步提供立即刷新、显隐切换、主题切换、登录/重新登录、重置位置、可选开机自启（仅用户手动勾选时读写 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`）及退出功能。
- **独立会话与低占用 WebView2 引擎**：
  - 使用隔离的 `data/webview2` 用户数据目录并严格保持系统原生 WebView2 User-Agent。
  - 拉取完成后自动挂起 WebView2；当 Gemini 退居后台满 5 分钟或退出满 5 秒时，主动释放隐藏 WebView2 控制器与环境以回收内存。
  - 支持系统休眠唤醒后延迟 4 秒自动探测与重置时间点补抓。
- **PID 分层 WinEventHook**：待机阶段仅监听全局前台切换（`EVENT_SYSTEM_FOREGROUND`），附着后仅对目标 `Gemini.exe` 进程 PID 挂接位置/缩放/最小化/隐藏/销毁钩子，避免全系统事件唤醒开销。
- **多账号兼容**：登录时自动识别并保存 `/u/N/usage` 账号槽位路径。
- **动态便携 `data/` 路径优先级**：
  1. 若程序同级 `data/` 已存在且可写，优先使用；
  2. 若上级 `..\data/` 已存在且可写（适配 `release\` 运行时复用仓库根 `data/`），自动继承；
  3. 否则若程序所在目录可写，则在同级创建 `data/`；
  4. 最终回退至 `%LOCALAPPDATA%\GeminiQuotaOverlay\data`。

---

## 源码构建与发版指南

### 构建前提

- Windows x64 环境已安装 [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

### 编译解决方案

```powershell
dotnet build GeminiQuotaOverlay.sln -c Release
```

### 本机日常发布与重启

优雅停止旧版 `GeminiQuotaOverlay.exe`（绝不触碰 `Gemini.exe`），发布框架依赖版至 `release\` 并独立拉起新实例：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\publish-local.ps1
```

### 双形态发布包打包

在 `dist\` 下同步生成 `standalone` 与 `framework-dependent` 两套 win-x64 压缩包及 `SHA256SUMS.txt`：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\package-release.ps1 -Version v1.0.0
```

更多模块划分与底层机制请参见 [docs/architecture.md](docs/architecture.md)。

---

## 隐私安全、SmartScreen 说明与免责声明

- **纯本地数据与零遥测**：登录会话与偏好配置仅保存在本机 `data/` 目录，不包含任何遥测、上报或第三方服务通信；网络访问严格限定在 `gemini.google.com` 与 `accounts.google.com`。详见 [SECURITY.md](SECURITY.md)。
- **零侵入设计**：本程序不对官方 `Gemini.exe` 执行任何内存读写、DLL 注入或文件修改。
- **Windows SmartScreen 提示说明**：开源项目发布包未购买商业代码签名证书，首次运行可能触发 Windows Defender SmartScreen 的「未知发布者」拦截提示。建议核对 `SHA256SUMS.txt`，或直接审阅源码后在本地自行编译运行。
- **免责声明**：本项目为独立开源工具，与 Google LLC 无任何隶属、授权或赞助关系。"Google" 与 "Gemini" 为 Google LLC 的商标。

---

## 开源协议

基于 [MIT License](LICENSE) 发布。
