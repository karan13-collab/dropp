using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Threading.Tasks;
using dropp.Windows.Core.Diagnostics;
using dropp.Windows.Services;

namespace dropp.Windows.UI
{
    public sealed partial class MobileDesktopWindow : Window
    {
        private static MobileDesktopWindow? _activeInstance;

        private readonly ObservableCollection<AndroidAppInfo> _pinnedApps = new();
        private readonly ObservableCollection<AndroidAppInfo> _drawerApps = new();
        private readonly ObservableCollection<MobileDesktopSession> _openSessions = new();
        private readonly ObservableCollection<DesktopNotificationItem> _notifications = new();

        private sealed class EmbeddedAppFrameHost
        {
            public string SessionId { get; set; } = "";
            public string PackageName { get; set; } = "";
            public Border RootBorder { get; set; } = null!;
            public Button MaxRestoreBtn { get; set; } = null!;
            public double X { get; set; }
            public double Y { get; set; }
            public double Width { get; set; }
            public double Height { get; set; }
            public double RestoreX { get; set; }
            public double RestoreY { get; set; }
            public double RestoreWidth { get; set; }
            public double RestoreHeight { get; set; }
            public bool IsMaximized { get; set; }
            public bool IsMinimized { get; set; }
        }

        private readonly Dictionary<string, EmbeddedAppFrameHost> _embeddedFrames = new();
        private int _zIndexCounter = 10;

        private List<AndroidAppInfo> _allApps = new();
        private HashSet<string> _pinnedPackages = new(StringComparer.OrdinalIgnoreCase);
        private DesktopLaunchOptions _launchOptions = new();
        private readonly DispatcherTimer _clockTimer;
        private IntPtr _hwnd = IntPtr.Zero;
        private int _cascadeIndex = 0;

        // Embedded debugging-free Wi-Fi stream state
        private SoftwareBitmapSource? _embeddedWifiBitmapSource;
        private bool _isUpdatingWifiFrame = false;
        private bool _isWifiPointerDown = false;
        private global::Windows.Foundation.Point _wifiDownPt;
        private DateTime _wifiDownUtc;

        private static readonly string PinnedAppsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Dropp", "desktop_pinned_apps.json");

        private static readonly string[] DefaultFavoriteKeywords =
        {
            "chrome", "whatsapp", "instagram", "youtube", "settings",
            "spotify", "gmail", "camera", "calendar", "notes", "keep", "gallery", "photos"
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hWnd);

        public static void OpenOrFocus(DesktopLaunchOptions options)
        {
            if (_activeInstance != null)
            {
                _activeInstance._launchOptions = options;
                _activeInstance.Activate();
                return;
            }

            var win = new MobileDesktopWindow(options);
            _activeInstance = win;
            win.Activate();
        }

        public static void UpdateActiveOptions(DesktopLaunchOptions options)
        {
            if (_activeInstance != null)
            {
                _activeInstance._launchOptions = options;
            }
        }

        private MobileDesktopWindow(DesktopLaunchOptions options)
        {
            _launchOptions = options;
            this.InitializeComponent();

            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd);
            var appWindow = AppWindow.GetFromWindowId(windowId);
            if (appWindow?.Presenter is OverlappedPresenter presenter)
            {
                presenter.Maximize();
            }

            DesktopShortcutsGrid.ItemsSource = _pinnedApps;
            DrawerAppsGridView.ItemsSource = _drawerApps;
            TaskbarSessionsList.ItemsSource = _openSessions;
            NotificationsListView.ItemsSource = _notifications;

            LoadPinnedPackages();

            MobileDesktopService.Instance.AppsCatalogUpdated += OnAppsCatalogUpdated;
            MobileDesktopService.Instance.SessionsChanged += OnSessionsChanged;
            MobileDesktopService.Instance.NotificationsChanged += OnNotificationsChanged;
            MobileDesktopService.Instance.DeviceStatusUpdated += OnDeviceStatusUpdated;
            MobileDesktopService.Instance.StateChanged += OnEngineStateChanged;
            MobileDesktopService.Instance.AudioStatusUpdated += OnAudioStatusUpdated;
            AppStreamService.Instance.FrameReceived += OnEmbeddedWifiFrameReceived;
            AppStreamService.Instance.StatusUpdated += OnEmbeddedWifiStatusUpdated;

            this.Closed += MobileDesktopWindow_Closed;

            _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _clockTimer.Tick += (_, _) => UpdateClock();
            _clockTimer.Start();
            UpdateClock();

            // Populate immediately from existing cached data & refresh live phone state in background
            var cachedApps = MobileDesktopService.Instance.AppsCatalog;
            if (cachedApps.Count > 0)
            {
                OnAppsCatalogUpdated(new List<AndroidAppInfo>(cachedApps));
            }
            OnSessionsChanged(MobileDesktopService.Instance.GetActiveSessions());
            OnNotificationsChanged(MobileDesktopService.Instance.GetNotifications());
            if (MobileDesktopService.Instance.DeviceStatus != null)
            {
                OnDeviceStatusUpdated(MobileDesktopService.Instance.DeviceStatus);
            }

            _ = Task.Run(async () =>
            {
                await MobileDesktopService.Instance.EnsureEngineInstalledAsync();
                await MobileDesktopService.Instance.EnsureWirelessTransportAsync();
                await MobileDesktopService.Instance.RequestDesktopStatusAsync();
                if (MobileDesktopService.Instance.AppsCatalog.Count == 0)
                {
                    await MobileDesktopService.Instance.RequestAppsCatalogAsync(forceRefresh: false);
                }
                await MobileDesktopService.Instance.RequestActiveNotificationsAsync();
                var (cur, max) = await MobileDesktopService.Instance.GetMediaVolumeAsync();
                DispatcherQueue.TryEnqueue(() => UpdateVolumeDisplay(cur, max));
                DispatcherQueue.TryEnqueue(() => UpdateRingerDisplay(MobileDesktopService.Instance.CurrentRingerMode));
            });
        }

