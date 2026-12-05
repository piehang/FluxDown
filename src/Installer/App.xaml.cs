using System;
using System.IO;
using System.Windows;

namespace FluxDownSetup
{
    public partial class App : Application
    {
        public static string[] StartupArgs { get; private set; }

        protected override void OnStartup(StartupEventArgs e)
        {
            StartupArgs = e.Args ?? new string[0];

            // Support Silent CLI Installation: FluxDown_Setup_v2.0.0.exe /S [/D=C:\Path] [--no-shortcuts] [--no-agent] [--no-path]
            bool silent = false;
            var opts = new SetupOptions();
            for (int i = 0; i < StartupArgs.Length; i++)
            {
                string a = StartupArgs[i];
                if (string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase))
                    silent = true;
                else if (a.StartsWith("/D=", StringComparison.OrdinalIgnoreCase))
                    opts.InstallDir = a.Substring(3).Trim('"');
                else if (string.Equals(a, "--dir", StringComparison.OrdinalIgnoreCase) && i + 1 < StartupArgs.Length)
                    opts.InstallDir = StartupArgs[++i].Trim('"');
                else if (string.Equals(a, "--no-shortcuts", StringComparison.OrdinalIgnoreCase))
                {
                    opts.CreateDesktopShortcut = false;
                    opts.CreateStartMenuShortcut = false;
                }
                else if (string.Equals(a, "--no-agent", StringComparison.OrdinalIgnoreCase))
                    opts.RegisterAgentMcp = false;
                else if (string.Equals(a, "--no-path", StringComparison.OrdinalIgnoreCase))
                    opts.AddToUserPath = false;
                else if (string.Equals(a, "--no-registry", StringComparison.OrdinalIgnoreCase))
                {
                    opts.RegisterUrlProtocol = false;
                    opts.RegisterAddRemovePrograms = false;
                }
            }

            if (silent)
            {
                try
                {
                    SetupEngine.ExecuteInstall(opts, null);
                    Environment.Exit(0);
                }
                catch
                {
                    Environment.Exit(1);
                }
                return;
            }

            base.OnStartup(e);
            var win = new SetupWindow();
            win.Show();
        }
    }
}
