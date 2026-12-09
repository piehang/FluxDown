using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using FluxDown.Core;
using FluxDown.Server;

namespace FluxDown
{
    public partial class App : Application
    {
        public static LocalApiServer ApiServer { get; private set; }
        public static string[] StartupArgs { get; private set; }
        private System.Windows.Forms.NotifyIcon _trayIcon;
        private MainWindow _mainWindow;
        public static bool IsExplicitExit { get; set; }

        protected override void OnStartup(StartupEventArgs e)
        {
            StartupArgs = e.Args ?? new string[0];

            // Mode 1: Standard MCP Server over Stdio (`FluxDown.exe --mcp`)
            if (CliRunner.IsMcpInvocation(StartupArgs))
            {
                int code = McpHandler.RunStdioServer();
                Environment.Exit(code);
                return;
            }

            // Mode 2: CLI Mode (`FluxDown.exe get <url> ...`)
            if (CliRunner.IsCliInvocation(StartupArgs))
            {
                int code = CliRunner.RunCli(StartupArgs);
                Environment.Exit(code);
                return;
            }

            // Mode 3: Protocol URL (`fluxdown://...`) or Single-Instance GUI Wakeup
            string protoUrl;
            CliRunner.IsProtocolInvocation(StartupArgs, out protoUrl);

            bool hasTestFlags = false;
            foreach (string a in StartupArgs)
            {
                if (string.Equals(a, "--screenshot", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "--auto-exit", StringComparison.OrdinalIgnoreCase))
                {
                    hasTestFlags = true;
                }
            }

            if (!hasTestFlags && CliRunner.TryForwardToRunningInstance(protoUrl))
            {
                Environment.Exit(0);
                return;
            }

            base.OnStartup(e);

            DispatcherUnhandledException += (s, exArgs) =>
            {
                exArgs.Handled = true;
            };

            // Auto-ensure fluxdown:// protocol points to current exe
            FluxConfig.RegisterUrlProtocol();

            // Start Local HTTP API + Browser Bridge + Streamable MCP server
            ApiServer = new LocalApiServer();
            if (!ApiServer.Start(FluxConfig.ServerPort))
            {
                // Fallback to alternative port if busy during test
                ApiServer.Start(FluxConfig.ServerPort + 1);
            }

            _mainWindow = new MainWindow();
            ApiServer.ShowWindowRequested += () =>
            {
                Dispatcher.BeginInvoke(new Action(() => RestoreMainWindow()));
            };

            SetupTrayIcon();

            bool startInTray = false;
            foreach (string a in StartupArgs)
            {
                if (string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase))
                    startInTray = true;
            }
            if (!string.IsNullOrEmpty(protoUrl) && protoUrl.StartsWith("fluxdown://tray", StringComparison.OrdinalIgnoreCase))
            {
                startInTray = true;
                protoUrl = null;
            }

            if (!startInTray)
            {
                _mainWindow.Show();
            }

            if (!string.IsNullOrEmpty(protoUrl))
            {
                CliRunner.HandleProtocolUrlInRunningApp(protoUrl);
            }
        }

        private void SetupTrayIcon()
        {
            try
            {
                _trayIcon = new System.Windows.Forms.NotifyIcon();
                using (Stream iconStream = GetResourceStream(new Uri("pack://application:,,,/Assets/fluxdown.ico")).Stream)
                {
                    _trayIcon.Icon = new System.Drawing.Icon(iconStream);
                }
                _trayIcon.Text = "FluxDown 极速流下载器 (API & MCP 在线)";
                _trayIcon.Visible = true;
                _trayIcon.DoubleClick += (s, e) => RestoreMainWindow();

                var menu = new System.Windows.Forms.ContextMenuStrip();
                menu.Items.Add("打开 FluxDown 主界面", null, (s, e) => RestoreMainWindow());
                menu.Items.Add("打开默认下载目录", null, (s, e) =>
                {
                    try
                    {
                        Directory.CreateDirectory(FluxConfig.DefaultSaveDir);
                        Process.Start("explorer.exe", "\"" + FluxConfig.DefaultSaveDir + "\"");
                    }
                    catch { }
                });
                menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
                menu.Items.Add("彻底退出 FluxDown", null, (s, e) => ExitApplication());
                _trayIcon.ContextMenuStrip = menu;
            }
            catch
            {
            }
        }

        public void RestoreMainWindow()
        {
            if (_mainWindow == null) return;
            if (!_mainWindow.IsVisible) _mainWindow.Show();
            if (_mainWindow.WindowState == WindowState.Minimized)
                _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Activate();
        }

        public static void ExitApplication()
        {
            IsExplicitExit = true;
            Current.Shutdown();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                if (_trayIcon != null)
                {
                    _trayIcon.Visible = false;
                    _trayIcon.Dispose();
                }
            }
            catch { }
            if (ApiServer != null) ApiServer.Dispose();
            FluxConfig.Save();
            DownloadEngine.Shutdown();
            base.OnExit(e);
        }
    }
}
