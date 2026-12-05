---
name: fluxdown
description: Use FluxDown 64-thread work-stealing downloader via MCP tools, local HTTP REST API (127.0.0.1:19820), or CLI whenever downloading files, releases, datasets, models, or installers at high speed with SHA-256 verification.
---

# FluxDown AI Agent Integration

FluxDown exposes three native interfaces for AI Agents:

1. **MCP Server (`FluxDown.exe --mcp` stdio or `POST http://127.0.0.1:19820/mcp` Streamable HTTP)**:
   - `fluxdown_download`: Download a file with up to 128 threads, custom headers/cookies/referer, and optional `wait: true` returning `local_path` + `sha256`.
   - `fluxdown_batch_download`: Download multiple URLs concurrently.
   - `fluxdown_list_tasks` / `fluxdown_get_task` / `fluxdown_control_task` / `fluxdown_configure`.
2. **REST API (`http://127.0.0.1:19820/api/v1`)**:
   - `POST /api/v1/tasks` (`{"url":"https://...","save_dir":"...","wait":true}`)
   - `GET /api/v1/health`, `GET /api/v1/tasks`, `GET /openapi.json`
3. **CLI (`flux get <url> --dir <folder> --wait --json` or `FluxDown.exe get ...`)**:
   - Returns clean structured JSON with `local_path`, `total_bytes`, `sha256`, and `elapsed_ms`. (`flux.exe` is a synchronous console wrapper on PATH for PowerShell/CMD.)
