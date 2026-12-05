using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluxDown.Core;

namespace FluxDown.Server
{
    /// <summary>
    /// Zero-UAC loopback HTTP/1.1 server on 127.0.0.1:19820 using TcpListener (never touches http.sys URLACLs!).
    /// Serves:
    /// - Browser Extension Bridge (/api/v1/...) with full CORS + Access-Control-Allow-Private-Network
    /// - AI Agent REST API + OpenAPI 3.1.0 (/openapi.json)
    /// - Streamable HTTP MCP Endpoint (POST /mcp)
    /// - Single-instance IPC wakeup (/api/v1/window/show)
    /// </summary>
    public sealed class LocalApiServer : IDisposable
    {
        private TcpListener _listener;
        private volatile bool _running;
        public int BoundPort { get; private set; }
        public bool IsRunning { get { return _running; } }

        public event Action ShowWindowRequested;

        public bool Start(int port)
        {
            try
            {
                BoundPort = port;
                _listener = new TcpListener(IPAddress.Loopback, port);
                _listener.Start();
                _running = true;
                Task.Run(() => AcceptLoop());
                return true;
            }
            catch
            {
                _running = false;
                return false;
            }
        }

        private async Task AcceptLoop()
        {
            while (_running)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync();
                }
                catch
                {
                    break;
                }
                var unused = Task.Run(() => HandleClientAsync(client));
            }
        }

        private struct RouteResult
        {
            public int Status;
            public string ContentType;
            public string Body;
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 30000;
                    client.SendTimeout = 30000;
                    using (NetworkStream stream = client.GetStream())
                    {
                        string method, rawTarget;
                        Dictionary<string, string> headers;
                        string body = ReadHttpRequest(stream, out method, out rawTarget, out headers);
                        if (string.IsNullOrEmpty(method)) return;

                        if (string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
                        {
                            WriteHttpResponse(stream, 204, "No Content", "text/plain", new byte[0]);
                            return;
                        }

                        string path = rawTarget;
                        int qIdx = path.IndexOf('?');
                        if (qIdx >= 0) path = path.Substring(0, qIdx);

                        RouteResult rr = await RouteRequestAsync(method.ToUpperInvariant(), path, body);
                        byte[] bytes = string.IsNullOrEmpty(rr.Body) ? new byte[0] : Encoding.UTF8.GetBytes(rr.Body);
                        WriteHttpResponse(stream, rr.Status, StatusText(rr.Status), rr.ContentType, bytes);
                    }
                }
                catch
                {
                }
            }
        }

        private async Task<RouteResult> RouteRequestAsync(string method, string path, string body)
        {
            int status = 200;
            string contentType = "application/json; charset=utf-8";
            string respBody = await RouteRequestCoreAsync(method, path, body, code => { status = code; });
            return new RouteResult { Status = status, ContentType = contentType, Body = respBody };
        }

        private async Task<string> RouteRequestCoreAsync(string method, string path, string body, Action<int> setStatus)
        {
            try
            {
                if (path == "/" || path == "/api/v1/health")
                {
                    var tasks = DownloadEngine.GetTasksSnapshot();
                    return JsonHelper.SerializeIndented(new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "app", "FluxDown" },
                        { "version", FluxConfig.AppVersion },
                        { "port", BoundPort },
                        { "global_speed_bps", DownloadEngine.GlobalSpeed },
                        { "global_speed_human", ValidatorsAndUtils.FormatBytes(DownloadEngine.GlobalSpeed) + "/s" },
                        { "active_threads", DownloadEngine.ActiveThreadCount },
                        { "max_threads", FluxConfig.MaxThreads },
                        { "active_tasks", tasks.Count(t => t.State == TaskLoadState.Loading || t.State == TaskLoadState.Waiting) },
                        { "total_tasks", tasks.Count },
                        { "default_save_dir", FluxConfig.DefaultSaveDir }
                    });
                }

                if (path == "/openapi.json" && method == "GET")
                {
                    return BuildOpenApiJson();
                }

                if (path == "/mcp" && method == "POST")
                {
                    string mcpReply = await Task.Run(() => McpHandler.ProcessJsonRpcMessage(body, false));
                    if (string.IsNullOrEmpty(mcpReply))
                    {
                        setStatus(202);
                        return "";
                    }
                    return mcpReply;
                }

                if (path == "/api/v1/window/show" && method == "POST")
                {
                    var req = JsonHelper.ParseObject(body);
                    string protoUrl = JsonHelper.GetString(req, "protocol_url");
                    if (!string.IsNullOrWhiteSpace(protoUrl))
                    {
                        CliRunner.HandleProtocolUrlInRunningApp(protoUrl);
                    }
                    var ev = ShowWindowRequested;
                    if (ev != null) ev();
                    return JsonHelper.Serialize(new Dictionary<string, object> { { "ok", true } });
                }

                if (path == "/api/v1/tasks" && method == "GET")
                {
                    var list = DownloadEngine.GetTasksSnapshot().Select(t => t.ToApiDictionary(false)).ToArray();
                    return JsonHelper.SerializeIndented(new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "global_speed_bps", DownloadEngine.GlobalSpeed },
                        { "global_speed_human", ValidatorsAndUtils.FormatBytes(DownloadEngine.GlobalSpeed) + "/s" },
                        { "active_threads", DownloadEngine.ActiveThreadCount },
                        { "max_threads", FluxConfig.MaxThreads },
                        { "tasks", list }
                    });
                }

                if (path == "/api/v1/tasks" && method == "POST")
                {
                    var req = JsonHelper.ParseObject(body);
                    string url = JsonHelper.GetString(req, "url");
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        setStatus(400);
                        return JsonHelper.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", "Missing url" } });
                    }

                    bool wait = JsonHelper.GetBool(req, "wait", false);
                    int timeoutMs = JsonHelper.GetInt(req, "timeout_ms", 600000);
                    string source = JsonHelper.GetString(req, "source", "API 调用");

                    var opts = new DownloadOptions
                    {
                        Url = url,
                        SaveDir = JsonHelper.GetString(req, "save_dir"),
                        FileName = JsonHelper.GetString(req, "file_name"),
                        Referer = JsonHelper.GetString(req, "referer"),
                        Cookie = JsonHelper.GetString(req, "cookie"),
                        UserAgent = JsonHelper.GetString(req, "user_agent"),
                        Headers = JsonHelper.GetStringMap(req, "headers"),
                        MaxThreadsOverride = JsonHelper.GetInt(req, "max_threads", 0),
                        SourceTag = source,
                        OverwriteExisting = JsonHelper.GetBool(req, "overwrite", true)
                    };

                    DownloadTaskItem item = DownloadEngine.StartNewTask(opts);
                    if (JsonHelper.GetBool(req, "show_window", false))
                    {
                        var ev = ShowWindowRequested;
                        if (ev != null) ev();
                    }

                    if (wait)
                    {
                        await item.WaitAsync(timeoutMs);
                    }

                    var dict = item.ToApiDictionary(wait);
                    dict["ok"] = item.State != TaskLoadState.Failed;
                    return JsonHelper.SerializeIndented(dict);
                }

                if (path == "/api/v1/tasks/batch" && method == "POST")
                {
                    var req = JsonHelper.ParseObject(body);
                    object urlsObj;
                    if (!req.TryGetValue("urls", out urlsObj) || !(urlsObj is IEnumerable))
                    {
                        setStatus(400);
                        return JsonHelper.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", "Missing urls array" } });
                    }

                    string saveDir = JsonHelper.GetString(req, "save_dir");
                    string source = JsonHelper.GetString(req, "source", "AI Agent");
                    bool wait = JsonHelper.GetBool(req, "wait", false);
                    int timeoutMs = JsonHelper.GetInt(req, "timeout_ms", 900000);

                    var created = new List<DownloadTaskItem>();
                    foreach (object u in (IEnumerable)urlsObj)
                    {
                        if (u == null) continue;
                        created.Add(DownloadEngine.StartNewTask(new DownloadOptions
                        {
                            Url = u.ToString(),
                            SaveDir = saveDir,
                            SourceTag = source
                        }));
                    }

                    if (wait)
                    {
                        foreach (var it in created)
                            await it.WaitAsync(timeoutMs);
                    }

                    return JsonHelper.SerializeIndented(new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "count", created.Count },
                        { "tasks", created.Select(i => i.ToApiDictionary(wait)).ToArray() }
                    });
                }

                if (path.StartsWith("/api/v1/tasks/", StringComparison.OrdinalIgnoreCase))
                {
                    string rest = path.Substring("/api/v1/tasks/".Length).Trim('/');
                    string[] segs = rest.Split('/');
                    int id;
                    if (!int.TryParse(segs[0], out id))
                    {
                        setStatus(400);
                        return JsonHelper.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", "Invalid task id" } });
                    }

                    DownloadTaskItem item = DownloadEngine.GetTaskById(id);
                    if (item == null)
                    {
                        setStatus(404);
                        return JsonHelper.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", "Task not found" } });
                    }

                    if (segs.Length == 1 && method == "GET")
                    {
                        var d = item.ToApiDictionary(true);
                        d["ok"] = true;
                        return JsonHelper.SerializeIndented(d);
                    }
                    if (segs.Length == 1 && method == "DELETE")
                    {
                        DownloadEngine.RemoveTask(id);
                        return JsonHelper.Serialize(new Dictionary<string, object> { { "ok", true }, { "id", id } });
                    }
                    if (segs.Length == 2 && method == "POST")
                    {
                        string act = segs[1].ToLowerInvariant();
                        if (act == "cancel") item.Cancel();
                        else if (act == "retry") item.Retry();
                        else
                        {
                            setStatus(400);
                            return JsonHelper.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", "Unknown action" } });
                        }
                        var d = item.ToApiDictionary(false);
                        d["ok"] = true;
                        return JsonHelper.SerializeIndented(d);
                    }
                }

                if (path == "/api/v1/config")
                {
                    if (method == "POST")
                    {
                        var req = JsonHelper.ParseObject(body);
                        if (req.ContainsKey("max_threads"))
                            FluxConfig.MaxThreads = Math.Max(1, Math.Min(128, JsonHelper.GetInt(req, "max_threads", FluxConfig.MaxThreads)));
                        if (req.ContainsKey("default_save_dir"))
                            FluxConfig.DefaultSaveDir = JsonHelper.GetString(req, "default_save_dir", FluxConfig.DefaultSaveDir).TrimEnd('\\') + "\\";
                        if (req.ContainsKey("speed_limit_mbps") && req["speed_limit_mbps"] != null)
                            FluxConfig.SetSpeedLimitFromMbps(Convert.ToDouble(req["speed_limit_mbps"]));
                        FluxConfig.Save();
                    }

                    return JsonHelper.SerializeIndented(new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "max_threads", FluxConfig.MaxThreads },
                        { "default_save_dir", FluxConfig.DefaultSaveDir },
                        { "speed_limit", FluxConfig.FormatSpeedLimitText() },
                        { "port", BoundPort }
                    });
                }

                setStatus(404);
                return JsonHelper.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", "Endpoint not found: " + path } });
            }
            catch (Exception ex)
            {
                setStatus(500);
                return JsonHelper.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", ex.Message } });
            }
        }

        private static string ReadHttpRequest(NetworkStream stream, out string method, out string target, out Dictionary<string, string> headers)
        {
            method = null;
            target = null;
            headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var headerBytes = new List<byte>(1024);
            int b;
            while ((b = stream.ReadByte()) != -1)
            {
                headerBytes.Add((byte)b);
                int n = headerBytes.Count;
                if (n >= 4 &&
                    headerBytes[n - 4] == '\r' && headerBytes[n - 3] == '\n' &&
                    headerBytes[n - 2] == '\r' && headerBytes[n - 1] == '\n')
                {
                    break;
                }
                if (n > 65536) break;
            }

            if (headerBytes.Count == 0) return "";
            string headerText = Encoding.UTF8.GetString(headerBytes.ToArray());
            string[] lines = headerText.Split(new string[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return "";

            string[] first = lines[0].Split(' ');
            if (first.Length < 2) return "";
            method = first[0];
            target = first[1];

            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                    headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
            }

            int contentLength = 0;
            string clStr;
            if (headers.TryGetValue("Content-Length", out clStr))
                int.TryParse(clStr, out contentLength);

            if (contentLength <= 0) return "";
            byte[] bodyBuf = new byte[contentLength];
            int totalRead = 0;
            while (totalRead < contentLength)
            {
                int r = stream.Read(bodyBuf, totalRead, contentLength - totalRead);
                if (r <= 0) break;
                totalRead += r;
            }
            return Encoding.UTF8.GetString(bodyBuf, 0, totalRead);
        }

        private static void WriteHttpResponse(NetworkStream stream, int code, string reason, string contentType, byte[] body)
        {
            var sb = new StringBuilder();
            sb.AppendFormat("HTTP/1.1 {0} {1}\r\n", code, reason);
            sb.AppendFormat("Content-Type: {0}\r\n", contentType);
            sb.AppendFormat("Content-Length: {0}\r\n", body.Length);
            sb.Append("Access-Control-Allow-Origin: *\r\n");
            sb.Append("Access-Control-Allow-Methods: GET, POST, DELETE, OPTIONS\r\n");
            sb.Append("Access-Control-Allow-Headers: Content-Type, Authorization, X-FluxDown-Client, Mcp-Session-Id\r\n");
            sb.Append("Access-Control-Allow-Private-Network: true\r\n");
            sb.Append("Connection: close\r\n\r\n");

            byte[] hdr = Encoding.ASCII.GetBytes(sb.ToString());
            stream.Write(hdr, 0, hdr.Length);
            if (body.Length > 0)
                stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        private static string StatusText(int code)
        {
            switch (code)
            {
                case 200: return "OK";
                case 202: return "Accepted";
                case 204: return "No Content";
                case 400: return "Bad Request";
                case 404: return "Not Found";
                default: return "Internal Server Error";
            }
        }

        private string BuildOpenApiJson()
        {
            var spec = new Dictionary<string, object>
            {
                { "openapi", "3.1.0" },
                {
                    "info", new Dictionary<string, object>
                    {
                        { "title", "FluxDown High-Speed Download Engine API" },
                        { "version", FluxConfig.AppVersion },
                        { "description", "Local REST & MCP API for browser extensions and AI Agents to control FluxDown's 64-thread work-stealing downloader." }
                    }
                },
                {
                    "servers", new object[]
                    {
                        new Dictionary<string, object> { { "url", "http://127.0.0.1:" + BoundPort } }
                    }
                },
                {
                    "paths", new Dictionary<string, object>
                    {
                        { "/api/v1/health", new Dictionary<string, object> { { "get", new Dictionary<string, object> { { "summary", "Get engine health and live speed stats" } } } } },
                        { "/api/v1/tasks", new Dictionary<string, object> { { "get", new Dictionary<string, object> { { "summary", "List all download tasks" } } }, { "post", new Dictionary<string, object> { { "summary", "Create a new multi-threaded download task (pass wait=true to await completion + SHA256)" } } } } },
                        { "/api/v1/tasks/batch", new Dictionary<string, object> { { "post", new Dictionary<string, object> { { "summary", "Batch download multiple URLs concurrently" } } } } },
                        { "/api/v1/tasks/{id}", new Dictionary<string, object> { { "get", new Dictionary<string, object> { { "summary", "Get task status and SHA256" } } }, { "delete", new Dictionary<string, object> { { "summary", "Remove task" } } } } },
                        { "/mcp", new Dictionary<string, object> { { "post", new Dictionary<string, object> { { "summary", "Model Context Protocol (Streamable HTTP JSON-RPC 2.0)" } } } } }
                    }
                }
            };
            return JsonHelper.SerializeIndented(spec);
        }

        public void Dispose()
        {
            _running = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
        }
    }
}
