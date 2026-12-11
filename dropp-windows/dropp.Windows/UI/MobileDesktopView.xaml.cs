using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using dropp.Windows.Core.Diagnostics;
using dropp.Windows.Services;

namespace dropp.Windows.UI
{
    public sealed partial class MobileDesktopView : UserControl
    {
        private readonly ObservableCollection<AndroidAppInfo> _displayedApps = new();
        private readonly ObservableCollection<MobileDesktopSession> _sessions = new();
        private List<AndroidAppInfo> _allApps = new();
        private bool _initialized = false;

        private static readonly SolidColorBrush GreenBrush = new(Microsoft.UI.ColorHelper.FromArgb(255, 16, 185, 129));
        private static readonly SolidColorBrush AmberBrush = new(Microsoft.UI.ColorHelper.FromArgb(255, 245, 158, 11));
        private static readonly SolidColorBrush GrayBrush = new(Microsoft.UI.ColorHelper.FromArgb(255, 107, 114, 128));

        public MobileDesktopView()
        {
            this.InitializeComponent();
            DesktopAppsGridView.ItemsSource = _displayedApps;
            ActiveSessionsItemsControl.ItemsSource = _sessions;

            MobileDesktopService.Instance.StateChanged += OnEngineStateChanged;
            MobileDesktopService.Instance.SessionsChanged += OnSessionsChanged;
            MobileDesktopService.Instance.AppsCatalogUpdated += OnAppsCatalogUpdated;
            MobileDesktopService.Instance.DeviceStatusUpdated += OnDeviceStatusUpdated;
            CommandReceiverService.TargetAndroidIpChanged += OnTargetAndroidIpChanged;

            this.Loaded += MobileDesktopView_Loaded;
        }

        private void OnTargetAndroidIpChanged(string newIp)
        {
            AppLogger.Log("MobileDesktopUI", $"TargetAndroidIp updated to {newIp} — refreshing bridge, status, and app catalog...");
            _ = Task.Run(async () =>
            {
                await MobileDesktopService.Instance.EnsureEngineInstalledAsync();
                await MobileDesktopService.Instance.EnsureWirelessTransportAsync(newIp);
                await MobileDesktopService.Instance.RequestDesktopStatusAsync();
                await MobileDesktopService.Instance.RequestAppsCatalogAsync(forceRefresh: false);
            });
        }

        public void OnTabActivated()
        {
            _ = Task.Run(async () =>
            {
                await MobileDesktopService.Instance.EnsureEngineInstalledAsync();
                if (!MobileDesktopService.Instance.State.WirelessBridgeConnected)
                {
                    await MobileDesktopService.Instance.EnsureWirelessTransportAsync();
                }
                if (MobileDesktopService.Instance.DeviceStatus == null)
                {
                    await MobileDesktopService.Instance.RequestDesktopStatusAsync();
                }
                if (_allApps.Count == 0)
                {
                    await MobileDesktopService.Instance.RequestAppsCatalogAsync(forceRefresh: false);
                }
            });
        }

        private void MobileDesktopView_Loaded(object sender, RoutedEventArgs e)
        {
            if (_initialized) return;
            _initialized = true;

            _ = Task.Run(async () =>
            {
                await MobileDesktopService.Instance.EnsureEngineInstalledAsync();
                await MobileDesktopService.Instance.EnsureWirelessTransportAsync();
                await MobileDesktopService.Instance.RequestDesktopStatusAsync();
                await MobileDesktopService.Instance.RequestAppsCatalogAsync(forceRefresh: false);
            });
        }