        private void MobileDesktopWindow_Closed(object sender, WindowEventArgs args)
        {
            _clockTimer.Stop();
            MobileDesktopService.Instance.AppsCatalogUpdated -= OnAppsCatalogUpdated;
            MobileDesktopService.Instance.SessionsChanged -= OnSessionsChanged;
            MobileDesktopService.Instance.NotificationsChanged -= OnNotificationsChanged;
            MobileDesktopService.Instance.DeviceStatusUpdated -= OnDeviceStatusUpdated;
            MobileDesktopService.Instance.StateChanged -= OnEngineStateChanged;
            MobileDesktopService.Instance.AudioStatusUpdated -= OnAudioStatusUpdated;
            AppStreamService.Instance.FrameReceived -= OnEmbeddedWifiFrameReceived;
            AppStreamService.Instance.StatusUpdated -= OnEmbeddedWifiStatusUpdated;
            _ = AppStreamService.Instance.StopAppStreamAsync();

            // Close all floating Android virtual display windows cleanly when exiting Mobile Desktop
            MobileDesktopService.Instance.StopAllSessions();

            if (_activeInstance == this)
            {
                _activeInstance = null;
            }
        }

        private void UpdateClock()
        {
            var now = DateTime.Now;
            HomeClockText.Text = now.ToString("HH:mm");
            HomeDateText.Text = now.ToString("dddd, MMMM d");
            TaskbarClockText.Text = now.ToString("HH:mm");
            TaskbarDateText.Text = now.ToString("dd MMM");
        }

        private void UpdateVolumeDisplay(int current, int max)
        {
            TaskbarVolumeText.Text = current >= 0 ? $"{current}/{max}" : "--";
        }

        private void UpdateRingerDisplay(string mode)
        {
            switch (mode.ToUpperInvariant())
            {
                case "VIBRATE":
                    RingerModeIcon.Glyph = "\uE877"; // Vibrate
                    RingerModeText.Text = "Vibrate";
                    break;
                case "SILENT":
                    RingerModeIcon.Glyph = "\uE7ED"; // RingerSilent
                    RingerModeText.Text = "Silent";
                    break;
                default:
                    RingerModeIcon.Glyph = "\uEA8F"; // Ringer
                    RingerModeText.Text = "Ring";
                    break;
            }
        }

