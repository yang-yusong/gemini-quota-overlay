# GeminiQuotaOverlay

[English](README.md) | 简体中文

面向官方 Google Gemini 桌面客户端（`Gemini.exe`）的轻量、零注入、零抢焦点 Windows 额度悬浮窗。

GeminiQuotaOverlay 通过外部 Win32 窗口跟踪将精简的 5 小时 / 7 天微胶囊自然贴附在官方 Gemini 客户端上，悬停展示重置时间与实时倒计时；并通过 DPAPI 加密会话 + 纯 `HttpClient` 快通道实现 **0 个 `msedgewebview2.exe` 常驻子进程** 的极低内存轮询。

<p align="center">
  <img src="docs/assets/preview-demo.png" alt="GeminiQuotaOverlay 悬停展开与刷新交互演示" width="384" />
</p>

| 浅色主题（Light） | 深色主题（Dark） |
| :---: | :---: |
| ![GeminiQuotaOverlay 浅色主题预览](docs/assets/preview-light.png) | ![GeminiQuotaOverlay 深色主题预览](docs/assets/preview-dark.png) |

---

## 与常见方案对比

| 方案 | 零注入 / 不怕官方更新 | 常驻内存开销 | 透明性与供应链信任 | 使用与维护成本 |
| --- | :---: | :---: | :---: | :---: |
| **GeminiQuotaOverlay（本项目）** | 是 — 外部 Win32 跟踪，绝不触碰 `Gemini.exe` | **总计约 127 MB，0 常驻 WebView2**（较常驻 WebView2 实测总内存直降约 72%） | **100% 开源 + `SHA256SUMS.txt` + GitHub SLSA 构建溯源** | 一次登录或 Scoop 一键安装，自动贴附与会话同步 |
| `app.asar` 注入补丁 | 否 — 破坏签名、新版 Electron Fuses 失效、官方更新即覆盖 | 低（进程内） | 修改官方安装包 | 每次 Gemini 更新后均需重打补丁 |
| 闭源桌面小组件 | 视实现而定 | 若常驻 Electron/WebView2 则偏高 | 闭源黑盒，Google 二次登录信任成本高 | 手动更新，行为不可审计 |
| 手动抓 Cookie / 浏览器扩展 | 是 | 需常开浏览器页面或扩展进程 | 视实现而定 | Cookie 过期需手动重抓，与 `Gemini.exe` 割裂 |

---

## 下载与安装

### 方式一：Scoop 一键安装与升级（推荐）

```powershell
scoop bucket add gemini-quota-overlay https://github.com/yang-yusong/gemini-quota-overlay
scoop install gemini-quota-overlay
```

后续执行 `scoop update gemini-quota-overlay` 即可无缝升级，内置 `persist: "data"` 自动保留你的登录会话与全部配置。

### 方式二：直接下载便携包