        private DesktopLaunchOptions ReadLaunchOptions()
        {
            var opts = new DesktopLaunchOptions
            {
                AudioEnabled = AudioForwardingCheckBox.IsChecked == true,
                TurnScreenOff = TurnPhoneScreenOffCheckBox.IsChecked == true,
                StayAwake = true
            };

            if (DesktopResolutionCombo.SelectedItem is ComboBoxItem resItem && resItem.Tag is string resTag)
            {
                // Format: "1920x1080/200"
                var parts = resTag.Split('/');
                if (parts.Length == 2)
                {
                    var wh = parts[0].Split('x');
                    if (wh.Length == 2 &&
                        int.TryParse(wh[0], out int w) &&
                        int.TryParse(wh[1], out int h) &&
                        int.TryParse(parts[1], out int dpi))
                    {
                        opts.Width = w;
                        opts.Height = h;
                        opts.Dpi = dpi;
                    }
                }
            }

            if (DesktopCodecCombo.SelectedItem is ComboBoxItem codecItem && codecItem.Tag is string codec)
            {
                opts.VideoCodec = codec;
            }

            if (DesktopBitrateCombo.SelectedItem is ComboBoxItem brItem &&
                brItem.Tag is string brStr &&
                int.TryParse(brStr, out int bitrate))
            {
                opts.BitrateMbps = bitrate;
            }

            return opts;
        }

        private void OnEngineStateChanged(MobileDesktopEngineState state)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                EngineDot.Fill = state.EngineReady ? GreenBrush : AmberBrush;
                EngineBadgeText.Text = state.EngineReady
                    ? $"Engine Ready (scrcpy {state.ScrcpyVersion})"
                    : "Engine: Setting up...";

                bool hasBridge = state.WirelessBridgeConnected || !string.IsNullOrEmpty(state.ActiveSerial);
                BridgeDot.Fill = state.WirelessBridgeConnected ? GreenBrush : (hasBridge ? AmberBrush : GrayBrush);
                BridgeBadgeText.Text = state.WirelessBridgeConnected
                    ? $"Wireless Bridge ({state.ActiveSerial})"
                    : (!string.IsNullOrEmpty(state.ActiveSerial)
                        ? $"USB Bridge ({state.ActiveSerial})"
                        : "Wireless Bridge: Not Connected");

                FreeformDot.Fill = state.FreeformEnabled ? GreenBrush : GrayBrush;
                FreeformBadgeText.Text = state.FreeformEnabled
                    ? "Freeform Windows Enabled"
                    : "Freeform Windows: Pending";

