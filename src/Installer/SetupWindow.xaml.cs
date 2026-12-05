using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace FluxDownSetup
{
    public partial class SetupWindow : Window
    {
        private string _finalInstallDir;

        public SetupWindow()
        {
            InitializeComponent();
            var def = new SetupOptions();
            TxtInstallDir.Text = def.InstallDir;
            Loaded += SetupWindow_Loaded;
        }

        private void SetupWindow_Loaded(object sender, RoutedEventArgs e)
        {
            string shotPath = null;
            bool autoExit = false;
            var args = App.StartupArgs;
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--screenshot", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    shotPath = args[++i];
                else if (string.Equals(args[i], "--auto-exit", StringComparison.OrdinalIgnoreCase))
                    autoExit = true;
            }
            if (!string.IsNullOrEmpty(shotPath))
            {
                Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(async () =>
                {
                    await Task.Delay(350);
                    SaveScreenshot(shotPath);
                    if (autoExit) Close();
                }));
            }
        }

        private void SaveScreenshot(string outPath)
        {
            try
            {
                UpdateLayout();
                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                int w = Math.Max(1, (int)Math.Round(ActualWidth * dpi.DpiScaleX));
                int h = Math.Max(1, (int)Math.Round(ActualHeight * dpi.DpiScaleY));
                var rtb = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                rtb.Render(this);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                string d = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(d)) Directory.CreateDirectory(d);
                using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write))
                    enc.Save(fs);
            }
            catch { }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e) { Close(); }

        private void BtnBrowse_Click(object sender, RoutedEventArgs e)
        {
            string picked = SetupEngine.PickFolder(this, TxtInstallDir.Text);
            if (!string.IsNullOrWhiteSpace(picked))
                TxtInstallDir.Text = picked;
        }

        private async void BtnInstallNow_Click(object sender, RoutedEventArgs e)
        {
            var opts = new SetupOptions
            {
                InstallDir = TxtInstallDir.Text.Trim(),
                CreateDesktopShortcut = ChkDesktop.IsChecked == true,
                CreateStartMenuShortcut = ChkStartMenu.IsChecked == true,
                RegisterUrlProtocol = ChkBrowser.IsChecked == true,
                AddToUserPath = ChkPath.IsChecked == true,
                RegisterAgentMcp = ChkAgent.IsChecked == true,
                AutoStartTray = ChkAutoStart.IsChecked == true,
                RegisterAddRemovePrograms = true
            };

            if (string.IsNullOrWhiteSpace(opts.InstallDir))
            {
                MessageBox.Show("请选择有效的安装目录！", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _finalInstallDir = opts.InstallDir;
            PageConfig.Visibility = Visibility.Collapsed;
            PageProgress.Visibility = Visibility.Visible;
            BtnInstallNow.IsEnabled = false;
            BtnClose.IsEnabled = false;

            try
            {
                await Task.Run(() =>
                {
                    SetupEngine.ExecuteInstall(opts, (pct, msg) =>
                    {
                        Dispatcher.Invoke(() =>
                        {
                            LabStatusDetail.Text = msg;
                            ProgBarFill.Width = 548.0 * (pct / 100.0);
                        });
                    });
                });

                LabStatusTitle.Text = "安装完成";
                LabStatusDetail.Text = "所有组件与系统集成已就绪。";
                ProgBarFill.Width = 548.0;
                LabInstalledPath.Text = "安装位置：" + _finalInstallDir;
                BoxFinishTips.Visibility = Visibility.Visible;
                FooterConfigBtns.Visibility = Visibility.Collapsed;
                FooterDoneBtns.Visibility = Visibility.Visible;
                BtnClose.IsEnabled = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show("安装失败：\n" + ex.Message, "安装错误", MessageBoxButton.OK, MessageBoxImage.Error);
                PageProgress.Visibility = Visibility.Collapsed;
                PageConfig.Visibility = Visibility.Visible;
                BtnInstallNow.IsEnabled = true;
                BtnClose.IsEnabled = true;
            }
        }

        private void BtnOpenExt_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string extDir = Path.Combine(_finalInstallDir, "BrowserExtension");
                if (Directory.Exists(extDir))
                    Process.Start("explorer.exe", "\"" + extDir + "\"");
            }
            catch { }
        }

        private void BtnLaunchApp_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string exe = Path.Combine(_finalInstallDir, "FluxDown.exe");
                if (File.Exists(exe))
                    Process.Start(new ProcessStartInfo { FileName = exe, WorkingDirectory = _finalInstallDir, UseShellExecute = true });
            }
            catch { }
            Close();
        }
    }
}