        private void OnAudioStatusUpdated(int current, int max, string ringerMode)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdateVolumeDisplay(current, max);
                UpdateRingerDisplay(ringerMode);
            });
        }

        private void OnEngineStateChanged(MobileDesktopEngineState state)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                var status = MobileDesktopService.Instance.DeviceStatus;
                string model = status != null && !string.IsNullOrWhiteSpace(status.DeviceModel)
                    ? $"{status.DeviceModel} (Android {status.AndroidRelease})"
                    : "Android Phone";
                string modeLabel = state.WirelessBridgeConnected
                    ? $"Pro Multi-Window (ADB {state.ActiveSerial})"
                    : (!string.IsNullOrEmpty(state.ActiveSerial)
                        ? $"Pro Multi-Window (USB {state.ActiveSerial})"
                        : (MobileDesktopService.Instance.IsWifiPeerConnected
                            ? "Standard Wi-Fi Mode (No Debugging Needed)"
                            : "Waiting for Dropp Android on Wi-Fi"));
                HomeDeviceText.Text = $"{model} • {modeLabel}";
            });
        }

        private void OnDeviceStatusUpdated(DesktopDeviceStatus status)
        {
            OnEngineStateChanged(MobileDesktopService.Instance.State);
        }

        private void OnAppsCatalogUpdated(List<AndroidAppInfo> apps)
        {
            DispatcherQueue.TryEnqueue(async () =>
            {
                foreach (var app in apps)
                {
                    if (app.IconSource == null && !string.IsNullOrEmpty(app.IconBase64))
                    {
                        try
                        {
                            byte[] bytes = Convert.FromBase64String(app.IconBase64);
                            using var ms = new global::Windows.Storage.Streams.InMemoryRandomAccessStream();
                            await ms.WriteAsync(bytes.AsBuffer());
                            ms.Seek(0);
                            var bmp = new BitmapImage();
                            await bmp.SetSourceAsync(ms);
                            app.IconSource = bmp;
                        }
                        catch { }
                    }
                }

                _allApps = apps;
                DrawerAppsCountText.Text = $"({apps.Count})";
                RebuildPinnedShortcuts();
                FilterDrawerApps();
            });
        }

        private void OnSessionsChanged(IReadOnlyList<MobileDesktopSession> sessions)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _openSessions.Clear();
                var activeIds = new HashSet<string>();
                foreach (var s in sessions.Where(x => x.Mode == "App"))
                {
                    _openSessions.Add(s);
                    activeIds.Add(s.Id);
                }

                // Clean up modern Fluent frames for any closed/exited sessions
                var staleIds = _embeddedFrames.Keys.Where(id => !activeIds.Contains(id)).ToList();
                foreach (var stale in staleIds)
                {
                    if (_embeddedFrames.TryGetValue(stale, out var host))
                    {
                        DesktopWindowsCanvas.Children.Remove(host.RootBorder);
                        _embeddedFrames.Remove(stale);
                    }
                }

                NoOpenAppsHintText.Visibility = _openSessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            });
        }

        private void OnNotificationsChanged(IReadOnlyList<DesktopNotificationItem> items)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _notifications.Clear();
                foreach (var item in items)
                {
                    _notifications.Add(item);
                }
                NoNotificationsText.Visibility = _notifications.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                NotificationsCountText.Text = _notifications.Count.ToString();
                NotificationsCountBadge.Visibility = _notifications.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            });
        }

        #region Pinned Desktop Shortcuts & App Drawer

        private void LoadPinnedPackages()
        {
            try
            {
                if (File.Exists(PinnedAppsPath))
                {
                    var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(PinnedAppsPath));
                    if (list != null)
                    {
                        _pinnedPackages = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
                    }
                }
            }
            catch { }
        }

        private void SavePinnedPackages()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PinnedAppsPath)!);
                File.WriteAllText(PinnedAppsPath, JsonSerializer.Serialize(_pinnedPackages.ToList()));
            }
            catch { }
        }

        private double GetDpiScale()
        {
            uint dpi = GetDpiForWindow(_hwnd);
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }

        private int GetTaskbarPixelHeight()
        {
            return (int)Math.Ceiling(62 * GetDpiScale());
        }

        private void SetOverlaysEmbeddedVisibility(bool showEmbedded)
        {
            foreach (var host in _embeddedFrames.Values)
            {
                bool shouldShow = showEmbedded && !host.IsMinimized;
                host.RootBorder.Visibility = shouldShow ? Visibility.Visible : Visibility.Collapsed;
                MobileDesktopService.Instance.SetSessionVisible(host.SessionId, shouldShow);
            }
        }

        private void SyncEmbeddedFrameToHwnd(EmbeddedAppFrameHost host, bool bringToTop)
        {
            Canvas.SetLeft(host.RootBorder, host.X);
            Canvas.SetTop(host.RootBorder, host.Y);
            host.RootBorder.Width = host.Width;
            host.RootBorder.Height = host.Height;

            if (bringToTop)
            {
                Canvas.SetZIndex(host.RootBorder, ++_zIndexCounter);
            }

            if (host.IsMinimized || host.RootBorder.Visibility != Visibility.Visible) return;

            double scale = GetDpiScale();
            // Leave a crisp 7px resize bezel on Left/Right and 10px on Bottom OUTSIDE the Win32 video HWND
            // so edge & corner resize handles are ALWAYS clickable and never covered by the video surface!
            const double sidePad = 7;
            const double topPad = 38;
            const double bottomPad = 10;

            int pxX = (int)Math.Round((host.X + sidePad) * scale);
            int pxY = (int)Math.Round((host.Y + topPad) * scale);
            int pxW = Math.Max(280, (int)Math.Round((host.Width - sidePad * 2) * scale));
            int pxH = Math.Max(200, (int)Math.Round((host.Height - topPad - bottomPad) * scale));

            MobileDesktopService.Instance.RepositionEmbeddedWindow(host.SessionId, pxX, pxY, pxW, pxH, bringToTop);
        }

        private EmbeddedAppFrameHost CreateModernFluentFrame(MobileDesktopSession session, AndroidAppInfo app, double x, double y, double width, double height)
        {
            var host = new EmbeddedAppFrameHost
            {
                SessionId = session.Id,
                PackageName = app.PackageName,
                X = x,
                Y = y,
                Width = width,
                Height = height,
                RestoreX = x,
                RestoreY = y,
                RestoreWidth = width,
                RestoreHeight = height
            };

            var rootBorder = new Border
            {
                Width = width,
                Height = height,
                CornerRadius = new CornerRadius(12),
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(248, 12, 18, 34)),
                BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(140, 96, 165, 250)),
                BorderThickness = new Thickness(1)
            };

            var outerGrid = new Grid();
            outerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(38) });
            outerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // Sleek Modern Windows 11 Title Bar
            var titleBar = new Grid
            {
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 16, 24, 44)),
                Padding = new Thickness(12, 0, 6, 0)
            };
            titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleLeft = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (app.IconSource != null)
            {
                titleLeft.Children.Add(new Image
                {
                    Source = app.IconSource,
                    Width = 18,
                    Height = 18,
                    Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform
                });
            }
            titleLeft.Children.Add(new TextBlock
            {
                Text = app.AppName,
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
                VerticalAlignment = VerticalAlignment.Center
            });
            titleBar.Children.Add(titleLeft);

            // Title bar modern action buttons (Back, Minimize, Maximize/Restore, Close)
            var btnPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center
            };

            Button MakeChromeBtn(string glyph, string tooltip) => new Button
            {
                Content = new FontIcon { Glyph = glyph, FontSize = 11 },
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(9, 6, 9, 6),
                CornerRadius = new CornerRadius(6)
            }.Also(b => ToolTipService.SetToolTip(b, tooltip));

            var backBtn = MakeChromeBtn("\uE72B", "Back");
            backBtn.Click += async (_, _) => await Task.Run(() => MobileDesktopService.Instance.SendBackToActiveSessionAsync(host.SessionId));

            var minBtn = MakeChromeBtn("\uE921", "Minimize");
            minBtn.Click += (_, _) =>
            {
                host.IsMinimized = true;
                host.RootBorder.Visibility = Visibility.Collapsed;
                MobileDesktopService.Instance.SetSessionVisible(host.SessionId, false);
            };

            var maxBtn = MakeChromeBtn("\uE922", "Maximize / Restore");
            host.MaxRestoreBtn = maxBtn;
            maxBtn.Click += (_, _) => ToggleMaximizeFrame(host);

            var closeBtn = MakeChromeBtn("\uE8BB", "Close");
            closeBtn.Click += (_, _) => MobileDesktopService.Instance.StopSession(host.SessionId);

            btnPanel.Children.Add(backBtn);
            btnPanel.Children.Add(minBtn);
            btnPanel.Children.Add(maxBtn);
            btnPanel.Children.Add(closeBtn);
            Grid.SetColumn(btnPanel, 1);
            titleBar.Children.Add(btnPanel);

            // Drag-to-move on Title Bar
            bool dragging = false;
            global::Windows.Foundation.Point dragStart = default;
            double startX = 0, startY = 0;

            titleBar.DoubleTapped += (_, _) => ToggleMaximizeFrame(host);
            titleBar.PointerPressed += (s, e) =>
            {
                if (e.OriginalSource is DependencyObject dep && IsInsideButton(dep, titleBar)) return;
                SyncEmbeddedFrameToHwnd(host, bringToTop: true);
                if (host.IsMaximized) return;
                dragging = true;
                dragStart = e.GetCurrentPoint(DesktopCanvasGrid).Position;
                startX = host.X;
                startY = host.Y;
                titleBar.CapturePointer(e.Pointer);
            };
            titleBar.PointerMoved += (s, e) =>
            {
                if (!dragging) return;
                var pt = e.GetCurrentPoint(DesktopCanvasGrid).Position;
                double maxX = Math.Max(0, DesktopCanvasGrid.ActualWidth - 160);
                double maxY = Math.Max(0, DesktopCanvasGrid.ActualHeight - 60);
                host.X = Math.Clamp(startX + (pt.X - dragStart.X), -host.Width + 160, maxX);
                host.Y = Math.Clamp(startY + (pt.Y - dragStart.Y), 0, maxY);
                SyncEmbeddedFrameToHwnd(host, bringToTop: false);
            };
            titleBar.PointerReleased += (s, e) =>
            {
                if (!dragging) return;
                dragging = false;
                titleBar.ReleasePointerCapture(e.Pointer);
                SyncEmbeddedFrameToHwnd(host, bringToTop: true);
            };

            outerGrid.Children.Add(titleBar);

            // Middle + Bottom resize bezel grid: video HWND sits strictly inside (sidePad=7, topPad=38, bottomPad=10)
            // leaving live clickable resize edges on Left, Right, Bottom, and Bottom-Left / Bottom-Right corners!
            var bodyGrid = new Grid
            {
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 10, 15, 28))
            };
            bodyGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            bodyGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
            bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7) });
            bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7) });
            Grid.SetRow(bodyGrid, 1);

            var videoBackdrop = new Border
            {
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 5, 8, 16))
            };
            Grid.SetRow(videoBackdrop, 0);
            Grid.SetColumn(videoBackdrop, 1);
            bodyGrid.Children.Add(videoBackdrop);

            void AttachResizeHandle(FrameworkElement handle, int edgeX, int edgeY, Microsoft.UI.Input.InputSystemCursorShape cursorShape, string tip)
            {
                ToolTipService.SetToolTip(handle, tip);
                handle.SetCursorShape(cursorShape);

                bool isResizing = false;
                global::Windows.Foundation.Point startPt = default;
                double sX = 0, sY = 0, sW = 0, sH = 0;

                handle.PointerPressed += (_, e) =>
                {
                    if (host.IsMaximized) return;
                    SyncEmbeddedFrameToHwnd(host, bringToTop: true);
                    isResizing = true;
                    startPt = e.GetCurrentPoint(DesktopCanvasGrid).Position;
                    sX = host.X;
                    sY = host.Y;
                    sW = host.Width;
                    sH = host.Height;
                    handle.CapturePointer(e.Pointer);
                    e.Handled = true;
                };
                handle.PointerMoved += (_, e) =>
                {
                    if (!isResizing) return;
                    var pt = e.GetCurrentPoint(DesktopCanvasGrid).Position;
                    double dx = pt.X - startPt.X;
                    double dy = pt.Y - startPt.Y;
                    double canvasW = Math.Max(600, DesktopCanvasGrid.ActualWidth);
                    double canvasH = Math.Max(400, DesktopCanvasGrid.ActualHeight);

                    if (edgeX > 0)
                    {
                        host.Width = Math.Clamp(sW + dx, 420, canvasW - host.X);
                    }
                    else if (edgeX < 0)
                    {
                        double newW = Math.Clamp(sW - dx, 420, sX + sW);
                        host.X = sX + (sW - newW);
                        host.Width = newW;
                    }

                    if (edgeY > 0)
                    {
                        host.Height = Math.Clamp(sH + dy, 300, canvasH - host.Y);
                    }

                    SyncEmbeddedFrameToHwnd(host, bringToTop: false);
                };
                handle.PointerReleased += (_, e) =>
                {
                    if (!isResizing) return;
                    isResizing = false;
                    handle.ReleasePointerCapture(e.Pointer);
                    SyncEmbeddedFrameToHwnd(host, bringToTop: true);
                };
            }

            // Left edge resize handle
            var leftEdge = new Border { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent) };
            Grid.SetRow(leftEdge, 0);
            Grid.SetColumn(leftEdge, 0);
            AttachResizeHandle(leftEdge, -1, 0, Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast, "Drag to resize width");
            bodyGrid.Children.Add(leftEdge);

            // Right edge resize handle
            var rightEdge = new Border { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent) };
            Grid.SetRow(rightEdge, 0);
            Grid.SetColumn(rightEdge, 2);
            AttachResizeHandle(rightEdge, 1, 0, Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast, "Drag to resize width");
            bodyGrid.Children.Add(rightEdge);

            // Bottom edge resize bar (with subtle center grab indicator)
            var bottomEdge = new Grid { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 16, 24, 44)) };
            bottomEdge.Children.Add(new Border
            {
                Width = 44,
                Height = 3,
                CornerRadius = new CornerRadius(2),
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(120, 148, 163, 184)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetRow(bottomEdge, 1);
            Grid.SetColumn(bottomEdge, 1);
            AttachResizeHandle(bottomEdge, 0, 1, Microsoft.UI.Input.InputSystemCursorShape.SizeNorthSouth, "Drag to resize height");
            bodyGrid.Children.Add(bottomEdge);

            // Bottom-Left corner resize handle
            var bottomLeftCorner = new Border
            {
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 16, 24, 44)),
                CornerRadius = new CornerRadius(0, 0, 0, 11)
            };
            Grid.SetRow(bottomLeftCorner, 1);
            Grid.SetColumn(bottomLeftCorner, 0);
            AttachResizeHandle(bottomLeftCorner, -1, 1, Microsoft.UI.Input.InputSystemCursorShape.SizeNortheastSouthwest, "Drag corner to resize");
            bodyGrid.Children.Add(bottomLeftCorner);

            // Bottom-Right corner resize handle (visible accent pill grip)
            var bottomRightCorner = new Border
            {
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(220, 59, 130, 246)),
                CornerRadius = new CornerRadius(3, 0, 11, 0)
            };
            Grid.SetRow(bottomRightCorner, 1);
            Grid.SetColumn(bottomRightCorner, 2);
            AttachResizeHandle(bottomRightCorner, 1, 1, Microsoft.UI.Input.InputSystemCursorShape.SizeNorthwestSoutheast, "Drag corner to resize");
            bodyGrid.Children.Add(bottomRightCorner);

            outerGrid.Children.Add(bodyGrid);

            rootBorder.Child = outerGrid;
            host.RootBorder = rootBorder;

            DesktopWindowsCanvas.Children.Add(rootBorder);
            _embeddedFrames[session.Id] = host;
            SyncEmbeddedFrameToHwnd(host, bringToTop: true);
            return host;
        }

        private void ToggleMaximizeFrame(EmbeddedAppFrameHost host)
        {
            if (host.IsMaximized)
            {
                host.IsMaximized = false;
                host.X = host.RestoreX;
                host.Y = host.RestoreY;
                host.Width = host.RestoreWidth;
                host.Height = host.RestoreHeight;
                if (host.MaxRestoreBtn.Content is FontIcon fi) fi.Glyph = "\uE922";
            }
            else
            {
                host.RestoreX = host.X;
                host.RestoreY = host.Y;
                host.RestoreWidth = host.Width;
                host.RestoreHeight = host.Height;
                host.IsMaximized = true;
                host.X = 6;
                host.Y = 6;
                host.Width = Math.Max(640, DesktopCanvasGrid.ActualWidth - 12);
                host.Height = Math.Max(420, DesktopCanvasGrid.ActualHeight - 12);
                if (host.MaxRestoreBtn.Content is FontIcon fi) fi.Glyph = "\uE923";
            }
            SyncEmbeddedFrameToHwnd(host, bringToTop: true);
        }

        private static bool IsInsideButton(DependencyObject src, DependencyObject stopAt)
        {
            var cur = src;
            while (cur != null && cur != stopAt)
            {
                if (cur is Button) return true;
                cur = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(cur);
            }
            return false;
        }

        private void RebuildPinnedShortcuts()
        {
            _pinnedApps.Clear();
            if (_allApps.Count == 0) return;

            if (_pinnedPackages.Count == 0)
            {
                // Pick smart default favorites from actually installed apps
                foreach (var kw in DefaultFavoriteKeywords)
                {
                    var match = _allApps.FirstOrDefault(a =>
                        !_pinnedPackages.Contains(a.PackageName) &&
                        (a.AppName.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                         a.PackageName.Contains(kw, StringComparison.OrdinalIgnoreCase)));
                    if (match != null)
                    {
                        _pinnedPackages.Add(match.PackageName);
                    }
                    if (_pinnedPackages.Count >= 9) break;
                }
                foreach (var app in _allApps.Take(9))
                {
                    if (_pinnedPackages.Count >= 9) break;
                    _pinnedPackages.Add(app.PackageName);
                }
            }

            foreach (var app in _allApps.Where(a => _pinnedPackages.Contains(a.PackageName)))
            {
                _pinnedApps.Add(app);
            }
        }

        private void FilterDrawerApps()
        {
            string query = DrawerSearchBox?.Text?.Trim() ?? "";
            _drawerApps.Clear();
            foreach (var app in _allApps)
            {
                if (string.IsNullOrEmpty(query) ||
                    app.AppName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    app.PackageName.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    _drawerApps.Add(app);
                }
            }
        }

        private void DrawerSearchBox_TextChanged(object sender, TextChangedEventArgs e) => FilterDrawerApps();

        private void DesktopCanvas_Tapped(object sender, TappedRoutedEventArgs e)
        {
            // Only dismiss overlays when clicking the empty desktop wallpaper, not when clicking buttons inside it
            if (e.OriginalSource is DependencyObject src)
            {
                var cur = src;
                while (cur != null && cur != DesktopCanvasGrid)
                {
                    if (cur is Button || cur is GridViewItem || cur is ListViewItem || cur is TextBox || cur is ComboBox)
                    {
                        return;
                    }
                    cur = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(cur);
                }
            }
            AppDrawerOverlay.Visibility = Visibility.Collapsed;
            NotificationsOverlay.Visibility = Visibility.Collapsed;
            SetOverlaysEmbeddedVisibility(true);
        }

        private void Overlay_ConsumeTap(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
        }

        private void AppDrawerToggleButton_Click(object sender, RoutedEventArgs e)
        {
            bool opening = AppDrawerOverlay.Visibility != Visibility.Visible;
            NotificationsOverlay.Visibility = Visibility.Collapsed;
            AppDrawerOverlay.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
            SetOverlaysEmbeddedVisibility(!opening);
            if (opening)
            {
                DrawerSearchBox.Focus(FocusState.Programmatic);
                if (_allApps.Count == 0)
                {
                    _ = Task.Run(() => MobileDesktopService.Instance.RequestAppsCatalogAsync(false));
                }
            }
        }

        private async void DesktopShortcutsGrid_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is AndroidAppInfo app)
            {
                await LaunchTabletAppInsideDesktopAsync(app);
            }
        }

        private async void DrawerAppsGridView_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is AndroidAppInfo app)
            {
                AppDrawerOverlay.Visibility = Visibility.Collapsed;
                SetOverlaysEmbeddedVisibility(true);
                await LaunchTabletAppInsideDesktopAsync(app);
            }
        }

        private async void LaunchDesktopApp_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuFlyoutItem item && item.Tag is string pkg)
            {
                var app = _allApps.FirstOrDefault(a => a.PackageName == pkg);
                if (app != null)
                {
                    AppDrawerOverlay.Visibility = Visibility.Collapsed;
                    SetOverlaysEmbeddedVisibility(true);
                    await LaunchTabletAppInsideDesktopAsync(app);
                }
            }
        }

        private void TogglePinDesktop_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuFlyoutItem item && item.Tag is string pkg)
            {
                if (_pinnedPackages.Contains(pkg)) _pinnedPackages.Remove(pkg);
                else _pinnedPackages.Add(pkg);
                SavePinnedPackages();
                RebuildPinnedShortcuts();
            }
        }

        private async Task LaunchTabletAppInsideDesktopAsync(AndroidAppInfo app)
        {
            AppDrawerOverlay.Visibility = Visibility.Collapsed;
            NotificationsOverlay.Visibility = Visibility.Collapsed;
            SetOverlaysEmbeddedVisibility(true);

            // If this app already has an open Fluent frame inside Desktop, just restore & focus it!
            var existingFrame = _embeddedFrames.Values.FirstOrDefault(f =>
                f.PackageName.Equals(app.PackageName, StringComparison.OrdinalIgnoreCase));
            if (existingFrame != null)
            {
                existingFrame.IsMinimized = false;
                existingFrame.RootBorder.Visibility = Visibility.Visible;
                SyncEmbeddedFrameToHwnd(existingFrame, bringToTop: true);
                return;
            }

            bool useAdb = MobileDesktopService.Instance.IsAdbAvailable;
            if (!useAdb)
            {
                string? serial = await Task.Run(() => MobileDesktopService.Instance.EnsureWirelessTransportAsync());
                useAdb = !string.IsNullOrEmpty(serial);
            }

            if (useAdb)
            {
                string resLabel = $"{_launchOptions.Width}×{_launchOptions.Height}";
                string codecLabel = (_launchOptions.VideoCodec.Equals("h265", StringComparison.OrdinalIgnoreCase) || _launchOptions.Width >= 3840) ? "H.265" : "H.264";
                HomeStatusHintText.Text = $"Opening {app.AppName} at {resLabel} ({_launchOptions.Dpi} DPI • {codecLabel} • {_launchOptions.BitrateMbps} Mbps)...";

                double canvasW = DesktopCanvasGrid.ActualWidth > 400 ? DesktopCanvasGrid.ActualWidth : 1280;
                double canvasH = DesktopCanvasGrid.ActualHeight > 300 ? DesktopCanvasGrid.ActualHeight : 720;

                // Generous modern desktop frame matching the selected 16:9 aspect ratio cleanly
                double frameW = Math.Clamp(canvasW * 0.82, 760, canvasW - 20);
                double frameH = Math.Clamp(canvasH * 0.88, 500, canvasH - 16);
                int offset = (_cascadeIndex % 4) * 32;
                _cascadeIndex++;
                double frameX = Math.Clamp(28 + offset, 8, Math.Max(8, canvasW - frameW - 8));
                double frameY = Math.Clamp(16 + (offset / 2), 8, Math.Max(8, canvasH - frameH - 8));

                double scale = GetDpiScale();
                int vidX = (int)Math.Round((frameX + 7) * scale);
                int vidY = (int)Math.Round((frameY + 38) * scale);
                int vidW = Math.Max(420, (int)Math.Round((frameW - 14) * scale));
                int vidH = Math.Max(300, (int)Math.Round((frameH - 48) * scale));

                var (ok, msg) = await Task.Run(() => MobileDesktopService.Instance.LaunchSingleAppAsync(
                    packageName: app.PackageName,
                    appName: app.AppName,
                    preset: AppWindowPreset.Landscape,
                    options: _launchOptions,
                    ownerHwnd: _hwnd,
                    embedInsideParent: true,
                    windowX: vidX,
                    windowY: vidY,
                    windowWidth: vidW,
                    windowHeight: vidH));

                if (ok)
                {
                    var launchedSession = MobileDesktopService.Instance.GetActiveSessions()
                        .FirstOrDefault(s => s.PackageName.Equals(app.PackageName, StringComparison.OrdinalIgnoreCase));
                    if (launchedSession != null && !_embeddedFrames.ContainsKey(launchedSession.Id))
                    {
                        CreateModernFluentFrame(launchedSession, app, frameX, frameY, frameW, frameH);
                    }
                    HomeStatusHintText.Text = $"{app.AppName} running at {resLabel} ({_launchOptions.Dpi} DPI • {codecLabel} • {_launchOptions.BitrateMbps} Mbps).";
                    return;
                }
            }

            // Debugging-free Standard Wi-Fi Mode — opens INSIDE MobileDesktopWindow
            HomeStatusHintText.Text = $"Streaming {app.AppName} inside Desktop (Standard Wi-Fi Mode — confirm prompt on phone if shown).";
            EmbeddedWifiAppTitle.Text = $"{app.AppName} (Wi-Fi Stream)";
            EmbeddedWifiStatusText.Text = $"Starting {app.AppName} — confirm share prompt on phone if shown...";
            EmbeddedWifiStatusOverlay.Visibility = Visibility.Visible;
            EmbeddedWifiAppPanel.Visibility = Visibility.Visible;
            await AppStreamService.Instance.StartAppStreamAsync(app);
        }

        private void OnEmbeddedWifiFrameReceived(global::Windows.Graphics.Imaging.SoftwareBitmap bitmap)
        {
            if (_isUpdatingWifiFrame || EmbeddedWifiAppPanel.Visibility != Visibility.Visible)
            {
                bitmap.Dispose();
                return;
            }
            _isUpdatingWifiFrame = true;
            DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    if (_embeddedWifiBitmapSource == null)
                    {
                        _embeddedWifiBitmapSource = new SoftwareBitmapSource();
                        EmbeddedWifiAppImage.Source = _embeddedWifiBitmapSource;
                    }
                    await _embeddedWifiBitmapSource.SetBitmapAsync(bitmap);
                    EmbeddedWifiStatusOverlay.Visibility = Visibility.Collapsed;
                }
                catch { }
                finally
                {
                    bitmap.Dispose();
                    _isUpdatingWifiFrame = false;
                }
            });
        }

        private void OnEmbeddedWifiStatusUpdated(AppStreamStatusEventArgs status)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (status.State == "STREAMING")
                {
                    EmbeddedWifiStatusOverlay.Visibility = Visibility.Collapsed;
                }
                else if (status.State == "STOPPED")
                {
                    EmbeddedWifiAppPanel.Visibility = Visibility.Collapsed;
                }
                else if (!string.IsNullOrWhiteSpace(status.Error))
                {
                    EmbeddedWifiStatusText.Text = status.Error;
                    EmbeddedWifiStatusOverlay.Visibility = Visibility.Visible;
                }
            });
        }

        private async void CloseEmbeddedWifiApp_Click(object sender, RoutedEventArgs e)
        {
            EmbeddedWifiAppPanel.Visibility = Visibility.Collapsed;
            await AppStreamService.Instance.StopAppStreamAsync();
        }

        private void EmbeddedWifiVideo_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            _isWifiPointerDown = true;
            _wifiDownPt = e.GetCurrentPoint(EmbeddedWifiAppImage).Position;
            _wifiDownUtc = DateTime.UtcNow;
        }

        private async void EmbeddedWifiVideo_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_isWifiPointerDown) return;
            _isWifiPointerDown = false;
            var upPt = e.GetCurrentPoint(EmbeddedWifiAppImage).Position;
            double w = EmbeddedWifiAppImage.ActualWidth;
            double h = EmbeddedWifiAppImage.ActualHeight;
            if (w <= 1 || h <= 1) return;

            float x1 = (float)Math.Clamp(_wifiDownPt.X / w, 0, 1);
            float y1 = (float)Math.Clamp(_wifiDownPt.Y / h, 0, 1);
            float x2 = (float)Math.Clamp(upPt.X / w, 0, 1);
            float y2 = (float)Math.Clamp(upPt.Y / h, 0, 1);
            double dx = upPt.X - _wifiDownPt.X;
            double dy = upPt.Y - _wifiDownPt.Y;
            double dist = Math.Sqrt(dx * dx + dy * dy);

            if (dist < 10)
                await AppStreamService.Instance.SendTapAsync(x2, y2);
            else
                await AppStreamService.Instance.SendSwipeAsync(x1, y1, x2, y2, (int)Math.Clamp((DateTime.UtcNow - _wifiDownUtc).TotalMilliseconds, 80, 600));
        }

        #endregion

        #region Bottom Taskbar Controls (Back, Home, Tile, Volume, Ringer, Notifications)

        private async void TaskbarBackButton_Click(object sender, RoutedEventArgs e)
        {
            await Task.Run(() => MobileDesktopService.Instance.SendBackToActiveSessionAsync());
        }

        private void TaskbarHomeButton_Click(object sender, RoutedEventArgs e)
        {
            AppDrawerOverlay.Visibility = Visibility.Collapsed;
            NotificationsOverlay.Visibility = Visibility.Collapsed;
            EmbeddedWifiAppPanel.Visibility = Visibility.Collapsed;
            foreach (var host in _embeddedFrames.Values)
            {
                host.IsMinimized = true;
                host.RootBorder.Visibility = Visibility.Collapsed;
            }
            MobileDesktopService.Instance.MinimizeAllSessionWindows();
        }

        private void TileWindowsButton_Click(object sender, RoutedEventArgs e)
        {
            AppDrawerOverlay.Visibility = Visibility.Collapsed;
            NotificationsOverlay.Visibility = Visibility.Collapsed;

            var frames = _embeddedFrames.Values.ToList();
            if (frames.Count == 0)
            {
                HomeStatusHintText.Text = "No Android apps are open yet — click All Apps or a shortcut to launch one.";
                return;
            }

            double canvasW = Math.Max(640, DesktopCanvasGrid.ActualWidth);
            double canvasH = Math.Max(420, DesktopCanvasGrid.ActualHeight);
            int count = frames.Count;
            int cols = count <= 3 ? count : (int)Math.Ceiling(Math.Sqrt(count));
            int rows = (int)Math.Ceiling((double)count / cols);
            double pad = 12;
            double cellW = Math.Max(360, (canvasW - pad * (cols + 1)) / cols);
            double cellH = Math.Max(300, (canvasH - pad * (rows + 1)) / rows);

            for (int i = 0; i < count; i++)
            {
                var host = frames[i];
                host.IsMinimized = false;
                host.IsMaximized = false;
                host.RootBorder.Visibility = Visibility.Visible;
                host.X = pad + (i % cols) * (cellW + pad);
                host.Y = pad + (i / cols) * (cellH + pad);
                host.Width = cellW;
                host.Height = cellH;
                if (host.MaxRestoreBtn.Content is FontIcon fi) fi.Glyph = "\uE922";
                SyncEmbeddedFrameToHwnd(host, bringToTop: true);
            }

            HomeStatusHintText.Text = $"Tiled {count} modern desktop app window(s) side-by-side.";
        }

        private void FocusTaskbarSession_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string sessionId)
            {
                AppDrawerOverlay.Visibility = Visibility.Collapsed;
                NotificationsOverlay.Visibility = Visibility.Collapsed;
                SetOverlaysEmbeddedVisibility(true);

                if (_embeddedFrames.TryGetValue(sessionId, out var host))
                {
                    host.IsMinimized = false;
                    host.RootBorder.Visibility = Visibility.Visible;
                    SyncEmbeddedFrameToHwnd(host, bringToTop: true);
                }
                else
                {
                    MobileDesktopService.Instance.FocusSessionWindow(sessionId);
                }
            }
        }

        private void CloseTaskbarSession_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string sessionId)
            {
                MobileDesktopService.Instance.StopSession(sessionId);
            }
        }

        private async void VolumeDownButton_Click(object sender, RoutedEventArgs e)
        {
            var (cur, max) = await Task.Run(() => MobileDesktopService.Instance.AdjustVolumeAsync(increase: false));
            UpdateVolumeDisplay(cur, max);
        }

        private async void VolumeUpButton_Click(object sender, RoutedEventArgs e)
        {
            var (cur, max) = await Task.Run(() => MobileDesktopService.Instance.AdjustVolumeAsync(increase: true));
            UpdateVolumeDisplay(cur, max);
        }

        private async void RingerToggleButton_Click(object sender, RoutedEventArgs e)
        {
            string mode = await Task.Run(() => MobileDesktopService.Instance.CycleRingerModeAsync());
            UpdateRingerDisplay(mode);
        }

        private void NotificationsToggleButton_Click(object sender, RoutedEventArgs e)
        {
            bool opening = NotificationsOverlay.Visibility != Visibility.Visible;
            AppDrawerOverlay.Visibility = Visibility.Collapsed;
            NotificationsOverlay.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
            SetOverlaysEmbeddedVisibility(!opening);
            if (opening)
            {
                _ = Task.Run(() => MobileDesktopService.Instance.RequestActiveNotificationsAsync());
            }
        }

        private void RefreshNotifications_Click(object sender, RoutedEventArgs e)
        {
            _ = Task.Run(() => MobileDesktopService.Instance.RequestActiveNotificationsAsync());
        }

        private void ClearAllNotifications_Click(object sender, RoutedEventArgs e)
        {
            _ = Task.Run(() => MobileDesktopService.Instance.ClearAllNotificationsAsync());
        }

        private void DismissNotification_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string key)
            {
                _ = Task.Run(() => MobileDesktopService.Instance.DismissNotificationAsync(key));
            }
        }

        private async void OpenNotificationApp_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string pkg && !string.IsNullOrWhiteSpace(pkg))
            {
                NotificationsOverlay.Visibility = Visibility.Collapsed;
                var app = _allApps.FirstOrDefault(a => a.PackageName.Equals(pkg, StringComparison.OrdinalIgnoreCase))
                          ?? new AndroidAppInfo { PackageName = pkg, AppName = pkg };
                await LaunchTabletAppInsideDesktopAsync(app);
            }
        }

        private void RefreshAppsInDrawer_Click(object sender, RoutedEventArgs e)
        {
            _ = Task.Run(() => MobileDesktopService.Instance.RequestAppsCatalogAsync(forceRefresh: true));
        }

        private async void RefreshDesktopData_Click(object sender, RoutedEventArgs e)
        {
            HomeStatusHintText.Text = "Syncing apps, notifications, and volume from phone...";
            await Task.Run(async () =>
            {
                await MobileDesktopService.Instance.EnsureWirelessTransportAsync();
                await MobileDesktopService.Instance.RequestDesktopStatusAsync();
                await MobileDesktopService.Instance.RequestAppsCatalogAsync(forceRefresh: true);
                await MobileDesktopService.Instance.RequestActiveNotificationsAsync();
                var (cur, max) = await MobileDesktopService.Instance.GetMediaVolumeAsync();
                DispatcherQueue.TryEnqueue(() => UpdateVolumeDisplay(cur, max));
            });
            HomeStatusHintText.Text = "Synced with phone — open multiple Android apps in floating resizable windows.";
        }

        #endregion
    }

    internal static class FluentFrameExtensions
    {
        public static T Also<T>(this T obj, Action<T> configure)
        {
            configure(obj);
            return obj;
        }

        private static readonly System.Reflection.PropertyInfo? ProtectedCursorProp =
            typeof(UIElement).GetProperty("ProtectedCursor", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        public static void SetCursorShape(this UIElement element, Microsoft.UI.Input.InputSystemCursorShape shape)
        {
            try
            {
                var cursor = Microsoft.UI.Input.InputSystemCursor.Create(shape);
                ProtectedCursorProp?.SetValue(element, cursor);
            }
            catch { }
        }
    }
}
