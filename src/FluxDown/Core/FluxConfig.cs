using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using Microsoft.Win32;

namespace FluxDown.Core
{
    public static class FluxConfig
    {
        public const string AppVersion = "2.2.0";
        public const int DefaultPort = 19820;

        private static readonly object SyncRoot = new object();
        public static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FluxDown");
        private static readonly string ConfigFilePath = Path.Combine(DataDir, "config.json");

        public static string DefaultSaveDir { get; set; }
        public static int MaxThreads { get; set; }
        public static int SpeedLimitSlider { get; set; } // 0..42 (42 = unlimited)
        public static int ServerPort { get; set; }
        public static bool MinimizeToTray { get; set; }
        public static bool SoundOnComplete { get; set; }
        public static string CustomUserAgent { get; set; }

        static FluxConfig()
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string dlFolder = Path.Combine(userProfile, "Downloads", "FluxDown");
            DefaultSaveDir = dlFolder + "\\";
            MaxThreads = 64;
            SpeedLimitSlider = 42;
            ServerPort = DefaultPort;
            MinimizeToTray = true;
            SoundOnComplete = true;
            CustomUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36 FluxDown/2.1";
            Load();
        }

        public static string ExePath
        {
            get { return Assembly.GetExecutingAssembly().Location; }
        }

        public static string BaseUrl
        {
            get { return "http://127.0.0.1:" + ServerPort; }
        }

        public static long GetSpeedLimitBytesPerSec()
        {
            int v = SpeedLimitSlider;
            if (v <= 14) return (long)Math.Round((v + 1) * 0.1 * 1024.0 * 1024.0);
            if (v <= 31) return (long)Math.Round((v - 11) * 0.5 * 1024.0 * 1024.0);
            if (v <= 41) return (long)(v - 21) * 1024L * 1024L;
            return -1L;
        }

        public static void SetSpeedLimitFromMbps(double mbps)
        {
            if (mbps <= 0) { SpeedLimitSlider = 42; return; }
            if (mbps <= 1.5) SpeedLimitSlider = Math.Max(0, Math.Min(14, (int)Math.Round(mbps * 10) - 1));
            else if (mbps <= 10.0) SpeedLimitSlider = Math.Max(15, Math.Min(31, (int)Math.Round(mbps * 2) + 11));
            else if (mbps <= 20.0) SpeedLimitSlider = Math.Max(32, Math.Min(41, (int)Math.Round(mbps) + 21));
            else SpeedLimitSlider = 42;
        }

        public static string FormatSpeedLimitText()
        {
            long bytes = GetSpeedLimitBytesPerSec();
            if (bytes <= 0) return "无限制";
            double mb = bytes / (1024.0 * 1024.0);
            return SpeedLimitSlider <= 31 ? (mb.ToString("0.0") + " MB/s") : (mb.ToString("0") + " MB/s");
        }

        public static void Load()
        {
            lock (SyncRoot)
            {
                try
                {
                    if (!File.Exists(ConfigFilePath)) return;
                    string json = File.ReadAllText(ConfigFilePath, Encoding.UTF8);
                    var d = JsonHelper.ParseObject(json);
                    string saveDir = JsonHelper.GetString(d, "default_save_dir", DefaultSaveDir);
                    if (!string.IsNullOrWhiteSpace(saveDir))
                        DefaultSaveDir = saveDir.Replace('/', '\\').TrimEnd('\\') + "\\";

                    MaxThreads = Math.Max(1, Math.Min(128, JsonHelper.GetInt(d, "max_threads", MaxThreads)));
                    SpeedLimitSlider = Math.Max(0, Math.Min(42, JsonHelper.GetInt(d, "speed_limit_slider", SpeedLimitSlider)));
                    ServerPort = Math.Max(1024, Math.Min(65535, JsonHelper.GetInt(d, "server_port", ServerPort)));
                    MinimizeToTray = JsonHelper.GetBool(d, "minimize_to_tray", MinimizeToTray);
                    SoundOnComplete = JsonHelper.GetBool(d, "sound_on_complete", SoundOnComplete);
                    string ua = JsonHelper.GetString(d, "custom_user_agent", CustomUserAgent);
                    if (!string.IsNullOrWhiteSpace(ua)) CustomUserAgent = ua;
                }
                catch { }
            }
        }

        public static void Save()
        {
            lock (SyncRoot)
            {
                try
                {
                    Directory.CreateDirectory(DataDir);
                    var d = new Dictionary<string, object>
                    {
                        { "default_save_dir", DefaultSaveDir },
                        { "max_threads", MaxThreads },
                        { "speed_limit_slider", SpeedLimitSlider },
                        { "server_port", ServerPort },
                        { "minimize_to_tray", MinimizeToTray },
                        { "sound_on_complete", SoundOnComplete },
                        { "custom_user_agent", CustomUserAgent }
                    };
                    File.WriteAllText(ConfigFilePath, JsonHelper.SerializeIndented(d), Encoding.UTF8);
                }
                catch { }
            }
        }

