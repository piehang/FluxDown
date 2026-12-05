using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using FluxDown.Core;

namespace FluxDown.Server
{
    /// <summary>
    /// Standard Model Context Protocol (MCP) JSON-RPC 2.0 handler.
    /// Works identically over:
    /// 1) Stdio (`FluxDown.exe --mcp`) — proxies to running GUI daemon if online so user sees live progress,
    ///    or executes directly via DownloadEngine headlessly when GUI is closed!
    /// 2) Streamable HTTP (`POST http://127.0.0.1:19820/mcp`) inside the GUI daemon!
    /// </summary>
    public static class McpHandler
    {
        private static readonly HttpClient BridgeClient = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };

        public static int RunStdioServer()
        {
            var utf8NoBom = new UTF8Encoding(false);
            using (var reader = new StreamReader(Console.OpenStandardInput(), utf8NoBom))
            using (var writer = new StreamWriter(Console.OpenStandardOutput(), utf8NoBom) { AutoFlush = true })
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    string reply = ProcessJsonRpcMessage(line, true);
                    if (!string.IsNullOrEmpty(reply))
                    {
                        writer.WriteLine(reply);
                    }
                }
            }
            return 0;
        }

        public static string ProcessJsonRpcMessage(string rawJson, bool allowRemoteGuiBridge)
        {
            object reqId = null;
            try
            {
                var req = JsonHelper.ParseObject(rawJson);
                req.TryGetValue("id", out reqId);
                string method = JsonHelper.GetString(req, "method", "");

                // Notifications (no "id") require no JSON-RPC response
                if (method.StartsWith("notifications/", StringComparison.OrdinalIgnoreCase) || reqId == null && string.IsNullOrEmpty(method))
                    return null;

                var @params = req.ContainsKey("params") ? req["params"] as IDictionary<string, object> : null;

                if (method == "initialize")
                {
                    string clientProto = JsonHelper.GetString(@params, "protocolVersion", "2024-11-05");
                    var result = new Dictionary<string, object>
                    {
                        { "protocolVersion", clientProto },
                        {
                            "capabilities", new Dictionary<string, object>
                            {
                                { "tools", new Dictionary<string, object>() }
                            }
                        },
                        {
                            "serverInfo", new Dictionary<string, object>
                            {
                                { "name", "fluxdown-mcp" },
                                { "version", FluxConfig.AppVersion }
                            }
                        }
                    };
                    return BuildResult(reqId, result);
                }

                if (method == "ping")
                {
                    return BuildResult(reqId, new Dictionary<string, object>());
                }

                if (method == "tools/list")
                {
                    return BuildResult(reqId, new Dictionary<string, object>
                    {
                        { "tools", GetToolsSchema() }
                    });
                }

                if (method == "tools/call")
                {
                    string toolName = JsonHelper.GetString(@params, "name", "");
                    var toolArgs = (@params != null && @params.ContainsKey("arguments") && @params["arguments"] is IDictionary<string, object>)
                        ? new Dictionary<string, object>((IDictionary<string, object>)@params["arguments"], StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

                    object payload = ExecuteTool(toolName, toolArgs, allowRemoteGuiBridge);
                    string textJson = JsonHelper.SerializeIndented(payload);
                    var callRes = new Dictionary<string, object>
                    {
                        { "isError", false },
                        {
                            "content", new object[]
                            {
                                new Dictionary<string, object>
                                {
                                    { "type", "text" },
                                    { "text", textJson }
                                }
                            }
                        }
                    };
                    return BuildResult(reqId, callRes);
                }

                return BuildError(reqId, -32601, "Method not found: " + method);
            }
            catch (Exception ex)
            {
                if (reqId != null)
                {
                    var errRes = new Dictionary<string, object>
                    {
                        { "isError", true },
                        {
                            "content", new object[]
                            {
                                new Dictionary<string, object>
                                {
                                    { "type", "text" },
                                    { "text", "Error: " + ex.Message }
                                }
                            }
                        }
                    };
                    return BuildResult(reqId, errRes);
                }
                return null;
            }
        }

        private static object ExecuteTool(string toolName, Dictionary<string, object> args, bool allowBridge)
        {
            bool useBridge = allowBridge && IsGuiDaemonAlive();

            switch (toolName)
            {
                case "fluxdown_download":
                    {
                        string url = JsonHelper.GetString(args, "url");
                        if (string.IsNullOrWhiteSpace(url))
                            throw new ArgumentException("Missing required parameter: url");

                        bool wait = JsonHelper.GetBool(args, "wait", true);
                        int timeoutMs = JsonHelper.GetInt(args, "timeout_ms", 600000);

                        if (useBridge)
                        {
                            args["source"] = "AI Agent";
                            args["wait"] = wait;
                            args["timeout_ms"] = timeoutMs;
                            return PostToBridge("/api/v1/tasks", args);
                        }

                        var opts = new DownloadOptions
                        {
                            Url = url,
                            SaveDir = JsonHelper.GetString(args, "save_dir"),
                            FileName = JsonHelper.GetString(args, "file_name"),
                            Referer = JsonHelper.GetString(args, "referer"),
                            Cookie = JsonHelper.GetString(args, "cookie"),
                            UserAgent = JsonHelper.GetString(args, "user_agent"),
                            Headers = JsonHelper.GetStringMap(args, "headers"),
                            MaxThreadsOverride = JsonHelper.GetInt(args, "max_threads", 0),
                            SourceTag = "AI Agent",
                            OverwriteExisting = JsonHelper.GetBool(args, "overwrite", true)
                        };
                        DownloadTaskItem item = DownloadEngine.StartNewTask(opts);
                        if (wait) item.WaitAsync(timeoutMs).GetAwaiter().GetResult();
                        return item.ToApiDictionary(wait);
                    }

                case "fluxdown_batch_download":
                    {
                        object urlsObj;
                        if (!args.TryGetValue("urls", out urlsObj) || !(urlsObj is IEnumerable))
                            throw new ArgumentException("Missing required array parameter: urls");

                        bool wait = JsonHelper.GetBool(args, "wait", true);
                        int timeoutMs = JsonHelper.GetInt(args, "timeout_ms", 900000);
                        string saveDir = JsonHelper.GetString(args, "save_dir");

                        if (useBridge)
                        {
                            args["source"] = "AI Agent";
                            args["wait"] = wait;
                            args["timeout_ms"] = timeoutMs;
                            return PostToBridge("/api/v1/tasks/batch", args);
                        }

                        var items = new List<DownloadTaskItem>();
                        foreach (object u in (IEnumerable)urlsObj)
                        {
                            if (u == null) continue;
                            items.Add(DownloadEngine.StartNewTask(new DownloadOptions
                            {
                                Url = u.ToString(),
                                SaveDir = saveDir,
                                SourceTag = "AI Agent"
                            }));
                        }
                        if (wait)
                        {
                            foreach (var it in items)
                                it.WaitAsync(timeoutMs).GetAwaiter().GetResult();
                        }
                        return new Dictionary<string, object>
                        {
                            { "count", items.Count },
                            { "tasks", items.Select(i => i.ToApiDictionary(wait)).ToArray() }
                        };
                    }

                case "fluxdown_list_tasks":
                    {
                        if (useBridge) return GetFromBridge("/api/v1/tasks");
                        return new Dictionary<string, object>
                        {
                            { "global_speed_bps", DownloadEngine.GlobalSpeed },
                            { "active_threads", DownloadEngine.ActiveThreadCount },
                            { "max_threads", FluxConfig.MaxThreads },
                            { "tasks", DownloadEngine.GetTasksSnapshot().Select(t => t.ToApiDictionary(false)).ToArray() }
                        };
                    }

                case "fluxdown_get_task":
                    {
                        int id = JsonHelper.GetInt(args, "id", -1);
                        if (useBridge) return GetFromBridge("/api/v1/tasks/" + id);
                        var t = DownloadEngine.GetTaskById(id);
                        if (t == null) throw new KeyNotFoundException("Task not found: " + id);
                        return t.ToApiDictionary(true);
                    }

                case "fluxdown_control_task":
                    {
                        int id = JsonHelper.GetInt(args, "id", -1);
                        string action = JsonHelper.GetString(args, "action", "cancel").ToLowerInvariant();
                        if (useBridge)
                        {
                            if (action == "remove") return DeleteFromBridge("/api/v1/tasks/" + id);
                            return PostToBridge("/api/v1/tasks/" + id + "/" + action, new Dictionary<string, object>());
                        }
                        var t = DownloadEngine.GetTaskById(id);
                        if (t == null) throw new KeyNotFoundException("Task not found: " + id);
                        if (action == "cancel") t.Cancel();
                        else if (action == "retry") t.Retry();
                        else if (action == "remove") DownloadEngine.RemoveTask(id);
                        return new Dictionary<string, object> { { "ok", true }, { "id", id }, { "action", action } };
                    }

                case "fluxdown_configure":
                    {
                        if (useBridge) return PostToBridge("/api/v1/config", args);
                        if (args.ContainsKey("max_threads"))
                            FluxConfig.MaxThreads = Math.Max(1, Math.Min(128, JsonHelper.GetInt(args, "max_threads", FluxConfig.MaxThreads)));
                        if (args.ContainsKey("default_save_dir"))
                            FluxConfig.DefaultSaveDir = JsonHelper.GetString(args, "default_save_dir", FluxConfig.DefaultSaveDir).TrimEnd('\\') + "\\";
                        if (args.ContainsKey("speed_limit_mbps"))
                            FluxConfig.SetSpeedLimitFromMbps( Convert.ToDouble(args["speed_limit_mbps"]) );
                        FluxConfig.Save();
                        return new Dictionary<string, object>
                        {
                            { "max_threads", FluxConfig.MaxThreads },
                            { "default_save_dir", FluxConfig.DefaultSaveDir },
                            { "speed_limit", FluxConfig.FormatSpeedLimitText() }
                        };
                    }

                default:
                    throw new ArgumentException("Unknown tool: " + toolName);
            }
        }

        private static bool IsGuiDaemonAlive()
        {
            try
            {
                using (var cts = new System.Threading.CancellationTokenSource(400))
                {
                    var resp = BridgeClient.GetAsync(FluxConfig.BaseUrl + "/api/v1/health", cts.Token).GetAwaiter().GetResult();
                    return resp.IsSuccessStatusCode;
                }
            }
            catch { return false; }
        }

        private static object GetFromBridge(string path)
        {
            string body = BridgeClient.GetStringAsync(FluxConfig.BaseUrl + path).GetAwaiter().GetResult();
            return JsonHelper.ParseObject(body);
        }

        private static object PostToBridge(string path, object payload)
        {
            var content = new StringContent(JsonHelper.Serialize(payload), Encoding.UTF8, "application/json");
            var resp = BridgeClient.PostAsync(FluxConfig.BaseUrl + path, content).GetAwaiter().GetResult();
            string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonHelper.ParseObject(body);
        }

        private static object DeleteFromBridge(string path)
        {
            var resp = BridgeClient.DeleteAsync(FluxConfig.BaseUrl + path).GetAwaiter().GetResult();
            string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonHelper.ParseObject(body);
        }

        private static object[] GetToolsSchema()
        {
            return new object[]
            {
                new Dictionary<string, object>
                {
                    { "name", "fluxdown_download" },
                    { "description", "Download a file at maximum speed using FluxDown's 64-thread dynamic work-stealing HTTP Range engine. Supports custom headers, cookies, referer, automatic filename extraction, and SHA-256 verification." },
                    {
                        "inputSchema", new Dictionary<string, object>
                        {
                            { "type", "object" },
                            { "required", new string[] { "url" } },
                            {
                                "properties", new Dictionary<string, object>
                                {
                                    { "url", Prop("string", "HTTP or HTTPS direct download URL") },
                                    { "save_dir", Prop("string", "Target directory path (optional, defaults to FluxDown download directory)") },
                                    { "file_name", Prop("string", "Custom output file name (optional, auto-detected from URL or Content-Disposition if omitted)") },
                                    { "referer", Prop("string", "Optional HTTP Referer header") },
                                    { "cookie", Prop("string", "Optional Cookie header for authenticated downloads") },
                                    { "max_threads", Prop("integer", "Optional max threads override (1-128)") },
                                    { "wait", Prop("boolean", "Wait for download completion and return SHA-256 hash (default: true)") }
                                }
                            }
                        }
                    }
                },
                new Dictionary<string, object>
                {
                    { "name", "fluxdown_batch_download" },
                    { "description", "Download multiple HTTP/HTTPS URLs concurrently using FluxDown's multi-threaded engine." },
                    {
                        "inputSchema", new Dictionary<string, object>
                        {
                            { "type", "object" },
                            { "required", new string[] { "urls" } },
                            {
                                "properties", new Dictionary<string, object>
                                {
                                    { "urls", new Dictionary<string, object> { { "type", "array" }, { "items", new Dictionary<string, object> { { "type", "string" } } }, { "description", "List of HTTP/HTTPS URLs to download" } } },
                                    { "save_dir", Prop("string", "Target directory path (optional)") },
                                    { "wait", Prop("boolean", "Wait until all downloads finish (default: true)") }
                                }
                            }
                        }
                    }
                },
                new Dictionary<string, object>
                {
                    { "name", "fluxdown_list_tasks" },
                    { "description", "List all active, completed, and failed download tasks with live progress, speed, and local file paths." },
                    { "inputSchema", new Dictionary<string, object> { { "type", "object" }, { "properties", new Dictionary<string, object>() } } }
                },
                new Dictionary<string, object>
                {
                    { "name", "fluxdown_get_task" },
                    { "description", "Get detailed status and SHA-256 checksum of a specific download task by ID." },
                    {
                        "inputSchema", new Dictionary<string, object>
                        {
                            { "type", "object" },
                            { "required", new string[] { "id" } },
                            { "properties", new Dictionary<string, object> { { "id", Prop("integer", "Task ID") } } }
                        }
                    }
                },
                new Dictionary<string, object>
                {
                    { "name", "fluxdown_control_task" },
                    { "description", "Cancel, retry, or remove a download task by ID." },
                    {
                        "inputSchema", new Dictionary<string, object>
                        {
                            { "type", "object" },
                            { "required", new string[] { "id", "action" } },
                            {
                                "properties", new Dictionary<string, object>
                                {
                                    { "id", Prop("integer", "Task ID") },
                                    { "action", new Dictionary<string, object> { { "type", "string" }, { "enum", new string[] { "cancel", "retry", "remove" } } } }
                                }
                            }
                        }
                    }
                },
                new Dictionary<string, object>
                {
                    { "name", "fluxdown_configure" },
                    { "description", "View or update FluxDown engine configuration (max_threads 1-128, default_save_dir, speed_limit_mbps)." },
                    {
                        "inputSchema", new Dictionary<string, object>
                        {
                            { "type", "object" },
                            {
                                "properties", new Dictionary<string, object>
                                {
                                    { "max_threads", Prop("integer", "Max concurrent threads (1-128)") },
                                    { "default_save_dir", Prop("string", "Default download save folder") },
                                    { "speed_limit_mbps", Prop("number", "Speed cap in MB/s (0 for unlimited)") }
                                }
                            }
                        }
                    }
                }
            };
        }

        private static Dictionary<string, object> Prop(string type, string desc)
        {
            return new Dictionary<string, object> { { "type", type }, { "description", desc } };
        }

        private static string BuildResult(object id, object result)
        {
            return JsonHelper.Serialize(new Dictionary<string, object>
            {
                { "jsonrpc", "2.0" },
                { "id", id },
                { "result", result }
            });
        }

        private static string BuildError(object id, int code, string message)
        {
            return JsonHelper.Serialize(new Dictionary<string, object>
            {
                { "jsonrpc", "2.0" },
                { "id", id },
                {
                    "error", new Dictionary<string, object>
                    {
                        { "code", code },
                        { "message", message }
                    }
                }
            });
        }
    }
}
