# FluxDown — 极速流下载器 v2.0.0

> 轻量、原生、零臃肿的 Windows 64 线程动态分片下载器 —— 内置 **Chrome/Edge 浏览器接管扩展**、**`fluxdown://` 协议唤醒** 与 **AI Agent 原生接口（MCP / REST API / CLI）**。

单文件主程序仅 **~172 KB**，完整图形化安装包仅 **~192 KB**，基于 Windows 原生 .NET Framework 4.8 WPF 构建，无需额外运行时，无后台垃圾驻留。

---

## 核心特性

### 1. 高速动态分片引擎（Work-Stealing Multi-Thread）
- 支持最高 **128 线程**（默认 64 线程）动态任务窃取（Work-Stealing）：快线程完成后自动从慢线程平分剩余未下载区间，最大化榨干带宽。
- 支持断点续传检测、不支持 `Range` 时的无感单线程降级、`Content-Disposition` 真实文件名自动识别、自定义 `Referer` / `Cookie` / `User-Agent` 透传、全局动态限速以及自动 **SHA-256** 校验。

### 2. 全新暗色系现代桌面界面
- 深曜石暗色 + 翡翠青渐变 UI，无边框自绘窗口与系统托盘常驻。
- **多线程分片热力进度条**：实时可视化展示每个并发分片的下载进度与合并状态。
- 左侧实时吞吐速率柱状图（Sparkline）与拖拽/粘贴一键新建任务。

### 3. Chrome / Microsoft Edge 浏览器接管
- 内置 **Manifest V3 扩展**（`BrowserExtension/`）：自动接管大文件与常见安装包下载、网页右键菜单「使用 FluxDown 极速下载」，并自动透传登录态 `Cookie` 与 `Referer`。
- 本地桥接服务（`http://127.0.0.1:19820`）支持完整 CORS 与 Chrome Private Network Access（`Access-Control-Allow-Private-Network: true`）。
- 注册系统级 **`fluxdown://`** 协议与配套油猴脚本（`fluxdown.user.js`），未启动主程序时也能直接唤醒并开始下载。

### 4. AI Agent 原生接口（MCP / REST / CLI）
- **Model Context Protocol (MCP) Server**：同时支持 **Stdio**（`FluxDown.exe --mcp`）与 **Streamable HTTP**（`POST http://127.0.0.1:19820/mcp`），暴露 6 个工具：
  - `fluxdown_download` / `fluxdown_batch_download`
  - `fluxdown_list_tasks` / `fluxdown_get_task`
  - `fluxdown_control_task` / `fluxdown_configure`
- **本地 REST API + OpenAPI 3.1.0**：`/api/v1/health`、`/api/v1/tasks`、`/api/v1/tasks/batch`、`/api/v1/config`、`/openapi.json`。
- **同步 CLI（`flux.exe`）**：安装后自动加入用户 `PATH`，终端与脚本可直接同步调用并返回结构化 JSON + SHA-256：
  ```powershell
  flux get "https://example.com/release.zip" --dir "D:\Downloads" --wait --json
  ```

---

## 快速安装

1. 前往 [Releases](../../releases) 下载最新 **`FluxDown_Setup_v2.0.0.exe`**（仅 192 KB，免管理员权限）。
2. 双击运行安装向导，按需勾选：
   - 桌面 / 开始菜单快捷方式
   - 注册 `fluxdown://` 协议与释放浏览器扩展
   - 添加至用户 `PATH`（启用全局 `flux` 命令）
   - 自动向 AI Agent 注册 MCP 服务（`~/.gemini/config/mcp_config.json` & `SKILL.md`）
3. 启用浏览器扩展：在 `edge://extensions` 或 `chrome://extensions` 开启「开发人员模式」→「加载解压缩的扩展」→ 选择安装目录下的 `BrowserExtension` 文件夹。

> 支持静默安装：`FluxDown_Setup_v2.0.0.exe /S`；支持从「系统设置 → 应用」或安装目录 `Uninstall.exe` 彻底绿色卸载。

---

## 本地从源码构建

无需安装 Visual Studio、.NET SDK 或 Inno Setup，Windows 10/11 自带的 `.NET Framework 4.8 MSBuild` 即可一键编译全部组件与安装包：

```powershell
.\build.ps1
```

---

## 仓库结构

```text
├── build.ps1                  # 一键编译主程序、CLI、卸载器与图形化安装包
├── BrowserExtension/          # Chrome / Edge Manifest V3 扩展与油猴脚本
└── src/
    ├── FluxDown/              # 主程序（WPF 暗色前端 + 64 线程引擎 + HTTP Bridge + MCP Server）
    ├── FluxCli/               # 同步控制台 CLI 伴侣（flux.exe）
    ├── Installer/             # 单文件图形化安装包（FluxDown_Setup_v2.0.0.exe）
    ├── Uninstaller/           # 标准绿色卸载程序（Uninstall.exe）
    ├── BrowserExtension/      # 扩展源码（打包进安装器）
    └── AgentSkill/            # AI Agent Skill 描述文件（SKILL.md）
```
