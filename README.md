# 额度监控器

在 Windows 系统托盘或 Mac 菜单栏，一眼查看 Codex、Grok 和 Antigravity 的**剩余周额度**，以及下一次重置的时间。

[![下载 Windows x64 版 ZIP](https://img.shields.io/badge/Windows_x64-%E4%B8%8B%E8%BD%BD_ZIP-0969DA?style=for-the-badge)](https://github.com/funnytreer/quota-monitor/releases/download/v1.0.1/QuotaMonitor-win-x64-v1.0.1.zip)
[![下载 macOS Apple Silicon 版 DMG](https://img.shields.io/badge/macOS_Apple_Silicon-%E4%B8%8B%E8%BD%BD_DMG-0969DA?style=for-the-badge)](https://github.com/funnytreer/quota-monitor/releases/download/desktop-2026.11.29-r2/QuotaMonitor-macOS-arm64.dmg)

[所有版本与校验值](https://github.com/funnytreer/quota-monitor/releases)

## 主要功能

| 额度来源 | 可以看到什么 | 首次连接 |
| --- | --- | --- |
| Codex | 5 小时和每周额度、重置时间，以及账号提供的可用重置次数和到期日 | 登录本机 Codex 客户端 |
| Grok | 共享周额度和重置时间 | 在监控器里登录 Grok 官方用量页 |
| Antigravity | Gemini 模型组和 Claude / GPT 共享模型组各自的周额度，以及服务提供的 5 小时额度 | 安装并登录 Antigravity CLI（`agy`） |

两个平台都支持自动刷新、低额度提醒和登录时自启动。可见的额度周期以账号实际返回的数据为准。Gemini 和 Claude / GPT 两行使用的是 **Antigravity 套餐额度**。设置和登录会话保存在本机。

## Windows 版

解压 Windows x64 下载包，打开 `QuotaMonitor.exe`。发布包自带 .NET 运行时。连接 Grok 需要 Microsoft Edge WebView2 运行时。

- 单击**系统托盘图标**打开额度监测中心，查看各项额度的周期和重置倒计时。右键可进入设置。
- **桌面小组件**可切换进度条、圆环和迷你胶囊三种布局，也可以只显示常看的额度项。
- 从 Windows v1.0.1 开始，程序默认每 12 小时检查一次更新。右键单击托盘图标选择**检查更新**也可手动检查。要关闭自动检查，请前往「设置中心 → 常规与诊断 → 软件更新」。

使用旧版的用户请先退出程序，下载并解压新版后运行一次。设置和额度历史会保留。如果更换了解压目录，请同步更新快捷方式和开机自启动路径。

<details>
<summary>从源码运行 Windows 版</summary>

安装 .NET 8 SDK 后，可以从仓库根目录启动应用。

```powershell
dotnet run --project QuotaMonitor.csproj -c Release
```

设置和额度历史保存在 `%LOCALAPPDATA%\QuotaMonitor`。

</details>

## macOS 版

适用于 **Apple Silicon（M 系列）和 macOS 14 或更新版本**。打开 DMG，把 `QuotaMonitor.app` 拖到「应用程序」，再从「应用程序」启动。

- 点开**菜单栏表盘**即可查看各项周额度。指针可以跟随某一项，也可以显示所有有效周额度的平均剩余比例。
- **重置前提醒**可以同时设置提前天数和剩余额度阈值。例如，距重置不到两天且剩余超过 50% 时通知。
- 下载包使用临时签名，菜单栏可直接使用。要让**桌面小组件**同步显示额度，需要用已授权的 App Group 签名构建。

[macOS 构建、小组件配置与连接说明](macos/README.md)

服务图标来自 [Lobe Icons](https://github.com/lobehub/lobe-icons)，授权见 [MIT 许可](UI/Assets/Brands/LICENSE.txt)。
