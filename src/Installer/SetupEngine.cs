using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace FluxDownSetup
{
    public sealed class SetupOptions
    {
        public string InstallDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "FluxDown");
        public bool CreateDesktopShortcut = true;
        public bool CreateStartMenuShortcut = true;
        public bool RegisterUrlProtocol = true;
        public bool AddToUserPath = true;
        public bool RegisterAgentMcp = true;
        public bool AutoStartTray = false;
        public bool RegisterAddRemovePrograms = true;
    }

    public static class SetupEngine
    {
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd, uint Msg, UIntPtr wParam, string lParam,
            uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

        public static void ExecuteInstall(SetupOptions opts, Action<int, string> onProgress)
        {
            Action<int, string> report = (pct, msg) =>
            {
                if (onProgress != null) onProgress(pct, msg);
            };

            string installDir = opts.InstallDir.Replace('/', '\\').TrimEnd('\\');
            string mainExe = Path.Combine(installDir, "FluxDown.exe");
            string uninstExe = Path.Combine(installDir, "Uninstall.exe");

            report(10, "正在检查运行中的 FluxDown 进程...");
            foreach (Process p in Process.GetProcessesByName("FluxDown"))
            {
                try
                {
                    p.Kill();
                    p.WaitForExit(3000);
                }
                catch { }
            }

            report(25, "正在解压核心程序与 Chrome / Edge 扩展组件...");
            Directory.CreateDirectory(installDir);
            using (Stream zipStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("FluxDownSetup.Payload.zip"))
            {
                if (zipStream == null)
                    throw new InvalidOperationException("安装包内嵌资源 Payload.zip 缺失！");

                using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Read))
                {
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        string rel = entry.FullName.Replace('/', '\\').TrimStart('\\');
                        if (string.IsNullOrEmpty(rel)) continue;
                        string dest = Path.Combine(installDir, rel);
                        if (entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\"))
                        {
                            Directory.CreateDirectory(dest);
                            continue;
                        }
                        string parent = Path.GetDirectoryName(dest);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                        using (Stream es = entry.Open())
                        using (var fs = new FileStream(dest, FileMode.Create, FileAccess.Write))
                        {
                            es.CopyTo(fs);
                        }
                    }
                }
            }

            if (opts.RegisterUrlProtocol)
            {
                report(50, "正在注册浏览器唤醒协议 fluxdown:// ...");
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\fluxdown"))
                {
                    if (key != null)
                    {
                        key.SetValue("", "URL:FluxDown Download Protocol");
                        key.SetValue("URL Protocol", "");
                        using (RegistryKey ik = key.CreateSubKey("DefaultIcon"))
                            if (ik != null) ik.SetValue("", "\"" + mainExe + "\",0");
                        using (RegistryKey ck = key.CreateSubKey(@"shell\open\command"))
                            if (ck != null) ck.SetValue("", "\"" + mainExe + "\" \"%1\"");
                    }
                }
            }

            if (opts.AddToUserPath)
            {
                report(62, "正在将 FluxDown 添加至用户 PATH 环境变量...");
                AddToUserPath(installDir);
            }

            if (opts.RegisterAgentMcp)
            {
                report(72, "正在向 AI Agent 注册 MCP 服务与全局 Skill...");
                RegisterAgentMcp(mainExe);
            }

            if (opts.CreateDesktopShortcut)
            {
                report(80, "正在创建桌面快捷方式...");
                string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                CreateShortcut(Path.Combine(desk, "FluxDown 极速流下载器.lnk"), mainExe, "", installDir, "FluxDown 64 线程高速下载器");
            }

            if (opts.CreateStartMenuShortcut)
            {
                report(86, "正在创建开始菜单快捷方式...");
                string smDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "FluxDown");
                Directory.CreateDirectory(smDir);
                CreateShortcut(Path.Combine(smDir, "FluxDown 极速流下载器.lnk"), mainExe, "", installDir, "FluxDown 64 线程高速下载器");
                CreateShortcut(Path.Combine(smDir, "卸载 FluxDown.lnk"), uninstExe, "", installDir, "卸载 FluxDown 极速流下载器");
            }

            if (opts.AutoStartTray)
            {
                report(91, "正在配置开机静默托盘自启...");
                using (RegistryKey rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (rk != null) rk.SetValue("FluxDown", "\"" + mainExe + "\" --tray");
                }
            }

            if (opts.RegisterAddRemovePrograms)
            {
                report(95, "正在写入 Windows「应用和功能」卸载信息...");
                using (RegistryKey uk = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\FluxDown"))
                {
                    if (uk != null)
                    {
                        uk.SetValue("DisplayName", "FluxDown 极速流下载器");
                        uk.SetValue("DisplayVersion", "2.0.0");
                        uk.SetValue("Publisher", "FluxDown Studio");
                        uk.SetValue("InstallLocation", installDir);
                        uk.SetValue("DisplayIcon", mainExe);
                        uk.SetValue("UninstallString", "\"" + uninstExe + "\"");
                        uk.SetValue("QuietUninstallString", "\"" + uninstExe + "\" /S");
                        uk.SetValue("EstimatedSize", 512, RegistryValueKind.DWord);
                        uk.SetValue("NoModify", 1, RegistryValueKind.DWord);
                        uk.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    }
                }
            }

            report(100, "安装全部完成！");
        }

        private static void CreateShortcut(string lnkPath, string targetPath, string arguments, string workDir, string description)
        {
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(t);
                object shortcut = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                Type st = shortcut.GetType();
                st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath });
                st.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { arguments ?? "" });
                st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workDir });
                st.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description ?? "" });
                st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath + ",0" });
                st.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
                Marshal.FinalReleaseComObject(shortcut);
                Marshal.FinalReleaseComObject(shell);
            }
            catch { }
        }

        private static void AddToUserPath(string dir)
        {
            try
            {
                using (RegistryKey env = Registry.CurrentUser.OpenSubKey("Environment", true))
                {
                    if (env == null) return;
                    string cur = (env.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) ?? "").ToString();
                    var parts = cur.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).ToList();
                    if (!parts.Any(p => string.Equals(p.TrimEnd('\\'), dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                    {
                        parts.Add(dir);
                        env.SetValue("Path", string.Join(";", parts), RegistryValueKind.ExpandString);
                    }
                }
                UIntPtr res;
                SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, UIntPtr.Zero, "Environment", 0x0002, 1000, out res);
            }
            catch { }
        }

        private static void RegisterAgentMcp(string mainExe)
        {
            try
            {
                string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string cfgDir = Path.Combine(userHome, ".gemini", "config");
                Directory.CreateDirectory(cfgDir);

                string mcpPath = Path.Combine(cfgDir, "mcp_config.json");
                var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                Dictionary<string, object> root = null;
                if (File.Exists(mcpPath))
                {
                    try { root = js.DeserializeObject(File.ReadAllText(mcpPath, Encoding.UTF8)) as Dictionary<string, object>; }
                    catch { }
                }
                if (root == null) root = new Dictionary<string, object>();

                Dictionary<string, object> servers = null;
                if (root.ContainsKey("mcpServers") && root["mcpServers"] is Dictionary<string, object>)
                    servers = (Dictionary<string, object>)root["mcpServers"];
                else
                {
                    servers = new Dictionary<string, object>();
                    root["mcpServers"] = servers;
                }

                servers["fluxdown"] = new Dictionary<string, object>
                {
                    { "command", mainExe },
                    { "args", new string[] { "--mcp" } }
                };
                File.WriteAllText(mcpPath, js.Serialize(root), new UTF8Encoding(false));

                string skillDir = Path.Combine(cfgDir, "skills", "fluxdown");
                Directory.CreateDirectory(skillDir);
                string skillMd =
                    "---\n" +
                    "name: fluxdown\n" +
                    "description: Use FluxDown 64-thread work-stealing downloader via MCP tools, HTTP REST API (127.0.0.1:19820), or CLI whenever downloading files, releases, datasets, or installers.\n" +
                    "---\n\n" +
                    "# FluxDown Agent Download Tool\n\n" +
                    "- **MCP**: `fluxdown_download`, `fluxdown_batch_download`, `fluxdown_list_tasks`, `fluxdown_get_task`, `fluxdown_control_task`\n" +
                    "- **CLI**: `FluxDown.exe get <url> [--dir <folder>] [--name <file>] --wait --json`\n" +
                    "- **REST API**: `POST http://127.0.0.1:19820/api/v1/tasks` (`{ \"url\": \"...\", \"wait\": true }`)\n";
                File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), skillMd, new UTF8Encoding(false));
            }
            catch { }
        }

        public static string PickFolder(Window owner, string initial)
        {
            IFileOpenDialog dlg = null;
            try
            {
                dlg = (IFileOpenDialog)new FileOpenDialogRCW();
                uint opts;
                dlg.GetOptions(out opts);
                dlg.SetOptions(opts | 0x20u | 0x40u | 0x08u | 0x800u);
                dlg.SetTitle("选择 FluxDown 安装目录");
                IntPtr hwnd = owner != null ? new WindowInteropHelper(owner).Handle : IntPtr.Zero;
                if (dlg.Show(hwnd) != 0) return null;
                IShellItem item;
                dlg.GetResult(out item);
                if (item == null) return null;
                string path;
                item.GetDisplayName(0x80058000u, out path);
                return string.IsNullOrWhiteSpace(path) ? null : Path.Combine(path, "FluxDown");
            }
            catch { return null; }
            finally
            {
                if (dlg != null && Marshal.IsComObject(dlg)) Marshal.FinalReleaseComObject(dlg);
            }
        }

        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        private class FileOpenDialogRCW { }

        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr parent);
            void SetFileTypes(uint c, IntPtr r);
            void SetFileTypeIndex(uint i);
            void GetFileTypeIndex(out uint i);
            void Advise(IntPtr p, out uint c);
            void Unadvise(uint c);
            void SetOptions(uint fos);
            void GetOptions(out uint fos);
            void SetDefaultFolder(IShellItem psi);
            void SetFolder(IShellItem psi);
            void GetFolder(out IShellItem ppsi);
            void GetCurrentSelection(out IShellItem ppsi);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string s);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string s);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string s);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string s);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string s);
            void GetResult(out IShellItem ppsi);
            void AddPlace(IShellItem psi, int f);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string s);
            void Close(int hr);
            void SetClientGuid(ref Guid g);
            void ClearClientData();
            void SetFilter(IntPtr p);
            void GetResults(out IntPtr p);
            void GetSelectedItems(out IntPtr p);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr p, ref Guid b, ref Guid r, out IntPtr v);
            void GetParent(out IShellItem p);
            void GetDisplayName(uint sigdn, [MarshalAs(UnmanagedType.LPWStr)] out string name);
            void GetAttributes(uint m, out uint a);
            void Compare(IShellItem psi, uint h, out int o);
        }
    }
}
