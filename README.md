# FluxDown — 极速流下载器 v2.1.0

> 轻量、原生、零臃肿的 Windows 64 线程动态分片下载器 —— 内置 **尾部防卡顿看门狗**、**Chrome/Edge 浏览器原生直下加速**、**`fluxdown://` 协议唤醒** 与 **AI Agent 原生接口（MCP / REST API / CLI）**。

单文件主程序仅 **~181 KB**，完整图形化安装包仅 **~200 KB**，基于 Windows 原生 .NET Framework 4.8 WPF 构建，无需额外运行时，无后台垃圾驻留。

---

## 核心特性

### 1. 高速动态分片引擎 + 尾部防卡顿看门狗（v2.1 升级）
- 支持最高 **128 线程**（默认 64 线程）动态任务窃取（Work-Stealing），并按文件大小智能缩放并发度，避免小文件过多连接触发 CDN 限流。
- **尾部慢流 / 假死连接看门狗（Tail-Straggler Watchdog）**：
  - 彻底修复 .NET Framework 4.8 `ConnectStream.ReadAsync` 遇到假死 TCP 连接无法立即取消的底层问题，连接静默 3.5s 或尾部分片持续龟速（< 正常线程 20%）时毫秒级强断并保留已下字节、立刻换新连接续传；
  - 尾部动态窃取阈值降至 **64 KB** 且恢复失败分片不再受连接数节流阻塞。
- 支持不支持 `Range` 时的无感单线程降级、`Content-Disposition` 真实文件名识别、自定义 `Referer` / `Cookie` / `User-Agent` 透传、全局动态限速与 **SHA-256** 校验。

### 2. 全新暗色系现代桌面界面
- 深曜石暗色 + 翡翠青渐变 UI，无边框自绘窗口与系统托盘常驻。
- **多线程分片热力进度条**：实时可视化展示每个并发分片的下载进度与合并状态。
- 左侧实时吞吐速率柱状图（Sparkline）与拖拽/粘贴一键新建任务。

### 3. Chrome / Microsoft Edge 浏览器原生直下加速（v2.1 默认模式）
- **浏览器内直接下载 + 64 线程实时流式加速**：下载继续在 Chrome / Edge 原生下载栏（`Ctrl+J`）中完成，**不弹出外部窗口、保留浏览器下载历史与保存路径**；底层由 FluxDown 本地流式加速代理（`/api/v1/stream/...`）64 线程并发拉取并实时顺序直传，实测单连接限速源提速 **7x+**，点击浏览器取消即时中止所有后台线程。
- **离线纯浏览器 6 线程加速兜底**：即使未启动 FluxDown 客户端，扩展内置 MV3 Offscreen 引擎也会自动对支持 Range 的文件（2 MB – 150 MB）进行纯浏览器 6 线程分片加速；弹窗中也可随时切换回「桌面客户端接管」模式。
- 注册系统级 **`fluxdown://`** 协议（支持 `fluxdown://tray` 静默托盘唤醒）与配套油猴脚本（`fluxdown.user.js`）。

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