        /// <summary>
        /// Registers fluxdown:// custom URL protocol in HKCU (no UAC admin required!)
        /// </summary>
        public static bool RegisterUrlProtocol(string exePath = null)
        {
            try
            {
                string targetExe = string.IsNullOrWhiteSpace(exePath) ? ExePath : exePath;
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\fluxdown"))
                {
                    if (key == null) return false;
                    key.SetValue("", "URL:FluxDown Download Protocol");
                    key.SetValue("URL Protocol", "");
                    using (RegistryKey iconKey = key.CreateSubKey("DefaultIcon"))
                    {
                        if (iconKey != null) iconKey.SetValue("", "\"" + targetExe + "\",0");
                    }
                    using (RegistryKey cmdKey = key.CreateSubKey(@"shell\open\command"))
                    {
                        if (cmdKey != null) cmdKey.SetValue("", "\"" + targetExe + "\" \"%1\"");
                    }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool IsUrlProtocolRegistered()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\fluxdown\shell\open\command"))
                {
                    if (key == null) return false;
                    string val = (key.GetValue("") ?? "").ToString();
                    return val.IndexOf("FluxDown", StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Registers FluxDown MCP server into ~/.gemini/config/mcp_config.json (preserving existing servers)
        /// and writes ~/.gemini/config/skills/fluxdown/SKILL.md so AI Agents discover and call it natively.
        /// </summary>
        public static string RegisterAgentIntegration(string exePath = null)
        {
            string targetExe = string.IsNullOrWhiteSpace(exePath) ? ExePath : exePath;
            string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string geminiConfigDir = Path.Combine(userHome, ".gemini", "config");
            Directory.CreateDirectory(geminiConfigDir);

            string mcpConfigPath = Path.Combine(geminiConfigDir, "mcp_config.json");
            Dictionary<string, object> root = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(mcpConfigPath))
            {
                try { root = JsonHelper.ParseObject(File.ReadAllText(mcpConfigPath, Encoding.UTF8)); }
                catch { root = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase); }
            }

            Dictionary<string, object> mcpServers = null;
            object existingObj;
            if (root.TryGetValue("mcpServers", out existingObj) && existingObj is IDictionary<string, object>)
            {
                mcpServers = new Dictionary<string, object>((IDictionary<string, object>)existingObj, StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                mcpServers = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            }

            mcpServers["fluxdown"] = new Dictionary<string, object>
            {
                { "command", targetExe },
                { "args", new string[] { "--mcp" } }
            };
            root["mcpServers"] = mcpServers;

            File.WriteAllText(mcpConfigPath, JsonHelper.SerializeIndented(root), new UTF8Encoding(false));

            // Also install global skill guide for AI Agents
            string skillDir = Path.Combine(geminiConfigDir, "skills", "fluxdown");
            Directory.CreateDirectory(skillDir);
            string skillMd = BuildAgentSkillMarkdown(targetExe);
            File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), skillMd, new UTF8Encoding(false));

            return mcpConfigPath;
        }

        public static bool IsAgentMcpRegistered()
        {
            try
            {
                string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string mcpConfigPath = Path.Combine(userHome, ".gemini", "config", "mcp_config.json");
                if (!File.Exists(mcpConfigPath)) return false;
                var root = JsonHelper.ParseObject(File.ReadAllText(mcpConfigPath, Encoding.UTF8));
                object servers;
                if (root.TryGetValue("mcpServers", out servers) && servers is IDictionary<string, object>)
                {
                    return ((IDictionary<string, object>)servers).ContainsKey("fluxdown");
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        public static string GetMcpSnippetJson(string exePath = null)
        {
            string targetExe = string.IsNullOrWhiteSpace(exePath) ? ExePath : exePath;
            var obj = new Dictionary<string, object>
            {
                {
                    "mcpServers", new Dictionary<string, object>
                    {
                        {
                            "fluxdown", new Dictionary<string, object>
                            {
                                { "command", targetExe },
                                { "args", new string[] { "--mcp" } }
                            }
                        }
                    }
                }
            };
            return JsonHelper.SerializeIndented(obj);
        }

        public static string BuildAgentSkillMarkdown(string exePath)
        {
            return "---\n" +
                   "name: fluxdown\n" +
                   "description: Use FluxDown high-speed 64-thread dynamic work-stealing downloader via MCP tools, HTTP REST API (127.0.0.1:19820), or CLI whenever downloading large files, releases, datasets, installers, or batch URLs.\n" +
                   "---\n\n" +
                   "# FluxDown AI Agent Integration\n\n" +
                   "FluxDown provides three native ways for AI Agents to trigger high-speed multi-threaded downloads:\n\n" +
                   "## 1. MCP Tools (Preferred when `fluxdown` MCP server is active)\n" +
                   "- `fluxdown_download`: `{ \"url\": \"https://...\", \"save_dir\": \"...\", \"file_name\": \"...\", \"wait\": true }`\n" +
                   "- `fluxdown_batch_download`: `{ \"urls\": [\"https://...\"], \"save_dir\": \"...\", \"wait\": true }`\n" +
                   "- `fluxdown_list_tasks` / `fluxdown_get_task` / `fluxdown_control_task`\n\n" +
                   "## 2. CLI Mode (`--json` structured output)\n" +
                   "```powershell\n" +
                   "& \"" + exePath + "\" get \"https://example.com/archive.zip\" --dir \"C:\\Downloads\" --wait --json\n" +
                   "```\n\n" +
                   "## 3. Local HTTP REST API (`http://127.0.0.1:19820/api/v1`)\n" +
                   "- `POST http://127.0.0.1:19820/api/v1/tasks` with JSON `{ \"url\": \"https://...\", \"save_dir\": \"...\", \"wait\": true }`\n" +
                   "- `GET  http://127.0.0.1:19820/api/v1/tasks`\n" +
                   "- `GET  http://127.0.0.1:19820/openapi.json`\n";
        }
    }
}
