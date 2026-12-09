using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Media;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using FluxDown.Core;

namespace FluxDown
{
    public partial class MainWindow : Window
    {
        private bool _initialized;
        private bool _suppressAutoName;
        private string _lastAutoName = string.Empty;
        private string _currentFilter = "all"; // "all" | "active" | "done"

        private readonly DispatcherTimer _uiTimer;
        private readonly DispatcherTimer _toastTimer;
        private readonly Border[] _sparkBars = new Border[24];
        private readonly Dictionary<int, TaskCardView> _cardViews = new Dictionary<int, TaskCardView>();

        private string _testScreenshotPath;
        private bool _testAutoExit;
        private string _testInitialView;

        private const int ChunkSegmentCount = 40;

        private sealed class TaskCardView
        {
            public DownloadTaskItem Item;
            public Border Root;
            public TextBlock TitleTxt;
            public TextBlock SourceBadgeTxt;
            public Border SourceBadgeBd;
            public TextBlock HostTxt;
            public Border ProgTrack;
            public Border ProgFill;
            public UniformGrid ChunkBarGrid;
            public Border[] ChunkSegments;
            public TextBlock StatsTxt;
            public StackPanel ActionsPanel;
            public TaskLoadState LastState = (TaskLoadState)(-99);
        }

        public MainWindow()
        {
            InitializeComponent();

            for (int i = 0; i < _sparkBars.Length; i++)
            {
                var bar = new Border
                {
                    Height = 2,
                    Margin = new Thickness(1, 0, 1, 0),
                    CornerRadius = new CornerRadius(1.5),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Background = (Brush)FindResource("FluxAccentGradient"),
                    Opacity = 0.75
                };
                _sparkBars[i] = bar;
                SparklineGrid.Children.Add(bar);
            }

            _uiTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(150)
            };
            _uiTimer.Tick += (s, e) => RefreshLiveUi();

            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.0) };
            _toastTimer.Tick += (s, e) => { _toastTimer.Stop(); ToastBanner.Visibility = Visibility.Collapsed; };

            Loaded += MainWindow_Loaded;
            Closing += MainWindow_Closing;
            StateChanged += MainWindow_StateChanged;
            Drop += MainWindow_Drop;
            DragOver += MainWindow_DragOver;

            DownloadEngine.AnyTaskStateChanged += OnEngineTaskStateChanged;
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            if (_initialized) return;
            _initialized = true;

            TxtSaveDir.Text = FluxConfig.DefaultSaveDir;
            TxtSettingsDefaultDir.Text = FluxConfig.DefaultSaveDir;
            SliderMaxThreads.Value = FluxConfig.MaxThreads;
            SliderSpeedCap.Value = FluxConfig.SpeedLimitSlider;
            TxtSettingsUa.Text = FluxConfig.CustomUserAgent;
            ChkMinimizeTray.IsChecked = FluxConfig.MinimizeToTray;
            ChkSoundComplete.IsChecked = FluxConfig.SoundOnComplete;

            int port = App.ApiServer != null && App.ApiServer.BoundPort > 0 ? App.ApiServer.BoundPort : FluxConfig.ServerPort;
            LabBridgeBadge.Text = "127.0.0.1:" + port;

            RefreshIntegrationViews();
            ValidateOmnibox();
            RefreshLiveUi();
            _uiTimer.Start();

            HandleGuiStartupArgs(App.StartupArgs);
        }

        private void HandleGuiStartupArgs(string[] args)
        {
            if (args == null || args.Length == 0) return;

            string cliUrl = null;
            string cliDir = null;
            string cliName = null;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--url", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    cliUrl = args[++i];
                else if (string.Equals(a, "--dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    cliDir = args[++i];
                else if (string.Equals(a, "--name", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    cliName = args[++i];
                else if (string.Equals(a, "--screenshot", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    _testScreenshotPath = args[++i];
                else if (string.Equals(a, "--view", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    _testInitialView = args[++i];
                else if (string.Equals(a, "--auto-exit", StringComparison.OrdinalIgnoreCase))
                    _testAutoExit = true;
            }

            if (!string.IsNullOrEmpty(_testInitialView))
            {
                if (_testInitialView == "browser") NavBrowser.IsChecked = true;
                else if (_testInitialView == "agent") NavAgent.IsChecked = true;
                else if (_testInitialView == "settings") NavSettings.IsChecked = true;
            }

            if (!string.IsNullOrWhiteSpace(cliDir)) TxtSaveDir.Text = cliDir.TrimEnd('\\') + "\\";
            if (!string.IsNullOrWhiteSpace(cliUrl)) TxtUrl.Text = cliUrl;
            if (!string.IsNullOrWhiteSpace(cliName)) TxtFileName.Text = cliName;

            if (!string.IsNullOrWhiteSpace(cliUrl) && BtnStartDownload.IsEnabled)
            {
                BtnStartDownload_Click(this, new RoutedEventArgs());
            }
            else if (!string.IsNullOrWhiteSpace(_testScreenshotPath))
            {
                Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(async () =>
                {
                    await Task.Delay(400);
                    CaptureWindowPng(_testScreenshotPath);
                    if (_testAutoExit) App.ExitApplication();
                }));
            }
        }

        private void CaptureWindowPng(string outPath)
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
                string dir = System.IO.Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write))
                    enc.Save(fs);
            }
            catch { }
        }

        private void MainWindow_Closing(object sender, CancelEventArgs e)
        {
            if (!App.IsExplicitExit && !_testAutoExit && FluxConfig.MinimizeToTray)
            {
                e.Cancel = true;
                Hide();
            }
            else
            {
                App.IsExplicitExit = true;
                Application.Current.Shutdown();
            }
        }

        private void MainWindow_StateChanged(object sender, EventArgs e)
        {
            if (WindowState == WindowState.Maximized)
            {
                RootFrame.Margin = new Thickness(7);
                RootFrame.CornerRadius = new CornerRadius(0);
            }
            else
            {
                RootFrame.Margin = new Thickness(0);
                RootFrame.CornerRadius = new CornerRadius(12);
            }
        }

        private void MainWindow_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = (e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent(DataFormats.Text))
                ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void MainWindow_Drop(object sender, DragEventArgs e)
        {
            string s = (e.Data.GetData(DataFormats.UnicodeText) ?? e.Data.GetData(DataFormats.Text) ?? "").ToString().Trim();
            if (!string.IsNullOrWhiteSpace(s))
            {
                NavAll.IsChecked = true;
                TxtUrl.Text = s;
                TxtUrl.Focus();
            }
        }

        private void BtnMinimize_Click(object sender, RoutedEventArgs e) { WindowState = WindowState.Minimized; }
        private void BtnMaximize_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }
        private void BtnClose_Click(object sender, RoutedEventArgs e) { Close(); }
        private void BtnFullQuit_Click(object sender, RoutedEventArgs e) { App.ExitApplication(); }

        private void Nav_Checked(object sender, RoutedEventArgs e)
        {
            if (!_initialized) return;
            ViewTasks.Visibility = Visibility.Collapsed;
            ViewBrowser.Visibility = Visibility.Collapsed;
            ViewAgent.Visibility = Visibility.Collapsed;
            ViewSettings.Visibility = Visibility.Collapsed;

            if (NavAll.IsChecked == true)
            {
                _currentFilter = "all";
                LabPageHeader.Text = "全部";
                ViewTasks.Visibility = Visibility.Visible;
            }
            else if (NavActive.IsChecked == true)
            {
                _currentFilter = "active";
                LabPageHeader.Text = "下载中";
                ViewTasks.Visibility = Visibility.Visible;
            }
            else if (NavDone.IsChecked == true)
            {
                _currentFilter = "done";
                LabPageHeader.Text = "已完成";
                ViewTasks.Visibility = Visibility.Visible;
            }
            else if (NavBrowser.IsChecked == true)
            {
                LabPageHeader.Text = "浏览器";
                RefreshIntegrationViews();
                ViewBrowser.Visibility = Visibility.Visible;
            }
            else if (NavAgent.IsChecked == true)
            {
                LabPageHeader.Text = "Agent";
                RefreshIntegrationViews();
                ViewAgent.Visibility = Visibility.Visible;
            }
            else if (NavSettings.IsChecked == true)
            {
                LabPageHeader.Text = "设置";
                ViewSettings.Visibility = Visibility.Visible;
            }
            RefreshLiveUi();
        }

        private void RefreshIntegrationViews()
        {
            bool protoOk = FluxConfig.IsUrlProtocolRegistered();
            LabProtocolStatus.Text = protoOk ? "fluxdown:// 已注册" : "未注册";
            LabProtocolStatus.Foreground = new SolidColorBrush(protoOk ? Color.FromRgb(34, 197, 94) : Color.FromRgb(249, 115, 22));
            bool mcpReg = FluxConfig.IsAgentMcpRegistered();
            LabMcpRegStatus.Text = mcpReg ? "已注册" : "未注册";
            LabMcpRegStatus.Foreground = new SolidColorBrush(mcpReg ? Color.FromRgb(34, 197, 94) : Color.FromRgb(249, 115, 22));

            TxtMcpSnippet.Text = FluxConfig.GetMcpSnippetJson();
            int port = App.ApiServer != null && App.ApiServer.BoundPort > 0 ? App.ApiServer.BoundPort : FluxConfig.ServerPort;
            TxtApiExamples.Text =
                "MCP    POST http://127.0.0.1:" + port + "/mcp\r\n" +
                "REST   POST http://127.0.0.1:" + port + "/api/v1/tasks\r\n" +
                "STREAM POST http://127.0.0.1:" + port + "/api/v1/stream/prepare\r\n" +
                "CLI    flux get <url> --wait --json";
        }

        // ==================== OMNIBOX & TASK CREATION ====================
        private void TxtUrl_TextChanged(object sender, TextChangedEventArgs e)
        {
            HintUrlPlaceholder.Visibility = string.IsNullOrEmpty(TxtUrl.Text) ? Visibility.Visible : Visibility.Collapsed;

            string curName = TxtFileName.Text ?? "";
            if (!string.IsNullOrWhiteSpace(TxtUrl.Text) &&
                (string.IsNullOrEmpty(curName) || string.Equals(curName, _lastAutoName, StringComparison.Ordinal)))
            {
                string extracted = ValidatorsAndUtils.ExtractFileNameFromUrl(TxtUrl.Text);
                _suppressAutoName = true;
                _lastAutoName = extracted;
                TxtFileName.Text = extracted;
                _suppressAutoName = false;
            }
            ValidateOmnibox();
        }

        private void TxtSaveDir_TextChanged(object sender, TextChangedEventArgs e) { ValidateOmnibox(); }

        private void TxtFileName_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_suppressAutoName)
            {
                if (string.IsNullOrEmpty(TxtFileName.Text)) _lastAutoName = string.Empty;
                else if (TxtFileName.Text != _lastAutoName) _lastAutoName = "\0_MANUAL_";
            }
            ValidateOmnibox();
        }

        private void TxtUrl_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Return && BtnStartDownload.IsEnabled)
            {
                e.Handled = true;
                BtnStartDownload_Click(sender, e);
            }
        }

        private void ValidateOmnibox()
        {
            if (!_initialized) return;
            string rawUrl = TxtUrl.Text ?? "";
            string urlErr = ValidatorsAndUtils.ValidateUrl(rawUrl);
            string dirErr = ValidatorsAndUtils.ValidateFolderPath(TxtSaveDir.Text);

            if (!string.IsNullOrEmpty(rawUrl) && !string.IsNullOrEmpty(urlErr))
            {
                BadgeUrlInvalid.Visibility = Visibility.Visible;
                TxtUrlInvalid.Text = urlErr;
            }
            else
            {
                BadgeUrlInvalid.Visibility = Visibility.Collapsed;
            }

            BtnStartDownload.IsEnabled = string.IsNullOrEmpty(urlErr) && string.IsNullOrEmpty(dirErr);
        }

        private void BtnPaste_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    TxtUrl.Text = (Clipboard.GetText() ?? "").Trim();
                    TxtUrl.CaretIndex = TxtUrl.Text.Length;
                    TxtUrl.Focus();
                }
            }
            catch { }
        }

        private void BtnToggleAdvanced_Click(object sender, RoutedEventArgs e)
        {
            bool open = PanelAdvanced.Visibility != Visibility.Visible;
            PanelAdvanced.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            BtnToggleAdvanced.Content = open ? "收起" : "选项";
        }

        private void BtnBrowseSaveDir_Click(object sender, RoutedEventArgs e)
        {
            string picked = ValidatorsAndUtils.PickFolderDialog(this, "选择任务保存文件夹", TxtSaveDir.Text);
            if (!string.IsNullOrEmpty(picked)) TxtSaveDir.Text = picked;
        }

        private void BtnStartDownload_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                bool manualName = _lastAutoName == "\0_MANUAL_" && !string.IsNullOrWhiteSpace(TxtFileName.Text);
                var opts = new DownloadOptions
                {
                    Url = TxtUrl.Text.Trim(),
                    SaveDir = TxtSaveDir.Text.Trim(),
                    FileName = string.IsNullOrWhiteSpace(TxtFileName.Text) ? null : TxtFileName.Text.Trim(),
                    FileNameLocked = manualName,
                    Referer = string.IsNullOrWhiteSpace(TxtReferer.Text) ? null : TxtReferer.Text.Trim(),
                    Cookie = string.IsNullOrWhiteSpace(TxtCookie.Text) ? null : TxtCookie.Text.Trim(),
                    SourceTag = "手动新建"
                };

                DownloadTaskItem item = DownloadEngine.StartNewTask(opts);
                _lastAutoName = string.Empty;
                TxtUrl.Text = string.Empty;
                TxtFileName.Text = string.Empty;
                ValidateOmnibox();
                ShowToast("已加入队列 · " + item.FileName, false);
                RefreshLiveUi();
            }
            catch (Exception ex)
            {
                ShowToast("创建任务失败：" + ex.Message, true);
            }
        }

        private void OnEngineTaskStateChanged(DownloadTaskItem item)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(async () =>
            {
                RefreshLiveUi();
                if (item.State == TaskLoadState.Finished)
                {
                    ShowToast("完成 · " + item.FileName, false);
                    if (FluxConfig.SoundOnComplete && !_testAutoExit)
                        SystemSounds.Asterisk.Play();

                    if (!string.IsNullOrWhiteSpace(_testScreenshotPath))
                    {
                        await Task.Delay(250);
                        CaptureWindowPng(_testScreenshotPath);
                    }
                    if (_testAutoExit)
                    {
                        await Task.Delay(120);
                        App.ExitApplication();
                    }
                }
                else if (item.State == TaskLoadState.Failed)
                {
                    ShowToast("✕ 下载失败：" + item.FileName + " (" + item.ErrorMessage + ")", true);
                    if (_testAutoExit) App.ExitApplication();
                }
            }));
        }

        // ==================== LIVE TELEMETRY & TASK CARDS ====================
        private void RefreshLiveUi()
        {
            // 1. Sidebar Speed & Sparkline
            long speed = DownloadEngine.GlobalSpeed;
            LabSidebarSpeed.Text = ValidatorsAndUtils.FormatBytes(speed) + "/s";
            LabSidebarThreads.Text = DownloadEngine.ActiveThreadCount + "/" + FluxConfig.MaxThreads + "T";

            long[] spark = DownloadEngine.GetSpeedSparklineSnapshot(_sparkBars.Length);
            long peak = Math.Max(65536L, spark.Max());
            for (int i = 0; i < _sparkBars.Length; i++)
            {
                double ratio = spark[i] / (double)peak;
                _sparkBars[i].Height = Math.Max(2.0, Math.Round(2.0 + ratio * 20.0, 1));
                _sparkBars[i].Opacity = spark[i] > 0 ? (0.45 + 0.55 * ratio) : 0.16;
            }

            // 2. Task Counts & Filtering
            List<DownloadTaskItem> all = DownloadEngine.GetTasksSnapshot();
            int activeCount = all.Count(t => t.State == TaskLoadState.Loading || t.State == TaskLoadState.Waiting);
            int doneCount = all.Count(t => t.State == TaskLoadState.Finished);

            BadgeAll.Text = all.Count.ToString();
            BadgeActive.Text = activeCount.ToString();
            BadgeDone.Text = doneCount.ToString();

            List<DownloadTaskItem> filtered;
            if (_currentFilter == "active")
                filtered = all.Where(t => t.State == TaskLoadState.Loading || t.State == TaskLoadState.Waiting).ToList();
            else if (_currentFilter == "done")
                filtered = all.Where(t => t.State == TaskLoadState.Finished).ToList();
            else
                filtered = all;

            LabListSummary.Text = activeCount > 0
                ? string.Format("{0} 项 · {1} 进行中", filtered.Count, activeCount)
                : string.Format("{0} 项", filtered.Count);
            BtnClearDone.Visibility = all.Any(t => t.State == TaskLoadState.Finished || t.State == TaskLoadState.Failed || t.State == TaskLoadState.Aborted)
                ? Visibility.Visible : Visibility.Collapsed;
            EmptyStateBorder.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            var visibleIds = new HashSet<int>(filtered.Select(t => t.Id));
            foreach (int id in _cardViews.Keys.Where(k => !visibleIds.Contains(k)).ToList())
            {
                TaskCardsStack.Children.Remove(_cardViews[id].Root);
                _cardViews.Remove(id);
            }

            for (int i = 0; i < filtered.Count; i++)
            {
                DownloadTaskItem item = filtered[i];
                TaskCardView view;
                if (!_cardViews.TryGetValue(item.Id, out view))
                {
                    view = BuildTaskCard(item);
                    _cardViews[item.Id] = view;
                    TaskCardsStack.Children.Insert(Math.Min(i, TaskCardsStack.Children.Count), view.Root);
                }
                UpdateTaskCard(view);
            }
        }

        private TaskCardView BuildTaskCard(DownloadTaskItem item)
        {
            var card = new Border
            {
                Style = (Style)FindResource("DarkCardStyle"),
                Padding = new Thickness(16, 14, 16, 14),
                Margin = new Thickness(0, 0, 0, 10)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // File Extension Emblem
            string ext = (System.IO.Path.GetExtension(item.FileName) ?? "").TrimStart('.').ToUpperInvariant();
            if (string.IsNullOrEmpty(ext)) ext = "FILE";
            if (ext.Length > 4) ext = ext.Substring(0, 4);

            Color extColor = GetCategoryColor(ext);
            var extBadge = new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Color.FromArgb(32, extColor.R, extColor.G, extColor.B)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(80, extColor.R, extColor.G, extColor.B)),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = ext,
                    Foreground = new SolidColorBrush(extColor),
                    FontSize = 10.5,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(extBadge, 0);
            grid.Children.Add(extBadge);

            // Middle Stack
            var mid = new StackPanel { Margin = new Thickness(6, 0, 16, 0) };
            var topRow = new StackPanel { Orientation = Orientation.Horizontal };

            var titleTxt = new TextBlock
            {
                Text = item.FileName,
                Foreground = (Brush)FindResource("TextPrimary"),
                FontSize = 13.8,
                FontWeight = FontWeights.SemiBold,
                MaxWidth = 360,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = item.LocalPath + "\nURL: " + item.Url
            };

            Color srcColor = GetSourceBadgeColor(item.SourceTag);
            var srcTxt = new TextBlock
            {
                Text = item.SourceTag,
                Foreground = new SolidColorBrush(srcColor),
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold
            };
            var srcBd = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(30, srcColor.R, srcColor.G, srcColor.B)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = srcTxt
            };

            var hostTxt = new TextBlock
            {
                Text = ValidatorsAndUtils.ExtractHostDisplay(item.Url),
                Foreground = (Brush)FindResource("TextMuted"),
                FontSize = 11.5,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            topRow.Children.Add(titleTxt);
            topRow.Children.Add(srcBd);
            topRow.Children.Add(hostTxt);

            // Progress Bar
            var progTrack = new Border
            {
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(Color.FromRgb(38, 38, 44)),
                Margin = new Thickness(0, 7, 0, 4),
                ClipToBounds = true
            };
            var progFill = new Border
            {
                Height = 4,
                CornerRadius = new CornerRadius(2),
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = 0,
                Background = (Brush)FindResource("AccentPrimary")
            };
            progTrack.Child = progFill;

            // 40-Segment Live Chunk Visualization Map
            var chunkGrid = new UniformGrid
            {
                Rows = 1,
                Columns = ChunkSegmentCount,
                Height = 3,
                Margin = new Thickness(0, 0, 0, 6)
            };
            var segments = new Border[ChunkSegmentCount];
            for (int s = 0; s < ChunkSegmentCount; s++)
            {
                var seg = new Border
                {
                    Margin = new Thickness(0, 0, 1.2, 0),
                    CornerRadius = new CornerRadius(1),
                    Background = new SolidColorBrush(Color.FromRgb(34, 34, 40))
                };
                segments[s] = seg;
                chunkGrid.Children.Add(seg);
            }

            var statsTxt = new TextBlock
            {
                Foreground = (Brush)FindResource("TextSecondary"),
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 11.2,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            mid.Children.Add(topRow);
            mid.Children.Add(progTrack);
            mid.Children.Add(chunkGrid);
            mid.Children.Add(statsTxt);
            Grid.SetColumn(mid, 1);
            grid.Children.Add(mid);

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(actions, 2);
            grid.Children.Add(actions);

            card.Child = grid;
            return new TaskCardView
            {
                Item = item,
                Root = card,
                TitleTxt = titleTxt,
                SourceBadgeTxt = srcTxt,
                SourceBadgeBd = srcBd,
                HostTxt = hostTxt,
                ProgTrack = progTrack,
                ProgFill = progFill,
                ChunkBarGrid = chunkGrid,
                ChunkSegments = segments,
                StatsTxt = statsTxt,
                ActionsPanel = actions
            };
        }

        private void UpdateTaskCard(TaskCardView v)
        {
            DownloadTaskItem item = v.Item;
            NetFile nf = item.NetFile;
            v.TitleTxt.Text = item.FileName;

            double trackW = Math.Max(0.0, v.ProgTrack.ActualWidth);
            double pct = Math.Max(0.0, Math.Min(1.0, item.Progress));
            v.ProgFill.Width = trackW * pct;

            if (v.LastState != item.State)
            {
                v.LastState = item.State;
                RebuildTaskActions(v);
            }

            if (item.State == TaskLoadState.Loading || item.State == TaskLoadState.Waiting)
            {
                v.ChunkBarGrid.Visibility = Visibility.Visible;
                UpdateChunkMapVisuals(v, nf);

                if (nf == null || nf.State <= NetState.WaitForResponse)
                {
                    v.StatsTxt.Text = "连接中...";
                }
                else if (nf.State == NetState.Merge)
                {
                    v.StatsTxt.Text = "合并中...";
                }
                else
                {
                    long done = nf.DownloadDone;
                    long total = nf.FileSize;
                    long spd = nf.Speed;
                    string sizeInfo = (nf.IsUnknownSize || total <= 0)
                        ? ValidatorsAndUtils.FormatBytes(done)
                        : string.Format("{0} / {1} ({2:0.0}%)", ValidatorsAndUtils.FormatBytes(done), ValidatorsAndUtils.FormatBytes(total), pct * 100.0);
                    string eta = (nf.IsUnknownSize || total <= 0) ? "--:--" : ValidatorsAndUtils.FormatEta(Math.Max(0L, total - done), spd);
                    string thInfo = nf.IsNoSplit ? "1T" : (nf.ActiveThreadCount + "T");
                    v.StatsTxt.Text = string.Format("{0}/s  ·  {1}  ·  {2}  ·  {3}",
                        ValidatorsAndUtils.FormatBytes(spd), eta, thInfo, sizeInfo);
                }
            }
            else if (item.State == TaskLoadState.Finished)
            {
                v.ProgFill.Width = trackW;
                v.ChunkBarGrid.Visibility = Visibility.Collapsed;
                long len = nf != null && nf.FileSize >= 0
                    ? nf.FileSize
                    : (File.Exists(item.LocalPath) ? new FileInfo(item.LocalPath).Length : 0L);
                string where = (nf != null && nf.StreamMode) ? "浏览器下载" : item.FolderPath;
                v.StatsTxt.Text = string.Format("{0}  ·  {1:0.0}s  ·  {2}",
                    ValidatorsAndUtils.FormatBytes(len), item.ElapsedMs / 1000.0, where);
            }
            else if (item.State == TaskLoadState.Failed)
            {
                v.ChunkBarGrid.Visibility = Visibility.Collapsed;
                v.StatsTxt.Text = "失败 · " + (item.ErrorMessage ?? "网络中断");
            }
            else if (item.State == TaskLoadState.Aborted)
            {
                v.ChunkBarGrid.Visibility = Visibility.Collapsed;
                v.StatsTxt.Text = "已取消";
            }
        }

        private void UpdateChunkMapVisuals(TaskCardView v, NetFile nf)
        {
            if (nf == null || nf.FileSize <= 0 || nf.IsUnknownSize)
            {
                for (int i = 0; i < ChunkSegmentCount; i++)
                    v.ChunkSegments[i].Background = new SolidColorBrush(Color.FromRgb(249, 115, 22));
                return;
            }

            List<ChunkSnapshot> chunks = nf.GetChunkSnapshots();
            long fileSize = nf.FileSize;

            for (int s = 0; s < ChunkSegmentCount; s++)
            {
                long segStart = (fileSize * s) / ChunkSegmentCount;
                long segEnd = (fileSize * (s + 1)) / ChunkSegmentCount - 1;
                bool coveredDone = false;
                bool coveredActive = false;

                for (int c = 0; c < chunks.Count; c++)
                {
                    ChunkSnapshot ch = chunks[c];
                    long doneEnd = ch.Start + ch.Done - 1;
                    if (doneEnd >= segStart && ch.Start <= segEnd)
                    {
                        if (doneEnd >= (segStart + segEnd) / 2) coveredDone = true;
                        else coveredActive = true;
                    }
                    else if (ch.State == NetState.Download && Math.Abs(doneEnd - segStart) < (fileSize / ChunkSegmentCount + 65536))
                    {
                        coveredActive = true;
                    }
                }

                if (coveredDone)
                    v.ChunkSegments[s].Background = new SolidColorBrush(Color.FromRgb(249, 115, 22));
                else if (coveredActive)
                    v.ChunkSegments[s].Background = new SolidColorBrush(Color.FromRgb(253, 186, 116));
                else
                    v.ChunkSegments[s].Background = new SolidColorBrush(Color.FromRgb(34, 34, 40));
            }
        }

        private void RebuildTaskActions(TaskCardView v)
        {
            v.ActionsPanel.Children.Clear();
            DownloadTaskItem item = v.Item;

            if (item.State == TaskLoadState.Loading || item.State == TaskLoadState.Waiting)
            {
                v.ProgFill.Background = (Brush)FindResource("FluxAccentGradient");
                Button btnCancel = MakeSmallBtn("取消");
                btnCancel.Click += (s, e) => item.Cancel();
                v.ActionsPanel.Children.Add(btnCancel);
            }
            else if (item.State == TaskLoadState.Finished)
            {
                v.ProgFill.Background = (Brush)FindResource("AccentEmerald");

                bool isStreamTask = item.NetFile != null && item.NetFile.StreamMode;
                if (isStreamTask)
                {
                    Button btnDownloads = MakeSmallBtn("下载目录");
                    btnDownloads.ToolTip = "打开系统默认下载文件夹";
                    btnDownloads.Click += (s, e) =>
                    {
                        try
                        {
                            string dl = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                            Process.Start("explorer.exe", "\"" + dl + "\"");
                        }
                        catch { }
                    };
                    Button btnDelStream = MakeSmallBtn("✕");
                    btnDelStream.Click += (s, e) => { DownloadEngine.RemoveTask(item.Id); RefreshLiveUi(); };
                    v.ActionsPanel.Children.Add(btnDownloads);
                    v.ActionsPanel.Children.Add(btnDelStream);
                }
                else
                {
                    Button btnOpen = MakeSmallBtn("打开");
                    btnOpen.Click += (s, e) =>
                    {
                        try { if (File.Exists(item.LocalPath)) Process.Start(new ProcessStartInfo { FileName = item.LocalPath, UseShellExecute = true }); }
                        catch (Exception ex) { ShowToast("打开失败：" + ex.Message, true); }
                    };

                    Button btnFolder = MakeSmallBtn("定位");
                    btnFolder.Click += (s, e) =>
                    {
                        try
                        {
                            if (File.Exists(item.LocalPath)) Process.Start("explorer.exe", "/select,\"" + item.LocalPath + "\"");
                            else Process.Start("explorer.exe", "\"" + item.FolderPath + "\"");
                        }
                        catch { }
                    };

                    Button btnHash = MakeSmallBtn("SHA256");
                    btnHash.ToolTip = "计算并复制文件 SHA-256 校验值";
                    btnHash.Click += async (s, e) =>
                    {
                        string sha = await Task.Run(() => item.EnsureSha256());
                        if (!string.IsNullOrEmpty(sha))
                        {
                            Clipboard.SetText(sha);
                            ShowToast("已复制 SHA-256: " + sha.Substring(0, 16) + "...", false);
                        }
                    };

                    Button btnDel = MakeSmallBtn("✕");
                    btnDel.Click += (s, e) => { DownloadEngine.RemoveTask(item.Id); RefreshLiveUi(); };

                    v.ActionsPanel.Children.Add(btnOpen);
                    v.ActionsPanel.Children.Add(btnFolder);
                    v.ActionsPanel.Children.Add(btnHash);
                    v.ActionsPanel.Children.Add(btnDel);
                }
            }
            else
            {
                v.ProgFill.Background = (Brush)FindResource(item.State == TaskLoadState.Failed ? "AccentDanger" : "TextMuted");

                Button btnRetry = MakeSmallBtn("重试");
                btnRetry.Click += (s, e) => { item.Retry(); RefreshLiveUi(); };

                Button btnDel = MakeSmallBtn("✕");
                btnDel.Click += (s, e) => { DownloadEngine.RemoveTask(item.Id); RefreshLiveUi(); };

                v.ActionsPanel.Children.Add(btnRetry);
                v.ActionsPanel.Children.Add(btnDel);
            }
        }

        private Button MakeSmallBtn(string text)
        {
            return new Button
            {
                Style = (Style)FindResource("GhostDarkButton"),
                Content = text,
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                Margin = new Thickness(6, 0, 0, 0),
                FontSize = 12
            };
        }

        private static Color GetCategoryColor(string ext)
        {
            if (ext == "ZIP" || ext == "7Z" || ext == "RAR" || ext == "TAR" || ext == "GZ")
                return Color.FromRgb(249, 115, 22);
            if (ext == "EXE" || ext == "MSI" || ext == "APK")
                return Color.FromRgb(244, 244, 245);
            if (ext == "MP4" || ext == "MKV" || ext == "WEBM" || ext == "MP3")
                return Color.FromRgb(251, 146, 60);
            if (ext == "ISO" || ext == "IMG" || ext == "VHDX")
                return Color.FromRgb(34, 197, 94);
            return Color.FromRgb(161, 161, 170);
        }

        private static Color GetSourceBadgeColor(string src)
        {
            if (src != null && src.Contains("Agent")) return Color.FromRgb(251, 146, 60);
            if (src != null && src.Contains("浏览器")) return Color.FromRgb(249, 115, 22);
            if (src != null && src.Contains("CLI")) return Color.FromRgb(212, 212, 216);
            return Color.FromRgb(161, 161, 170);
        }

        private void BtnOpenDefaultFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(FluxConfig.DefaultSaveDir);
                Process.Start("explorer.exe", "\"" + FluxConfig.DefaultSaveDir + "\"");
            }
            catch { }
        }

        private void BtnClearDone_Click(object sender, RoutedEventArgs e)
        {
            foreach (var t in DownloadEngine.GetTasksSnapshot())
            {
                if (t.State == TaskLoadState.Finished || t.State == TaskLoadState.Failed || t.State == TaskLoadState.Aborted)
                    DownloadEngine.RemoveTask(t.Id);
            }
            RefreshLiveUi();
        }

        // ==================== BROWSER & AGENT HUB ACTIONS ====================
        private void BtnOpenExtDir_Click(object sender, RoutedEventArgs e)
        {
            string appDir = AppDomain.CurrentDomain.BaseDirectory;
            string extDir = System.IO.Path.Combine(appDir, "BrowserExtension");
            if (!Directory.Exists(extDir))
            {
                // Fallback when running from dev bin\Release
                string devExt = System.IO.Path.GetFullPath(System.IO.Path.Combine(appDir, @"..\..\..\BrowserExtension"));
                if (Directory.Exists(devExt)) extDir = devExt;
            }
            if (Directory.Exists(extDir))
                Process.Start("explorer.exe", "\"" + extDir + "\"");
            else
                ShowToast("未找到 BrowserExtension 目录", true);
        }

        private void BtnCopyEdgeExtUrl_Click(object sender, RoutedEventArgs e)
        {
            Clipboard.SetText("edge://extensions");
            ShowToast("已复制 edge://extensions，请在 Edge 地址栏粘贴打开", false);
        }

        private void BtnCopyChromeExtUrl_Click(object sender, RoutedEventArgs e)
        {
            Clipboard.SetText("chrome://extensions");
            ShowToast("已复制 chrome://extensions，请在 Chrome 地址栏粘贴打开", false);
        }

        private void BtnRegisterProtocol_Click(object sender, RoutedEventArgs e)
        {
            bool ok = FluxConfig.RegisterUrlProtocol();
            RefreshIntegrationViews();
            ShowToast(ok ? "✓ 已注册 fluxdown:// 浏览器唤醒协议" : "协议注册失败", !ok);
        }

        private void BtnCopyUserscript_Click(object sender, RoutedEventArgs e)
        {
            int port = App.ApiServer != null && App.ApiServer.BoundPort > 0 ? App.ApiServer.BoundPort : FluxConfig.ServerPort;
            string script =
                "// ==UserScript==\n" +
                "// @name         FluxDown 极速下载接管 (Alt + 左键点击任意链接)\n" +
                "// @namespace    https://fluxdown.local/\n" +
                "// @version      2.0.0\n" +
                "// @description  按住 Alt 点击网页任意下载链接，自动携带 Referer 投递到 FluxDown 64 线程引擎\n" +
                "// @match        *://*/*\n" +
                "// @grant        none\n" +
                "// ==/UserScript==\n" +
                "(function() {\n" +
                "  document.addEventListener('click', function(e) {\n" +
                "    if (!e.altKey) return;\n" +
                "    var a = e.target.closest('a[href]');\n" +
                "    if (!a || !/^https?:/i.test(a.href)) return;\n" +
                "    e.preventDefault(); e.stopPropagation();\n" +
                "    fetch('http://127.0.0.1:" + port + "/api/v1/tasks', {\n" +
                "      method: 'POST',\n" +
                "      headers: {'Content-Type': 'application/json'},\n" +
                "      body: JSON.stringify({ url: a.href, referer: location.href, source: '浏览器接管', show_window: true })\n" +
                "    }).catch(function() {\n" +
                "      location.href = 'fluxdown://download?url=' + encodeURIComponent(a.href) + '&referer=' + encodeURIComponent(location.href);\n" +
                "    });\n" +
                "  }, true);\n" +
                "})();";
            Clipboard.SetText(script);
            ShowToast("✓ 已复制油猴脚本！按住 Alt 点击网页链接即可调用 FluxDown", false);
        }

        private void BtnRegisterAgentMcp_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string path = FluxConfig.RegisterAgentIntegration();
                RefreshIntegrationViews();
                ShowToast("✓ 已成功写入 MCP 与 Skill 配置：" + path, false);
            }
            catch (Exception ex)
            {
                ShowToast("注册失败：" + ex.Message, true);
            }
        }

        private void BtnCopyMcpJson_Click(object sender, RoutedEventArgs e)
        {
            Clipboard.SetText(FluxConfig.GetMcpSnippetJson());
            ShowToast("✓ 已复制 MCP 配置 JSON 到剪贴板", false);
        }

        private void BtnCopyOpenApi_Click(object sender, RoutedEventArgs e)
        {
            int port = App.ApiServer != null && App.ApiServer.BoundPort > 0 ? App.ApiServer.BoundPort : FluxConfig.ServerPort;
            Clipboard.SetText("http://127.0.0.1:" + port + "/openapi.json");
            ShowToast("✓ 已复制 OpenAPI 规范地址", false);
        }

        // ==================== SETTINGS VIEW ====================
        private void SliderMaxThreads_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            int val = (int)Math.Round(SliderMaxThreads.Value);
            if (LabMaxThreadsVal != null) LabMaxThreadsVal.Text = val.ToString();
            if (!_initialized) return;
            FluxConfig.MaxThreads = val;
            FluxConfig.Save();
        }

        private void SliderSpeedCap_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            int val = (int)Math.Round(SliderSpeedCap.Value);
            if (!_initialized)
            {
                if (LabSpeedCapVal != null) LabSpeedCapVal.Text = FluxConfig.FormatSpeedLimitText();
                return;
            }
            FluxConfig.SpeedLimitSlider = val;
            if (LabSpeedCapVal != null) LabSpeedCapVal.Text = FluxConfig.FormatSpeedLimitText();
            FluxConfig.Save();
        }

        private void TxtSettingsDefaultDir_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_initialized) return;
            if (string.IsNullOrEmpty(ValidatorsAndUtils.ValidateFolderPath(TxtSettingsDefaultDir.Text)))
            {
                FluxConfig.DefaultSaveDir = TxtSettingsDefaultDir.Text.Replace('/', '\\').TrimEnd('\\') + "\\";
                TxtSaveDir.Text = FluxConfig.DefaultSaveDir;
                FluxConfig.Save();
            }
        }

        private void BtnSettingsPickDir_Click(object sender, RoutedEventArgs e)
        {
            string picked = ValidatorsAndUtils.PickFolderDialog(this, "选择默认下载保存目录", TxtSettingsDefaultDir.Text);
            if (!string.IsNullOrEmpty(picked)) TxtSettingsDefaultDir.Text = picked;
        }

        private void TxtSettingsUa_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_initialized) return;
            if (!string.IsNullOrWhiteSpace(TxtSettingsUa.Text))
            {
                FluxConfig.CustomUserAgent = TxtSettingsUa.Text.Trim();
                FluxConfig.Save();
            }
        }

        private void ChkBehavior_Changed(object sender, RoutedEventArgs e)
        {
            if (!_initialized) return;
            FluxConfig.MinimizeToTray = ChkMinimizeTray.IsChecked == true;
            FluxConfig.SoundOnComplete = ChkSoundComplete.IsChecked == true;
            FluxConfig.Save();
        }

        private void ShowToast(string text, bool isError)
        {
            TxtToastBanner.Text = text;
            ToastBanner.BorderBrush = new SolidColorBrush(isError ? Color.FromRgb(239, 68, 68) : Color.FromRgb(249, 115, 22));
            ToastBanner.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Start();
        }
    }
}
