using System;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.UI;
using dropp.Windows.Core.Diagnostics;
using dropp.Windows.Services;

namespace dropp.Windows.UI
{
    /// <summary>
    /// Floating Windows frame displaying a live MediaProjection stream of an Android app,
    /// with mouse tap/swipe/wheel forwarding and Back/Home/Recents controls.
    /// </summary>
    public sealed class AppStreamWindow : Window
    {
        private static AppStreamWindow? _current;

        private readonly AppWindow? _appWindow;
        private readonly TextBlock _titleText;
        private readonly TextBlock _fpsBadgeText;
        private readonly ToggleButton _pinToggle;
        private readonly Button _touchBannerBtn;
        private readonly Grid _videoContainer;
        private readonly Image _streamImage;
        private readonly StackPanel _statusOverlay;
        private readonly TextBlock _statusText;
        private readonly ProgressRing _statusRing;

        private SoftwareBitmapSource? _bitmapSource;
        private bool _isUpdatingFrame;
        private bool _isClosed;
        private int _frameWidth = 540;
        private int _frameHeight = 1200;

        private bool _isPointerDown;
        private Point _downPoint;
        private DateTime _downUtc;

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        public static void OpenOrFocus(Microsoft.UI.Dispatching.DispatcherQueue dispatcher, AndroidAppInfo app, IntPtr ownerHwnd = default)
        {
            dispatcher.TryEnqueue(() =>
            {
                if (_current == null || _current._isClosed)
                {
                    _current = new AppStreamWindow();
                }
                if (ownerHwnd != IntPtr.Zero)
                {
                    try
                    {
                        IntPtr selfHwnd = WinRT.Interop.WindowNative.GetWindowHandle(_current);
                        if (selfHwnd != IntPtr.Zero)
                        {
                            SetWindowLongPtr64(selfHwnd, -8, ownerHwnd);
                        }
                    }
                    catch { }
                }
                _current.PrepareForApp(app);
                _current.Activate();
            });
        }