前往 [GitHub Releases](https://github.com/yang-yusong/gemini-quota-overlay/releases/latest) 下载：

| 压缩包 | 体积 | 运行时依赖 | 适用人群 |
| --- | --- | --- | --- |
| `GeminiQuotaOverlay-<version>-win-x64-standalone.zip` | 约 73 MB *（程序本体仅约 0.5 MB，其余为免装运行库内嵌的 .NET 10 运行时）* | 无需预装 .NET（复用系统 Edge WebView2 仅用于首登/兜底） | **推荐** — 解压即用，双击 `GeminiQuotaOverlay.exe` |
| `GeminiQuotaOverlay-<version>-win-x64-framework-dependent.zip` | **约 0.5 MB** | 需本机已安装 [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) 与 Edge WebView2 | 本机已有 .NET 10 桌面运行时、追求极小下载体积的用户 |

### 完整性与 SLSA 构建溯源验真

自 `v1.1.0` 起，官方 GitHub Actions 产出的全部发布 ZIP 均同时提供 `SHA256SUMS.txt` 与 GitHub SLSA 构建溯源证明：

```powershell
Get-FileHash .\GeminiQuotaOverlay-<version>-win-x64-standalone.zip -Algorithm SHA256
Get-Content .\SHA256SUMS.txt
gh attestation verify .\GeminiQuotaOverlay-<version>-win-x64-standalone.zip --repo yang-yusong/gemini-quota-overlay
```

> **Windows SmartScreen 提示说明**：开源项目未购买商业 Authenticode 代码签名证书，首次运行可能弹出 Windows Defender SmartScreen「未知发布者」提示。建议先通过 `SHA256SUMS.txt` 与 `gh attestation verify` 完成验真，再点击 **更多信息 → 仍要运行**，或直接审阅源码本地编译。

### 运行环境要求

- Windows 10 / Windows 11（x64）
- Microsoft Edge WebView2 Runtime（Windows 11 及新版 Windows 10 默认预装）
- 官方 Google Gemini 桌面客户端（`Gemini.exe`）

---

## 核心特性与 v1.1.0 亮点

- **零 WebView2 常驻双引擎（`v1.1.0`）**：通过 WebView2 完成登录或冷同步后，将 Cookie 与原生 UA 经 Windows DPAPI 加密缓存至本机 `data/http-session.bin`；后续轮询直走纯 `HttpClient` 快通道，WebView2 用完 10 秒后自动销毁，关联 `msedgewebview2.exe` 进程归零（实测总内存直降约 72%）。
- **零注入、零抢焦点与防弹窗劫持**：基于 `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE` 与 `WM_MOUSEACTIVATE -> MA_NOACTIVATE` 实现无感跟随，并采用 `WS_SYSMENU` + 标题双信号过滤第三方 OAuth 弹窗。
- **无痕融底微胶囊与零跳动详情浮卡**：
  - `111×34 DIP` 胶囊静默时采用**无痕融底外壳**自然融入浅/深色侧边栏，悬停时 `120 ms` 平滑浮现轻雾底与细边框；支持低额度分级预警（15%–35% 琥珀橙、<15% 珊瑚红），右键菜单可选开启 **1px 进度条时间参考线**（默认关闭）。
  - 悬停 150 ms 展开固定底边详情浮卡，支持每 30 秒本地走字倒计时、附加额度生效标记与 `26×26` 正圆按钮薄荷玉石绿抽屉刷新动效。
- **4 套可调配色预设与双主题**：
  - 微胶囊右键与托盘菜单双向实时同步提供 **Gemini 原生蓝**（默认）、**柔雾石板灰**、**薄荷玉石绿**、**经典高对比** 4 套健康态进度条配色（实时生效并持久化，低额度告警与登录失效色始终优先）。
  - 支持跟随系统 / 浅色 / 深色主题，自动记录 `/u/N/usage` 账号槽位，仅用户手动勾选时读写开机自启项。
- **3 组停靠预设 + 全局隐身快捷键 `Alt + Shift + Q`**：
  - 右键/托盘菜单一键切换 **左下（默认）**、**左上**、**右上** 停靠位，配合对应方向 `Alt + 左键` 拖动微调，贴顶时浮卡与菜单自动向下翻转防裁切。
  - 任意界面按下 `Alt + Shift + Q` 即可秒隐/恢复微胶囊。
- **托盘悬停速览与克制提醒**：
  - 鼠标悬停托盘图标即时查看额度与 5h 倒计时（如 `Gemini 额度 | 5h 82%(2h15m) · 7d 64%`）。
  - 首次启动未登录且未附着时仅轻提示一次；可选开启「额度重置时通知」（默认关闭，`< 15%` 恢复至 `>= 99%` 时通知）。
  - 每 24 小时静默检查 GitHub Releases 新版，绝不弹窗打扰，仅在菜单底部悄悄展示薄荷玉石绿圆点提示。

---

## 极客数据底座：脱敏只读快照（`data/quota-snapshot.json`）

每次刷新成功后都会异步原子写入 `data/quota-snapshot.json`（严格脱敏，零账号/邮箱/URL/Cookie/Token），方便 PowerShell 提示符、Oh My Posh、Raycast / Flow Launcher 或自定义状态栏直接读取：

```json
{
  "schemaVersion": 1,
  "updatedAt": "2026-12-31T15:10:09.5363998+08:00",
  "status": "Ready",
  "fiveHour": {
    "remainingPercent": 75,
    "usedPercent": 25,
    "resetsAt": "2026-12-31T18:18:00.044586+08:00"
  },
  "weekly": {
    "remainingPercent": 91.4,
    "usedPercent": 8.6,
    "resetsAt": "2027-01-06T13:18:00.044752+08:00"
  },
  "hasExtraUsageActive": false
}
```

---

## 源码构建与发版指南

- 环境要求：Windows x64 + [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

```powershell
# 编译 Release
dotnet build GeminiQuotaOverlay.sln -c Release

# 本机日常发布与重启（绝不触碰 Gemini.exe）
powershell -ExecutionPolicy Bypass -File .\scripts\publish-local.ps1

# 打包双形态 win-x64 压缩包与 SHA256SUMS.txt 至 dist\
powershell -ExecutionPolicy Bypass -File .\scripts\package-release.ps1 -Version v1.1.0
```

详细模块划分与双引擎架构请参阅 [docs/architecture.md](docs/architecture.md)。

---

## 隐私安全与免责声明

- **纯本地数据与零遥测**：加密会话缓存（`data/http-session.bin`）、偏好配置（`data/overlay-config.json`）与脱敏快照（`data/quota-snapshot.json`）均仅保存在本机。详见 [SECURITY.md](SECURITY.md)。
- **免责声明**：本项目为独立开源工具，与 Google LLC 无任何隶属、授权或赞助关系。"Google" 与 "Gemini" 为 Google LLC 的商标。

## 开源协议

基于 [MIT License](LICENSE) 发布。