                EngineStatusLine.Text = state.StatusMessage;
            });
        }

        private void OnDeviceStatusUpdated(DesktopDeviceStatus status)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                DeviceSubtitleText.Text = $"{status.DeviceModel} • Android {status.AndroidRelease} (SDK {status.SdkInt}) • {status.ScreenWidth}x{status.ScreenHeight}";
                FreeformDot.Fill = status.EnableFreeformSupport ? GreenBrush : GrayBrush;
                FreeformBadgeText.Text = status.EnableFreeformSupport
                    ? "Freeform Windows Enabled"
                    : "Freeform Windows: Disabled";
            });
        }

        private void OnSessionsChanged(IReadOnlyList<MobileDesktopSession> sessions)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _sessions.Clear();
                foreach (var s in sessions)
                {
                    _sessions.Add(s);
                }
                ActiveSessionsCountText.Text = $"Active Sessions ({_sessions.Count})";
                ActiveSessionsPanel.Visibility = _sessions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            });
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
                FilterAndDisplayApps();
                DesktopAppsStatusText.Text = $"{apps.Count} Android apps ready — click any app to launch in its own window";
            });
        }

        private void FilterAndDisplayApps()
        {
            string query = DesktopAppSearchBox?.Text?.Trim() ?? "";
            _displayedApps.Clear();
            foreach (var app in _allApps)
            {
                if (string.IsNullOrEmpty(query) ||
                    app.AppName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    app.PackageName.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    _displayedApps.Add(app);
                }
            }
        }

        private void DesktopAppSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            FilterAndDisplayApps();
        }

        private async void DesktopRefreshAppsButton_Click(object sender, RoutedEventArgs e)
        {
            DesktopAppsStatusText.Text = "Fetching installed Android apps over encrypted port 8767...";
            bool sent = await Task.Run(() => MobileDesktopService.Instance.RequestAppsCatalogAsync(forceRefresh: true));
            if (!sent)
            {
                DesktopAppsStatusText.Text = "Could not reach phone on port 8767. Ensure Dropp Android is open on the same Wi-Fi.";
            }
        }

        private async void LaunchDesktopButton_Click(object sender, RoutedEventArgs e)
        {
            var opts = ReadLaunchOptions();
            EngineProgressBar.Visibility = Visibility.Visible;
            LaunchDesktopButton.IsEnabled = false;
            try
            {
                bool ready = await Task.Run(async () =>
                {
                    if (!await MobileDesktopService.Instance.EnsureEngineInstalledAsync()) return false;
                    string? serial = await MobileDesktopService.Instance.EnsureWirelessTransportAsync();
                    return !string.IsNullOrEmpty(serial);
                });

                if (ready)
                {
                    MobileDesktopWindow.OpenOrFocus(opts);
                    EngineStatusLine.Text = "Dropp Mobile Desktop opened — launch multiple floating Android apps from the Desktop Home or Apps bar.";
                }
                else
                {
                    EngineStatusLine.Text = "Connect your Android phone via USB once or pair via Wireless Debugging to launch Mobile Desktop.";
                }
            }
            finally
            {
                EngineProgressBar.Visibility = Visibility.Collapsed;
                LaunchDesktopButton.IsEnabled = true;
            }
        }

        private async void MirrorPhoneButton_Click(object sender, RoutedEventArgs e)
        {
            var opts = ReadLaunchOptions();
            EngineProgressBar.Visibility = Visibility.Visible;
            MirrorPhoneButton.IsEnabled = false;
            try
            {
                var (ok, msg) = await Task.Run(() => MobileDesktopService.Instance.LaunchPhoneMirrorAsync(opts.TurnScreenOff, opts));
                EngineStatusLine.Text = msg;
                if (!ok)
                {
                    AppLogger.Log("MobileDesktopUI", $"LaunchPhoneMirror failed: {msg}");
                }
            }
            finally
            {
                EngineProgressBar.Visibility = Visibility.Collapsed;
                MirrorPhoneButton.IsEnabled = true;
            }
        }

        private async void DesktopAppsGridView_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is AndroidAppInfo app)
            {
                await LaunchAppAsync(app, AppWindowPreset.Portrait);
            }
        }

        private async void OpenAppLandscape_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuFlyoutItem item && item.Tag is string pkg)
            {
                var app = _allApps.FirstOrDefault(a => a.PackageName == pkg);
                if (app != null)
                {
                    await LaunchAppAsync(app, AppWindowPreset.Landscape);
                }
            }
        }

        private async void OpenAppPortrait_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuFlyoutItem item && item.Tag is string pkg)
            {
                var app = _allApps.FirstOrDefault(a => a.PackageName == pkg);
                if (app != null)
                {
                    await LaunchAppAsync(app, AppWindowPreset.Portrait);
                }
            }
        }

        private async Task LaunchAppAsync(AndroidAppInfo app, AppWindowPreset preset)
        {
            var opts = ReadLaunchOptions();
            DesktopAppsStatusText.Text = $"Launching {app.AppName} ({preset}) in virtual display...";
            EngineProgressBar.Visibility = Visibility.Visible;
            try
            {
                var (ok, msg) = await Task.Run(() =>
                    MobileDesktopService.Instance.LaunchSingleAppAsync(app.PackageName, app.AppName, preset, opts));
                DesktopAppsStatusText.Text = ok
                    ? $"Running {app.AppName} in standalone PC window"
                    : $"Failed to launch {app.AppName}: {msg}";
            }
            finally
            {
                EngineProgressBar.Visibility = Visibility.Collapsed;
            }
        }

        private void DesktopHomeSessionButton_Click(object sender, RoutedEventArgs e)
        {
            MobileDesktopWindow.OpenOrFocus(ReadLaunchOptions());
        }

        private void StopSingleSessionButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string sessionId)
            {
                MobileDesktopService.Instance.StopSession(sessionId);
            }
        }

        private void StopAllSessionsButton_Click(object sender, RoutedEventArgs e)
        {
            MobileDesktopService.Instance.StopAllSessions();
        }

        private async void SetupWirelessBridgeButton_Click(object sender, RoutedEventArgs e)
        {
            if (this.XamlRoot == null) return;

            var pairIpPortBox = new TextBox
            {
                Header = "Pairing IP & Port (Android Developer Options → Wireless debugging → Pair with pairing code)",
                PlaceholderText = "e.g. 192.168.1.42:37891"
            };
            var pairCodeBox = new TextBox
            {
                Header = "6-Digit Wi-Fi Pairing Code",
                PlaceholderText = "e.g. 482910"
            };
            var connectIpPortBox = new TextBox
            {
                Header = "Connect IP & Port (optional, shown on Wireless debugging main screen)",
                PlaceholderText = string.IsNullOrEmpty(CommandReceiverService.TargetAndroidIp)
                    ? "e.g. 192.168.1.42:5558"
                    : $"{CommandReceiverService.TargetAndroidIp}:5558"
            };

            var infoText = new TextBlock
            {
                Text = "Choose 'Auto USB → Wi-Fi (5558)' if your phone is plugged in via USB, or fill in Android's Wireless Debugging pairing code to connect purely over Wi-Fi.",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            };

            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(infoText);
            panel.Children.Add(pairIpPortBox);
            panel.Children.Add(pairCodeBox);
            panel.Children.Add(connectIpPortBox);

            var dialog = new ContentDialog
            {
                Title = "Setup Wireless Mobile Desktop Bridge (Port 5558)",
                Content = panel,
                PrimaryButtonText = "Auto USB → Wi-Fi (5558)",
                SecondaryButtonText = "Pair via Wi-Fi Code",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot
            };

            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                EngineProgressBar.Visibility = Visibility.Visible;
                try
                {
                    await Task.Run(async () =>
                    {
                        await MobileDesktopService.Instance.EnsureEngineInstalledAsync();
                        string? serial = await MobileDesktopService.Instance.EnsureWirelessTransportAsync();
                        if (!string.IsNullOrEmpty(serial))
                        {
                            await MobileDesktopService.Instance.ConfigureFreeformDesktopFlagsAsync(serial);
                        }
                    });
                }
                finally
                {
                    EngineProgressBar.Visibility = Visibility.Collapsed;
                }
            }
            else if (result == ContentDialogResult.Secondary)
            {
                string pairEndpoint = pairIpPortBox.Text?.Trim() ?? "";
                string pairCode = pairCodeBox.Text?.Trim() ?? "";
                string connectEndpoint = connectIpPortBox.Text?.Trim() ?? "";

                EngineProgressBar.Visibility = Visibility.Visible;
                try
                {
                    await Task.Run(async () =>
                    {
                        await MobileDesktopService.Instance.EnsureEngineInstalledAsync();
                        if (!string.IsNullOrEmpty(pairEndpoint) && !string.IsNullOrEmpty(pairCode))
                        {
                            var (paired, pairMsg) = await MobileDesktopService.Instance.PairWirelessDebuggingAsync(pairEndpoint, pairCode);
                            if (!paired) return;
                        }

                        if (!string.IsNullOrEmpty(connectEndpoint))
                        {
                            var (connected, _) = await MobileDesktopService.Instance.ConnectWirelessEndpointAsync(connectEndpoint);
                            if (connected)
                            {
                                await MobileDesktopService.Instance.ConfigureFreeformDesktopFlagsAsync(connectEndpoint);
                            }
                        }
                        else
                        {
                            string? serial = await MobileDesktopService.Instance.EnsureWirelessTransportAsync();
                            if (!string.IsNullOrEmpty(serial))
                            {
                                await MobileDesktopService.Instance.ConfigureFreeformDesktopFlagsAsync(serial);
                            }
                        }
                    });
                }
                finally
                {
                    EngineProgressBar.Visibility = Visibility.Collapsed;
                }
            }
        }
    }
}
