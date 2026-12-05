using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace FluxDownUninstaller
{
    static class Program
    {
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd, uint Msg, UIntPtr wParam, string lParam,
            uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

        [STAThread]
        static int Main(string[] args)
        {
            bool silent = args != null && args.Any(a => string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase));
            string installDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');

            if (!silent)
            {
                Application.EnableVisualStyles();
                var res = MessageBox.Show(
                    "确定要彻底卸载 FluxDown 极速流下载器吗？\n\n将移除：\n• 程序主文件与浏览器扩展目录\n• 桌面与开始菜单快捷方式\n• fluxdown:// 浏览器协议与用户 PATH\n• AI Agent MCP 注册项（已下载的文件将被保留）",
                    "卸载 FluxDown 极速流下载器",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (res != DialogResult.Yes) return 0;
            }

            try
            {
                // 1. Stop running FluxDown processes
                foreach (Process p in Process.GetProcessesByName("FluxDown"))
                {
                    try
                    {
                        p.Kill();
                        p.WaitForExit(3000);
                    }
                    catch { }
                }

                // 2. Remove URL Protocol, Run, and Uninstall registry keys
                SafeDeleteSubKeyTree(Registry.CurrentUser, @"Software\Classes\fluxdown");
                SafeDeleteSubKeyTree(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall\FluxDown");
                try
                {
                    using (RegistryKey runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    {
                        if (runKey != null) runKey.DeleteValue("FluxDown", false);
                    }
                }
                catch { }

                // 3. Remove from User PATH
                RemoveFromUserPath(installDir);

                // 4. Clean MCP config entry (preserve all other servers!) and Agent Skill
                CleanAgentMcpEntry();

                // 5. Remove Desktop & Start Menu shortcuts
                try
                {
                    string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "FluxDown 极速流下载器.lnk");
                    if (File.Exists(desktopLnk)) File.Delete(desktopLnk);
                }
                catch { }

                try
                {
                    string startMenuDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "FluxDown");
                    if (Directory.Exists(startMenuDir)) Directory.Delete(startMenuDir, true);
                }
                catch { }

                // 6. Schedule self-delete of installDir after this process exits
                if (File.Exists(Path.Combine(installDir, "FluxDown.exe")) || File.Exists(Path.Combine(installDir, "Uninstall.exe")))
                {
                    string cmdArgs = string.Format("/C timeout /t 1 /nobreak >nul & rmdir /S /Q \"{0}\"", installDir);
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = cmdArgs,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                }

                if (!silent)
                {
                    MessageBox.Show("FluxDown 极速流下载器已卸载完成！您已下载的文件完好保留。", "卸载完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return 0;
            }
            catch (Exception ex)
            {
                if (!silent)
                    MessageBox.Show("卸载过程中出现错误：\n" + ex.Message, "卸载失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        private static void SafeDeleteSubKeyTree(RegistryKey root, string subKey)
        {
            try { root.DeleteSubKeyTree(subKey, false); } catch { }
        }

        private static void RemoveFromUserPath(string targetDir)
        {
            try
            {
                using (RegistryKey env = Registry.CurrentUser.OpenSubKey("Environment", true))
                {
                    if (env == null) return;
                    string cur = (env.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) ?? "").ToString();
                    var parts = cur.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                                   .Where(p => !string.Equals(p.Trim().TrimEnd('\\'), targetDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                                   .ToList();
                    env.SetValue("Path", string.Join(";", parts), RegistryValueKind.ExpandString);
                }
                UIntPtr res;
                SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, UIntPtr.Zero, "Environment", 0x0002, 1000, out res);
            }
            catch { }
        }

        private static void CleanAgentMcpEntry()
        {
            try
            {
                string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string mcpPath = Path.Combine(userHome, ".gemini", "config", "mcp_config.json");
                if (File.Exists(mcpPath))
                {
                    var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                    var root = js.DeserializeObject(File.ReadAllText(mcpPath, Encoding.UTF8)) as Dictionary<string, object>;
                    if (root != null && root.ContainsKey("mcpServers") && root["mcpServers"] is Dictionary<string, object>)
                    {
                        var servers = (Dictionary<string, object>)root["mcpServers"];
                        if (servers.Remove("fluxdown"))
                        {
                            File.WriteAllText(mcpPath, js.Serialize(root), new UTF8Encoding(false));
                        }
                    }
                }
                string skillDir = Path.Combine(userHome, ".gemini", "config", "skills", "fluxdown");
                if (Directory.Exists(skillDir)) Directory.Delete(skillDir, true);
            }
            catch { }
        }
    }
}
