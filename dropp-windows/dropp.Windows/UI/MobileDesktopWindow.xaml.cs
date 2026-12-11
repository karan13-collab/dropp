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

        private List<AndroidAppInfo> _allApps = new();
        private HashSet<string> _pinnedPackages = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, AppWindowPreset> _savedAppPresets = new(StringComparer.OrdinalIgnoreCase);
        private DesktopLaunchOptions _launchOptions = new();
        private readonly DispatcherTimer _clockTimer;
        private IntPtr _hwnd = IntPtr.Zero;
        private int _cascadeIndex = 0;

        private static readonly string PinnedAppsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Dropp", "desktop_pinned_apps.json");

        private static readonly string AppPresetsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Dropp", "desktop_app_presets.json");

        private static readonly string[] DefaultFavoriteKeywords =
        {
            "chrome", "whatsapp", "instagram", "youtube", "settings",
            "spotify", "gmail", "camera", "calendar", "notes", "keep", "gallery", "photos"
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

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
            LoadSavedAppPresets();

            MobileDesktopService.Instance.AppsCatalogUpdated += OnAppsCatalogUpdated;
            MobileDesktopService.Instance.SessionsChanged += OnSessionsChanged;
            MobileDesktopService.Instance.NotificationsChanged += OnNotificationsChanged;
            MobileDesktopService.Instance.DeviceStatusUpdated += OnDeviceStatusUpdated;
            MobileDesktopService.Instance.StateChanged += OnEngineStateChanged;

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

        private void OnEngineStateChanged(MobileDesktopEngineState state)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                var status = MobileDesktopService.Instance.DeviceStatus;
                string model = status != null && !string.IsNullOrWhiteSpace(status.DeviceModel)
                    ? $"{status.DeviceModel} (Android {status.AndroidRelease})"
                    : "Android Phone";
                string bridge = state.WirelessBridgeConnected
                    ? $"Wireless ADB {state.ActiveSerial}"
                    : (!string.IsNullOrEmpty(state.ActiveSerial) ? $"USB {state.ActiveSerial}" : "Connecting...");
                HomeDeviceText.Text = $"{model} • {bridge}";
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
                foreach (var s in sessions.Where(x => x.Mode == "App"))
                {
                    _openSessions.Add(s);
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

        private void LoadSavedAppPresets()
        {
            try
            {
                if (File.Exists(AppPresetsPath))
                {
                    var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(AppPresetsPath));
                    if (map != null)
                    {
                        _savedAppPresets = new Dictionary<string, AppWindowPreset>(StringComparer.OrdinalIgnoreCase);
                        foreach (var kv in map)
                        {
                            if (Enum.TryParse<AppWindowPreset>(kv.Value, true, out var preset))
                            {
                                _savedAppPresets[kv.Key] = preset;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private void SaveAppPreset(string packageName, AppWindowPreset preset)
        {
            _savedAppPresets[packageName] = preset;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AppPresetsPath)!);
                var raw = _savedAppPresets.ToDictionary(k => k.Key, v => v.Value.ToString());
                File.WriteAllText(AppPresetsPath, JsonSerializer.Serialize(raw));
            }
            catch { }
        }

        private AppWindowPreset ResolvePresetForApp(string packageName)
        {
            if (_savedAppPresets.TryGetValue(packageName, out var saved))
            {
                return saved;
            }
            return GetSelectedDrawerPreset();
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
            if (opening)
            {
                DrawerSearchBox.Focus(FocusState.Programmatic);
                if (_allApps.Count == 0)
                {
                    _ = Task.Run(() => MobileDesktopService.Instance.RequestAppsCatalogAsync(false));
                }
            }
        }

        private AppWindowPreset GetSelectedDrawerPreset()
        {
            if (DefaultLaunchModeCombo?.SelectedItem is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), "Landscape", StringComparison.OrdinalIgnoreCase))
            {
                return AppWindowPreset.Landscape;
            }
            return AppWindowPreset.Portrait;
        }

        private async void DesktopShortcutsGrid_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is AndroidAppInfo app)
            {
                await LaunchFloatingAppAsync(app, ResolvePresetForApp(app.PackageName));
            }
        }

        private async void DrawerAppsGridView_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is AndroidAppInfo app)
            {
                AppDrawerOverlay.Visibility = Visibility.Collapsed;
                await LaunchFloatingAppAsync(app, ResolvePresetForApp(app.PackageName));
            }
        }

        private async void LaunchPortrait_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuFlyoutItem item && item.Tag is string pkg)
            {
                var app = _allApps.FirstOrDefault(a => a.PackageName == pkg);
                if (app != null)
                {
                    AppDrawerOverlay.Visibility = Visibility.Collapsed;
                    SaveAppPreset(app.PackageName, AppWindowPreset.Portrait);
                    await LaunchFloatingAppAsync(app, AppWindowPreset.Portrait);
                }
            }
        }

        private async void LaunchLandscape_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuFlyoutItem item && item.Tag is string pkg)
            {
                var app = _allApps.FirstOrDefault(a => a.PackageName == pkg);
                if (app != null)
                {
                    AppDrawerOverlay.Visibility = Visibility.Collapsed;
                    SaveAppPreset(app.PackageName, AppWindowPreset.Landscape);
                    await LaunchFloatingAppAsync(app, AppWindowPreset.Landscape);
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

        private async Task LaunchFloatingAppAsync(AndroidAppInfo app, AppWindowPreset preset)
        {
            HomeStatusHintText.Text = $"Opening {app.AppName} in a floating resizable window...";

            int winW = preset == AppWindowPreset.Landscape ? 980 : 440;
            int winH = preset == AppWindowPreset.Landscape ? 620 : 780;
            int baseX = 140;
            int baseY = 60;

            if (GetWindowRect(_hwnd, out RECT rect))
            {
                int usableW = Math.Max(600, rect.Right - rect.Left - 80);
                int usableH = Math.Max(500, rect.Bottom - rect.Top - 130);
                winW = Math.Min(winW, usableW);
                winH = Math.Min(winH, usableH);

                int offset = (_cascadeIndex % 5) * 65;
                _cascadeIndex++;
                baseX = rect.Left + 80 + offset;
                baseY = rect.Top + 48 + (offset / 2);
                if (baseX + winW > rect.Right - 20) baseX = rect.Left + 40;
                if (baseY + winH > rect.Bottom - 80) baseY = rect.Top + 40;
            }

            var (ok, msg) = await Task.Run(() => MobileDesktopService.Instance.LaunchSingleAppAsync(
                packageName: app.PackageName,
                appName: app.AppName,
                preset: preset,
                options: _launchOptions,
                ownerHwnd: _hwnd,
                windowX: baseX,
                windowY: baseY,
                windowWidth: winW,
                windowHeight: winH));

            HomeStatusHintText.Text = ok
                ? $"{app.AppName} is running in a floating window. Drag edges to resize, or open more apps side-by-side."
                : $"Could not launch {app.AppName}: {msg}";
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
            MobileDesktopService.Instance.MinimizeAllSessionWindows();
        }

        private void TileWindowsButton_Click(object sender, RoutedEventArgs e)
        {
            AppDrawerOverlay.Visibility = Visibility.Collapsed;
            NotificationsOverlay.Visibility = Visibility.Collapsed;
            if (GetWindowRect(_hwnd, out RECT rect))
            {
                int left = rect.Left + 8;
                int top = rect.Top + 36;
                int width = Math.Max(640, rect.Right - rect.Left - 16);
                int height = Math.Max(480, rect.Bottom - rect.Top - 108);
                int tiled = MobileDesktopService.Instance.TileSessionWindows(left, top, width, height);
                HomeStatusHintText.Text = tiled > 0
                    ? $"Tiled {tiled} floating Android window(s) side-by-side."
                    : "No floating Android apps are open yet — click All Apps or a shortcut to launch one.";
            }
        }

        private void FocusTaskbarSession_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string sessionId)
            {
                MobileDesktopService.Instance.FocusSessionWindow(sessionId);
            }
        }

        private async void ToggleSessionOrientation_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string sessionId)
            {
                var session = MobileDesktopService.Instance.GetActiveSessions().FirstOrDefault(s => s.Id == sessionId);
                if (session == null || string.IsNullOrEmpty(session.PackageName)) return;

                var nextPreset = session.Preset == AppWindowPreset.Portrait
                    ? AppWindowPreset.Landscape
                    : AppWindowPreset.Portrait;

                string pkg = session.PackageName;
                string name = session.ShortTitle;
                SaveAppPreset(pkg, nextPreset);

                MobileDesktopService.Instance.StopSession(sessionId);
                await Task.Delay(350);

                var app = _allApps.FirstOrDefault(a => a.PackageName.Equals(pkg, StringComparison.OrdinalIgnoreCase))
                          ?? new AndroidAppInfo { PackageName = pkg, AppName = name };
                await LaunchFloatingAppAsync(app, nextPreset);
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
                await LaunchFloatingAppAsync(app, GetSelectedDrawerPreset());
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
}
