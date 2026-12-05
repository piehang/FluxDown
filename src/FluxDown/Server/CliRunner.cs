using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using FluxDown.Core;

namespace FluxDown.Server
{
    public static class CliRunner
    {
        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int dwProcessId);
        private const int ATTACH_PARENT_PROCESS = -1;

        public static bool IsCliInvocation(string[] args)
        {
            if (args == null || args.Length == 0) return false;
            string first = args[0].ToLowerInvariant();
            return first == "get" || first == "download" || first == "status" ||
                   first == "list" || first == "cancel" || first == "config" ||
                   first == "--help" || first == "-h" || first == "--version" || first == "-v";
        }

        public static bool IsMcpInvocation(string[] args)
        {
            if (args == null || args.Length == 0) return false;
            return string.Equals(args[0], "--mcp", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(args[0], "mcp", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsProtocolInvocation(string[] args, out string protocolUrl)
        {
            protocolUrl = null;
            if (args == null || args.Length == 0) return false;
            foreach (string a in args)
            {
                if (a != null && a.StartsWith("fluxdown://", StringComparison.OrdinalIgnoreCase))
                {
                    protocolUrl = a;
                    return true;
                }
            }
            return false;
        }

        public static DownloadOptions ParseProtocolUrl(string protoUrl)
        {
            try
            {
                Uri uri = new Uri(protoUrl);
                string query = uri.Query.TrimStart('?');
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string pair in query.Split(new char[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = pair.IndexOf('=');
                    if (eq > 0)
                    {
                        string k = Uri.UnescapeDataString(pair.Substring(0, eq));
                        string v = Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
                        map[k] = v;
                    }
                }

                string targetUrl;
                if (!map.TryGetValue("url", out targetUrl) || string.IsNullOrWhiteSpace(targetUrl))
                    return null;

                var opts = new DownloadOptions
                {
                    Url = targetUrl,
                    SourceTag = "浏览器接管"
                };
                string fn;
                if (map.TryGetValue("filename", out fn) && !string.IsNullOrWhiteSpace(fn))
                {
                    opts.FileName = fn;
                    opts.FileNameLocked = true;
                }
                string dir;
                if (map.TryGetValue("dir", out dir) && !string.IsNullOrWhiteSpace(dir))
                    opts.SaveDir = dir;
                string referer;
                if (map.TryGetValue("referer", out referer))
                    opts.Referer = referer;
                string cookie;
                if (map.TryGetValue("cookie", out cookie))
                    opts.Cookie = cookie;
                return opts;
            }
            catch
            {
                return null;
            }
        }

        public static void HandleProtocolUrlInRunningApp(string protoUrl)
        {
            DownloadOptions opts = ParseProtocolUrl(protoUrl);
            if (opts != null)
            {
                try { DownloadEngine.StartNewTask(opts); } catch { }
            }
        }

        public static bool TryForwardToRunningInstance(string protoUrl = null)
        {
            try
            {
                using (var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(500) })
                {
                    var payload = new Dictionary<string, object>();
                    if (!string.IsNullOrEmpty(protoUrl))
                        payload["protocol_url"] = protoUrl;
                    var content = new StringContent(JsonHelper.Serialize(payload), Encoding.UTF8, "application/json");
                    var resp = client.PostAsync(FluxConfig.BaseUrl + "/api/v1/window/show", content).GetAwaiter().GetResult();
                    return resp.IsSuccessStatusCode;
                }
            }
            catch
            {
                return false;
            }
        }

        public static int RunCli(string[] args)
        {
            if (!Console.IsOutputRedirected)
            {
                AttachConsole(ATTACH_PARENT_PROCESS);
            }
            var utf8 = new UTF8Encoding(false);
            using (var stdout = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true })
            {
                string cmd = args[0].ToLowerInvariant();
                bool jsonMode = false;
                foreach (string a in args)
                {
                    if (string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase))
                        jsonMode = true;
                }

                try
                {
                    if (cmd == "--help" || cmd == "-h")
                    {
                        stdout.WriteLine("FluxDown v" + FluxConfig.AppVersion + " - High-Speed Multi-Threaded Downloader (GUI + Browser + AI Agent MCP/CLI)");
                        stdout.WriteLine("Usage:");
                        stdout.WriteLine("  FluxDown.exe                                        Launch modern desktop UI");
                        stdout.WriteLine("  FluxDown.exe --mcp                                  Run MCP Server over stdio for AI Agents");
                        stdout.WriteLine("  FluxDown.exe get <url> [--dir <path>] [--name <fn>] [--wait] [--json]");
                        stdout.WriteLine("  FluxDown.exe status [--json]                        Query running daemon tasks");
                        stdout.WriteLine("  FluxDown.exe cancel <id>                            Cancel task by ID");
                        return 0;
                    }

                    if (cmd == "--version" || cmd == "-v")
                    {
                        stdout.WriteLine(FluxConfig.AppVersion);
                        return 0;
                    }

                    if (cmd == "get" || cmd == "download")
                    {
                        if (args.Length < 2)
                            throw new ArgumentException("Missing URL. Example: FluxDown.exe get https://example.com/file.zip --wait --json");

                        string url = null;
                        string dir = null;
                        string name = null;
                        string referer = null;
                        string cookie = null;
                        int threads = 0;
                        bool wait = false;
                        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                        for (int i = 1; i < args.Length; i++)
                        {
                            string a = args[i];
                            if ((a == "--dir" || a == "-o" || a == "-d") && i + 1 < args.Length) dir = args[++i];
                            else if ((a == "--name" || a == "-n") && i + 1 < args.Length) name = args[++i];
                            else if (a == "--referer" && i + 1 < args.Length) referer = args[++i];
                            else if (a == "--cookie" && i + 1 < args.Length) cookie = args[++i];
                            else if ((a == "--threads" || a == "-t") && i + 1 < args.Length) int.TryParse(args[++i], out threads);
                            else if ((a == "--header" || a == "-H") && i + 1 < args.Length)
                            {
                                string hv = args[++i];
                                int c = hv.IndexOf(':');
                                if (c > 0) headers[hv.Substring(0, c).Trim()] = hv.Substring(c + 1).Trim();
                            }
                            else if (a == "--wait" || a == "-w") wait = true;
                            else if (a == "--json") jsonMode = true;
                            else if (url == null && !a.StartsWith("-")) url = a;
                        }

                        // If GUI daemon is online, dispatch to it so user sees task in GUI; otherwise run directly in-process!
                        Dictionary<string, object> resultDict = null;
                        try
                        {
                            using (var hc = new HttpClient { Timeout = TimeSpan.FromMinutes(30) })
                            {
                                var check = hc.GetAsync(FluxConfig.BaseUrl + "/api/v1/health").GetAwaiter().GetResult();
                                if (check.IsSuccessStatusCode)
                                {
                                    var reqObj = new Dictionary<string, object>
                                    {
                                        { "url", url },
                                        { "save_dir", dir },
                                        { "file_name", name },
                                        { "referer", referer },
                                        { "cookie", cookie },
                                        { "headers", headers },
                                        { "max_threads", threads },
                                        { "source", "CLI 命令" },
                                        { "wait", wait }
                                    };
                                    var resp = hc.PostAsync(
                                        FluxConfig.BaseUrl + "/api/v1/tasks",
                                        new StringContent(JsonHelper.Serialize(reqObj), utf8, "application/json")).GetAwaiter().GetResult();
                                    resultDict = JsonHelper.ParseObject(resp.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                                }
                            }
                        }
                        catch { }

                        if (resultDict == null)
                        {
                            // Run headlessly in current CLI process (always wait so process doesn't exit before finishing!)
                            var item = DownloadEngine.StartNewTask(new DownloadOptions
                            {
                                Url = url,
                                SaveDir = dir,
                                FileName = name,
                                Referer = referer,
                                Cookie = cookie,
                                Headers = headers,
                                MaxThreadsOverride = threads,
                                SourceTag = "CLI 命令"
                            });
                            item.WaitAsync().GetAwaiter().GetResult();
                            resultDict = item.ToApiDictionary(true);
                            resultDict["ok"] = item.State == TaskLoadState.Finished;
                        }

                        if (jsonMode)
                        {
                            stdout.WriteLine(JsonHelper.SerializeIndented(resultDict));
                        }
                        else
                        {
                            stdout.WriteLine(string.Format("[{0}] {1} -> {2}",
                                JsonHelper.GetString(resultDict, "state"),
                                JsonHelper.GetString(resultDict, "file_name"),
                                JsonHelper.GetString(resultDict, "local_path")));
                            string sha = JsonHelper.GetString(resultDict, "sha256");
                            if (!string.IsNullOrEmpty(sha))
                                stdout.WriteLine("SHA256: " + sha);
                        }
                        return JsonHelper.GetBool(resultDict, "ok", true) ? 0 : 1;
                    }

                    if (cmd == "status" || cmd == "list")
                    {
                        using (var hc = new HttpClient { Timeout = TimeSpan.FromSeconds(3) })
                        {
                            string raw = hc.GetStringAsync(FluxConfig.BaseUrl + "/api/v1/tasks").GetAwaiter().GetResult();
                            stdout.WriteLine(raw);
                            return 0;
                        }
                    }

                    if (cmd == "cancel" && args.Length >= 2)
                    {
                        using (var hc = new HttpClient { Timeout = TimeSpan.FromSeconds(3) })
                        {
                            var resp = hc.PostAsync(FluxConfig.BaseUrl + "/api/v1/tasks/" + args[1] + "/cancel", new StringContent("{}")).GetAwaiter().GetResult();
                            stdout.WriteLine(resp.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                            return 0;
                        }
                    }

                    throw new ArgumentException("Unknown command: " + cmd);
                }
                catch (Exception ex)
                {
                    if (jsonMode)
                        stdout.WriteLine(JsonHelper.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", ex.Message } }));
                    else
                        stdout.WriteLine("Error: " + ex.Message);
                    return 1;
                }
            }
        }
    }
}