        private AppStreamWindow()
        {
            Title = "Dropp App Stream";
            SystemBackdrop = new MicaBackdrop();

            IntPtr hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var winId = Win32Interop.GetWindowIdFromWindow(hWnd);
            _appWindow = AppWindow.GetFromWindowId(winId);

            if (_appWindow != null)
            {
                _appWindow.Resize(new SizeInt32(430, 880));
                if (_appWindow.Presenter is OverlappedPresenter presenter)
                {
                    presenter.IsAlwaysOnTop = false;
                    presenter.IsResizable = true;
                    presenter.IsMaximizable = true;
                }
            }

            Closed += async (s, e) =>
            {
                _isClosed = true;
                DetachEvents();
                if (_current == this) _current = null;
                await AppStreamService.Instance.StopAppStreamAsync();
            };

            var root = new Grid
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 16, 18, 24))
            };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Header
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Optional touch banner
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Video
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Nav bar

            // 1. Top Toolbar
            var header = new Grid
            {
                Padding = new Thickness(12, 8, 12, 8),
                Background = new SolidColorBrush(Color.FromArgb(255, 24, 27, 36))
            };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(new FontIcon { Glyph = "\uE8EA", FontSize = 14, Foreground = new SolidColorBrush(Color.FromArgb(255, 76, 194, 255)) });
            _titleText = new TextBlock
            {
                Text = "Android App",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            titleStack.Children.Add(_titleText);
            header.Children.Add(titleStack);

            _fpsBadgeText = new TextBlock
            {
                Text = "CONNECTING",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(220, 140, 220, 170)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            Grid.SetColumn(_fpsBadgeText, 1);
            header.Children.Add(_fpsBadgeText);

            _pinToggle = new ToggleButton
            {
                Padding = new Thickness(8, 4, 8, 4),
                CornerRadius = new CornerRadius(6),
                Content = new FontIcon { Glyph = "\uE718", FontSize = 12 }
            };
            ToolTipService.SetToolTip(_pinToggle, "Pin floating frame Always on Top");
            _pinToggle.Click += (s, e) =>
            {
                if (_appWindow?.Presenter is OverlappedPresenter p)
                {
                    p.IsAlwaysOnTop = _pinToggle.IsChecked == true;
                }
            };
            Grid.SetColumn(_pinToggle, 2);
            header.Children.Add(_pinToggle);

            root.Children.Add(header);

            // 2. Accessibility Touch Setup Banner (collapsed once enabled)
            _touchBannerBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(255, 45, 58, 84)),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                Padding = new Thickness(8, 5, 8, 5),
                Visibility = Visibility.Collapsed,
                Content = new TextBlock
                {
                    Text = "Enable 'dropp Touch Control' in Phone Accessibility Settings to click & scroll from PC",
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Colors.White),
                    TextWrapping = TextWrapping.Wrap
                }
            };
            _touchBannerBtn.Click += async (s, e) =>
            {
                await AppStreamService.Instance.RequestOpenAccessibilitySettingsAsync();
            };
            Grid.SetRow(_touchBannerBtn, 1);
            root.Children.Add(_touchBannerBtn);

            // 3. Video Canvas
            _videoContainer = new Grid
            {
                Background = new SolidColorBrush(Colors.Black),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };

            _streamImage = new Image
            {
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _videoContainer.Children.Add(_streamImage);

            _videoContainer.PointerPressed += VideoContainer_PointerPressed;
            _videoContainer.PointerReleased += VideoContainer_PointerReleased;
            _videoContainer.PointerWheelChanged += VideoContainer_PointerWheelChanged;

            _statusRing = new ProgressRing { IsActive = true, Width = 36, Height = 36 };
            _statusText = new TextBlock
            {
                Text = "Waiting for screen capture permission on phone...",
                FontSize = 13,
                Foreground = new SolidColorBrush(Color.FromArgb(220, 210, 220, 235)),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                MaxWidth = 300
            };
            _statusOverlay = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 14
            };
            _statusOverlay.Children.Add(_statusRing);
            _statusOverlay.Children.Add(_statusText);
            _videoContainer.Children.Add(_statusOverlay);

            Grid.SetRow(_videoContainer, 2);
            root.Children.Add(_videoContainer);

            // 4. Bottom Android Navigation & Hardware Control Bar
            var navBar = new Grid
            {
                Padding = new Thickness(12, 6, 12, 8),
                Background = new SolidColorBrush(Color.FromArgb(255, 22, 25, 34))
            };
            for (int i = 0; i < 4; i++)
            {
                navBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }

            var backBtn = CreateNavButton("\uE72B", "Back", "BACK");
            var homeBtn = CreateNavButton("\uE80F", "Home", "HOME");
            var recentsBtn = CreateNavButton("\uE737", "Recents", "RECENTS");
            var powerBtn = CreateNavButton("\uE7E8", "Power / Screen Lock", "POWER");
            Grid.SetColumn(backBtn, 0);
            Grid.SetColumn(homeBtn, 1);
            Grid.SetColumn(recentsBtn, 2);
            Grid.SetColumn(powerBtn, 3);
            navBar.Children.Add(backBtn);
            navBar.Children.Add(homeBtn);
            navBar.Children.Add(recentsBtn);
            navBar.Children.Add(powerBtn);

            Grid.SetRow(navBar, 3);
            root.Children.Add(navBar);

            Content = root;
            AttachEvents();
        }

        private Button CreateNavButton(string glyph, string tooltip, string navAction)
        {
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 6, 8, 6),
                Content = new FontIcon { Glyph = glyph, FontSize = 15, Foreground = new SolidColorBrush(Colors.White) }
            };
            ToolTipService.SetToolTip(btn, tooltip);
            btn.Click += async (s, e) => await AppStreamService.Instance.SendNavActionAsync(navAction);
            return btn;
        }

        private void PrepareForApp(AndroidAppInfo app)
        {
            _titleText.Text = app.AppName;
            Title = $"{app.AppName} — Dropp";
            _fpsBadgeText.Text = "STARTING";
            _statusOverlay.Visibility = Visibility.Visible;
            _statusRing.IsActive = true;
            _statusText.Text = $"Launching {app.AppName} on phone...";
        }

        private void AttachEvents()
        {
            AppStreamService.Instance.StatusUpdated += OnStatusUpdated;
            AppStreamService.Instance.FrameReceived += OnFrameReceived;
            AppStreamService.Instance.FpsUpdated += OnFpsUpdated;
        }

        private void DetachEvents()
        {
            AppStreamService.Instance.StatusUpdated -= OnStatusUpdated;
            AppStreamService.Instance.FrameReceived -= OnFrameReceived;
            AppStreamService.Instance.FpsUpdated -= OnFpsUpdated;
        }

        private void OnStatusUpdated(AppStreamStatusEventArgs args)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed) return;
                _touchBannerBtn.Visibility = args.TouchEnabled ? Visibility.Collapsed : Visibility.Visible;

                if (args.Width > 0 && args.Height > 0)
                {
                    _frameWidth = args.Width;
                    _frameHeight = args.Height;
                }

                switch (args.State)
                {
                    case "WAITING_PERMISSION":
                        _statusOverlay.Visibility = Visibility.Visible;
                        _statusRing.IsActive = true;
                        _statusText.Text = "Tap 'Start now' on your phone to stream this app...";
                        _fpsBadgeText.Text = "CONSENT";
                        break;
                    case "STREAMING":
                        _statusOverlay.Visibility = Visibility.Collapsed;
                        _statusRing.IsActive = false;
                        _fpsBadgeText.Text = "LIVE";
                        break;
                    case "PERMISSION_DENIED":
                        _statusOverlay.Visibility = Visibility.Visible;
                        _statusRing.IsActive = false;
                        _statusText.Text = args.Error ?? "Screen capture permission was declined on phone.";
                        _fpsBadgeText.Text = "DECLINED";
                        break;
                    case "ERROR":
                        _statusOverlay.Visibility = Visibility.Visible;
                        _statusRing.IsActive = false;
                        _statusText.Text = args.Error ?? "Streaming error occurred.";
                        _fpsBadgeText.Text = "ERROR";
                        break;
                }
            });
        }

        private void OnFpsUpdated(double fps)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed) return;
                _fpsBadgeText.Text = $"LIVE • {fps:F0} FPS";
            });
        }

        private void OnFrameReceived(SoftwareBitmap bitmap)
        {
            if (_isClosed || _isUpdatingFrame)
            {
                bitmap.Dispose();
                return;
            }
            _isUpdatingFrame = true;

            DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    if (_isClosed) return;
                    _frameWidth = bitmap.PixelWidth;
                    _frameHeight = bitmap.PixelHeight;

                    if (_bitmapSource == null)
                    {
                        _bitmapSource = new SoftwareBitmapSource();
                        _streamImage.Source = _bitmapSource;
                    }
                    await _bitmapSource.SetBitmapAsync(bitmap);
                    if (_statusOverlay.Visibility == Visibility.Visible)
                    {
                        _statusOverlay.Visibility = Visibility.Collapsed;
                        _statusRing.IsActive = false;
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Log("AppStreamWindow", $"Frame render warning: {ex.Message}");
                }
                finally
                {
                    bitmap.Dispose();
                    _isUpdatingFrame = false;
                }
            });
        }

        private bool TryMapPointToNormalized(Point pt, out double xRatio, out double yRatio)
        {
            xRatio = 0.5;
            yRatio = 0.5;
            double cw = _videoContainer.ActualWidth;
            double ch = _videoContainer.ActualHeight;
            if (cw <= 0 || ch <= 0 || _frameWidth <= 0 || _frameHeight <= 0) return false;

            double scale = Math.Min(cw / _frameWidth, ch / _frameHeight);
            double renderedW = _frameWidth * scale;
            double renderedH = _frameHeight * scale;
            double offsetX = (cw - renderedW) / 2.0;
            double offsetY = (ch - renderedH) / 2.0;

            double rx = (pt.X - offsetX) / renderedW;
            double ry = (pt.Y - offsetY) / renderedH;
            if (rx < 0 || rx > 1 || ry < 0 || ry > 1) return false;

            xRatio = rx;
            yRatio = ry;
            return true;
        }

        private void VideoContainer_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            _isPointerDown = true;
            _downPoint = e.GetCurrentPoint(_videoContainer).Position;
            _downUtc = DateTime.UtcNow;
            _videoContainer.CapturePointer(e.Pointer);
        }

        private async void VideoContainer_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_isPointerDown) return;
            _isPointerDown = false;
            try { _videoContainer.ReleasePointerCapture(e.Pointer); } catch { }

            var upPoint = e.GetCurrentPoint(_videoContainer).Position;
            double dx = upPoint.X - _downPoint.X;
            double dy = upPoint.Y - _downPoint.Y;
            double dist = Math.Sqrt(dx * dx + dy * dy);

            if (!TryMapPointToNormalized(_downPoint, out double x1, out double y1)) return;

            if (dist < 10.0)
            {
                await AppStreamService.Instance.SendTapAsync(x1, y1);
            }
            else if (TryMapPointToNormalized(upPoint, out double x2, out double y2))
            {
                int dur = (int)Math.Clamp((DateTime.UtcNow - _downUtc).TotalMilliseconds, 80, 900);
                await AppStreamService.Instance.SendSwipeAsync(x1, y1, x2, y2, dur);
            }
        }

        private async void VideoContainer_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            var props = e.GetCurrentPoint(_videoContainer).Properties;
            int delta = props.MouseWheelDelta;
            if (delta == 0) return;

            double shift = delta > 0 ? 0.22 : -0.22;
            await AppStreamService.Instance.SendSwipeAsync(0.5, 0.5, 0.5, 0.5 + shift, 180);
        }
    }
}

