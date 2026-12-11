using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using dropp.Windows.Core.Diagnostics;

namespace dropp.Windows.Services
{
    public enum AppWindowPreset
    {
        Portrait,
        Landscape
    }

    public class DesktopLaunchOptions
    {
        public int Width { get; set; } = 1920;
        public int Height { get; set; } = 1080;
        public int Dpi { get; set; } = 200;
        public string VideoCodec { get; set; } = "h264"; // "h264" or "h265"
        public int BitrateMbps { get; set; } = 24;       // 16, 24, 32 (razor-sharp desktop text)
        public bool AudioEnabled { get; set; } = true;
        public bool StayAwake { get; set; } = true;
        public bool TurnScreenOff { get; set; } = false;
    }

    public class DesktopDeviceStatus
    {
        public int SdkInt { get; set; }
        public string AndroidRelease { get; set; } = "";
        public string DeviceModel { get; set; } = "";
        public int ScreenWidth { get; set; }
        public int ScreenHeight { get; set; }
        public int DensityDpi { get; set; }
        public bool EnableFreeformSupport { get; set; }
        public bool ForceResizableActivities { get; set; }
    }

    public class DesktopNotificationItem
    {
        public string NotificationKey { get; set; } = "";
        public string PackageName { get; set; } = "";
        public string AppName { get; set; } = "";
        public string Title { get; set; } = "";
        public string Text { get; set; } = "";
        public long Timestamp { get; set; }

        public string TimeFormatted => Timestamp > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(Timestamp).ToLocalTime().ToString("HH:mm")
            : DateTime.Now.ToString("HH:mm");
    }

    public class MobileDesktopSession
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public string Title { get; set; } = "";
        public string ShortTitle { get; set; } = "";
        public string Mode { get; set; } = ""; // "Desktop", "App", "Mirror"
        public string PackageName { get; set; } = "";
        public AppWindowPreset Preset { get; set; } = AppWindowPreset.Portrait;
        public string TargetSerial { get; set; } = "";
        public int VirtualDisplayId { get; set; } = -1;
        public IntPtr WindowHandle { get; set; } = IntPtr.Zero;
        public bool IsEmbeddedChild { get; set; } = false;
        public DateTime StartedAt { get; set; } = DateTime.UtcNow;
        internal Process? Process { get; set; }

        public Microsoft.UI.Xaml.Visibility DesktopHomeVisibility => Mode == "Desktop"
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

        public string DisplaySubtitle => Mode == "Desktop"
            ? (VirtualDisplayId > 0 ? $"Independent Virtual Desktop (Display #{VirtualDisplayId})" : "Independent Virtual Desktop")
            : Mode == "Mirror"
                ? "Physical Screen Mirror"
                : (VirtualDisplayId > 0 ? $"Floating App • Display #{VirtualDisplayId}" : $"Standalone App ({PackageName})");
    }

    public class MobileDesktopEngineState
    {
        public bool EngineReady { get; set; }
        public string ScrcpyVersion { get; set; } = "";
        public Version? ParsedScrcpyVersion { get; set; }
        public bool WirelessBridgeConnected { get; set; }
        public string ActiveSerial { get; set; } = "";
        public string AndroidIp { get; set; } = "";
        public bool FreeformEnabled { get; set; }
        public string StatusMessage { get; set; } = "Idle";
    }

    public class MobileDesktopService
    {
        public const int WirelessAdbPort = 5558; // Dedicated Wireless ADB port (5555 is reserved for File Transfer)

        private static MobileDesktopService? _instance;
        public static MobileDesktopService Instance => _instance ??= new MobileDesktopService();

        private readonly string _toolsDir;
        private readonly string _localScrcpyPath;
        private readonly string _localAdbPath;
        private readonly string _fallbackSdkAdbPath = @"C:\Users\Ranju\AppData\Local\Android\Sdk\platform-tools\adb.exe";

        private readonly object _sessionsLock = new();
        private readonly List<MobileDesktopSession> _activeSessions = new();
        private string _activeFocusedSessionId = "";

        private readonly object _catalogLock = new();
        private readonly List<AndroidAppInfo> _pendingBatch = new();
        private string _activeRequestId = "";
        private int _expectedBatches = 0;
        private int _receivedBatches = 0;

        private readonly object _notifLock = new();
        private readonly List<DesktopNotificationItem> _notifications = new();

        private readonly SemaphoreSlim _engineInitLock = new(1, 1);
        private readonly SemaphoreSlim _scrcpyLaunchLock = new(1, 1);
        private int _nextScrcpyPort = 27183;

        public MobileDesktopEngineState State { get; } = new();
        public DesktopDeviceStatus? DeviceStatus { get; private set; }
        public List<AndroidAppInfo> AppsCatalog { get; } = new();
        public string CurrentRingerMode { get; private set; } = "NORMAL"; // NORMAL, VIBRATE, SILENT
        public int CurrentVolume { get; private set; } = -1;
        public int MaxVolume { get; private set; } = 15;

        public event Action<MobileDesktopEngineState>? StateChanged;
        public event Action<IReadOnlyList<MobileDesktopSession>>? SessionsChanged;
        public event Action<List<AndroidAppInfo>>? AppsCatalogUpdated;
        public event Action<DesktopDeviceStatus>? DeviceStatusUpdated;
        public event Action<IReadOnlyList<DesktopNotificationItem>>? NotificationsChanged;
        public event Action<int, int, string>? AudioStatusUpdated;

        public bool IsAdbAvailable => State.WirelessBridgeConnected || !string.IsNullOrEmpty(State.ActiveSerial);
        public bool IsWifiPeerConnected => !string.IsNullOrEmpty(CommandReceiverService.TargetAndroidIp);

        #region Win32 Window Helpers (Embedded Child Reparenting, Focus, Tile)

        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;
        private const int GWLP_HWNDPARENT = -8;

        private const long WS_POPUP = 0x80000000L;
        private const long WS_CHILD = 0x40000000L;
        private const long WS_VISIBLE = 0x10000000L;
        private const long WS_CLIPSIBLINGS = 0x04000000L;
        private const long WS_BORDER = 0x00800000L;
        private const long WS_DLGFRAME = 0x00400000L;
        private const long WS_CAPTION = 0x00C00000L;
        private const long WS_THICKFRAME = 0x00040000L;
        private const long WS_SYSMENU = 0x00080000L;
        private const long WS_MINIMIZEBOX = 0x00020000L;
        private const long WS_MAXIMIZEBOX = 0x00010000L;
        private const long WS_EX_APPWINDOW = 0x00040000L;
        private const long WS_EX_WINDOWEDGE = 0x00000100L;
        private const long WS_EX_CLIENTEDGE = 0x00000200L;

        private const int SW_HIDE = 0;
        private const int SW_SHOW = 5;
        private const int SW_MINIMIZE = 6;
        private const int SW_RESTORE = 9;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_FRAMECHANGED = 0x0020;
        private const uint SWP_SHOWWINDOW = 0x0040;

        private static readonly IntPtr HWND_TOP = IntPtr.Zero;

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string? lpszClass, string? lpszWindow);

        [DllImport("user32.dll")]
        private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        #endregion

        private MobileDesktopService()
        {
            _toolsDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Dropp", "tools", "scrcpy");
            _localScrcpyPath = Path.Combine(_toolsDir, "scrcpy.exe");
            _localAdbPath = Path.Combine(_toolsDir, "adb.exe");
        }

        public string ToolsDirectory => _toolsDir;

        public string? ResolveAdbPath()
        {
            if (File.Exists(_localAdbPath)) return _localAdbPath;
            if (File.Exists(_fallbackSdkAdbPath)) return _fallbackSdkAdbPath;
            return "adb";
        }

        public string? ResolveScrcpyPath()
        {
            return File.Exists(_localScrcpyPath) ? _localScrcpyPath : null;
        }

        public IReadOnlyList<MobileDesktopSession> GetActiveSessions()
        {
            lock (_sessionsLock)
            {
                return _activeSessions.ToList();
            }
        }

        public IReadOnlyList<DesktopNotificationItem> GetNotifications()
        {
            lock (_notifLock)
            {
                return _notifications.ToList();
            }
        }

        private int AllocateScrcpyPort()
        {
            int port = Interlocked.Increment(ref _nextScrcpyPort);
            if (port > 27240)
            {
                Interlocked.Exchange(ref _nextScrcpyPort, 27184);
                port = 27184;
            }
            return port;
        }

        private void NotifyStateChanged(string? message = null)
        {
            if (message != null) State.StatusMessage = message;
            StateChanged?.Invoke(State);
        }

        private void NotifySessionsChanged()
        {
            List<MobileDesktopSession> snapshot;
            lock (_sessionsLock)
            {
                snapshot = _activeSessions.ToList();
            }
            SessionsChanged?.Invoke(snapshot);
        }

        private void NotifyNotificationsChanged()
        {
            List<DesktopNotificationItem> snapshot;
            lock (_notifLock)
            {
                snapshot = _notifications.ToList();
            }
            NotificationsChanged?.Invoke(snapshot);
        }

        #region Engine Provisioning (scrcpy & adb)

        public async Task<bool> EnsureEngineInstalledAsync(CancellationToken ct = default)
        {
            await _engineInitLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Directory.CreateDirectory(_toolsDir);

                if (File.Exists(_localScrcpyPath))
                {
                    var ver = await ProbeScrcpyVersionAsync(ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(ver))
                    {
                        State.EngineReady = true;
                        State.ScrcpyVersion = ver;
                        State.ParsedScrcpyVersion = ParseVersion(ver);
                        NotifyStateChanged($"Engine Ready (scrcpy {ver})");
                        return true;
                    }
                }

                NotifyStateChanged("Downloading latest scrcpy-win64 from GitHub Releases...");
                AppLogger.Log("MobileDesktop", "scrcpy.exe not found locally. Downloading latest Genymobile/scrcpy release...");

                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("Dropp-Windows/1.0");
                http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

                string releaseJson = await http.GetStringAsync(
                    "https://api.github.com/repos/Genymobile/scrcpy/releases/latest", ct).ConfigureAwait(false);

                var releaseNode = JsonNode.Parse(releaseJson);
                var assets = releaseNode?["assets"]?.AsArray();
                string? downloadUrl = null;
                string? assetName = null;

                if (assets != null)
                {
                    foreach (var asset in assets)
                    {
                        string name = asset?["name"]?.ToString() ?? "";
                        if (name.StartsWith("scrcpy-win64", StringComparison.OrdinalIgnoreCase) &&
                            name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            downloadUrl = asset?["browser_download_url"]?.ToString();
                            assetName = name;
                            break;
                        }
                    }
                }

                if (string.IsNullOrEmpty(downloadUrl))
                {
                    NotifyStateChanged("Failed to locate scrcpy-win64 ZIP asset in latest GitHub release.");
                    return false;
                }

                string tempZip = Path.Combine(Path.GetTempPath(), $"dropp_{assetName ?? "scrcpy-win64.zip"}");
                NotifyStateChanged($"Downloading {assetName}...");

                using (var resp = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    await using var fs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
                    await resp.Content.CopyToAsync(fs, ct).ConfigureAwait(false);
                }

                NotifyStateChanged("Extracting scrcpy engine...");
                string extractTempDir = Path.Combine(Path.GetTempPath(), $"dropp_scrcpy_extract_{Guid.NewGuid():N}");
                try
                {
                    ZipFile.ExtractToDirectory(tempZip, extractTempDir, overwriteFiles: true);
                    string sourceDir = extractTempDir;
                    var subDirs = Directory.GetDirectories(extractTempDir);
                    if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], "scrcpy.exe")))
                    {
                        sourceDir = subDirs[0];
                    }

                    foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
                    {
                        string dest = Path.Combine(_toolsDir, Path.GetFileName(file));
                        File.Copy(file, dest, overwrite: true);
                    }
                }
                finally
                {
                    try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
                    try { if (Directory.Exists(extractTempDir)) Directory.Delete(extractTempDir, true); } catch { }
                }

                string verifiedVer = await ProbeScrcpyVersionAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(verifiedVer))
                {
                    State.EngineReady = true;
                    State.ScrcpyVersion = verifiedVer;
                    State.ParsedScrcpyVersion = ParseVersion(verifiedVer);
                    AppLogger.Log("MobileDesktop", $"scrcpy installed and verified: {verifiedVer}");
                    NotifyStateChanged($"Engine Ready (scrcpy {verifiedVer})");
                    return true;
                }

                NotifyStateChanged("scrcpy extracted, but version check failed.");
                return false;
            }
            catch (Exception ex)
            {
                AppLogger.Log("MobileDesktop", $"EnsureEngineInstalledAsync error: {ex.Message}");
                NotifyStateChanged($"Engine setup failed: {ex.Message}");
                return false;
            }
            finally
            {
                _engineInitLock.Release();
            }
        }

        private async Task<string> ProbeScrcpyVersionAsync(CancellationToken ct = default)
        {
            if (!File.Exists(_localScrcpyPath)) return "";
            var (code, stdout, stderr) = await RunProcessCaptureAsync(_localScrcpyPath, "--version", 8000, ct).ConfigureAwait(false);
            string combined = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
            if (code == 0 && !string.IsNullOrWhiteSpace(combined))
            {
                string firstLine = combined.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
                var m = Regex.Match(firstLine, @"scrcpy\s+([0-9]+(?:\.[0-9]+)+)", RegexOptions.IgnoreCase);
                return m.Success ? m.Groups[1].Value : firstLine;
            }
            return "";
        }

        private static Version? ParseVersion(string verText)
        {
            var m = Regex.Match(verText, @"([0-9]+\.[0-9]+(?:\.[0-9]+)?)");
            if (m.Success && Version.TryParse(m.Groups[1].Value, out var v))
                return v;
            return null;
        }

        #endregion

        #region Wireless ADB Transport (Port 5558) & Freeform Flags

        public async Task<string?> EnsureWirelessTransportAsync(string? androidIp = null, CancellationToken ct = default)
        {
            string? adb = ResolveAdbPath();
            if (string.IsNullOrEmpty(adb))
            {
                NotifyStateChanged("ADB not found. Run Engine Setup first.");
                return null;
            }

            string targetIp = !string.IsNullOrWhiteSpace(androidIp)
                ? androidIp.Trim()
                : (CommandReceiverService.TargetAndroidIp ?? "");

            State.AndroidIp = targetIp;

            var devices = await GetAdbDevicesAsync(adb, ct).ConfigureAwait(false);

            string preferredWireless = !string.IsNullOrEmpty(targetIp) ? $"{targetIp}:{WirelessAdbPort}" : "";
            if (!string.IsNullOrEmpty(preferredWireless) &&
                devices.Any(d => d.Serial.Equals(preferredWireless, StringComparison.OrdinalIgnoreCase) && d.State == "device"))
            {
                State.WirelessBridgeConnected = true;
                State.ActiveSerial = preferredWireless;
                NotifyStateChanged($"Wireless Bridge Ready ({preferredWireless})");
                return preferredWireless;
            }

            var existingWireless = devices.FirstOrDefault(d =>
                d.State == "device" &&
                d.Serial.Contains(':') &&
                (string.IsNullOrEmpty(targetIp) || d.Serial.StartsWith(targetIp + ":", StringComparison.OrdinalIgnoreCase)));
            if (!string.IsNullOrEmpty(existingWireless.Serial))
            {
                State.WirelessBridgeConnected = true;
                State.ActiveSerial = existingWireless.Serial;
                NotifyStateChanged($"Wireless Bridge Ready ({existingWireless.Serial})");
                return existingWireless.Serial;
            }

            if (!string.IsNullOrEmpty(preferredWireless))
            {
                NotifyStateChanged($"Connecting to {preferredWireless}...");
                var (_, outConn, _) = await RunProcessCaptureAsync(adb, $"connect {preferredWireless}", 5000, ct).ConfigureAwait(false);
                if (outConn.Contains("connected to", StringComparison.OrdinalIgnoreCase))
                {
                    State.WirelessBridgeConnected = true;
                    State.ActiveSerial = preferredWireless;
                    NotifyStateChanged($"Wireless Bridge Ready ({preferredWireless})");
                    return preferredWireless;
                }
            }

            var usbDevice = devices.FirstOrDefault(d => d.State == "device" && !d.Serial.Contains(':'));
            if (!string.IsNullOrEmpty(usbDevice.Serial))
            {
                string? liveUsbIp = await DetectDeviceWifiIpOverAdbAsync(adb, usbDevice.Serial, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(liveUsbIp) && !liveUsbIp.Equals(targetIp, StringComparison.OrdinalIgnoreCase))
                {
                    targetIp = liveUsbIp;
                    State.AndroidIp = targetIp;
                    CommandReceiverService.SetTargetAndroidIp(targetIp);
                    preferredWireless = $"{targetIp}:{WirelessAdbPort}";
                    AppLogger.Log("MobileDesktop", $"Auto-detected live phone IP via USB ADB: {targetIp}");
                }

                if (!string.IsNullOrEmpty(preferredWireless) &&
                    devices.Any(d => d.Serial.Equals(preferredWireless, StringComparison.OrdinalIgnoreCase) && d.State == "device"))
                {
                    State.WirelessBridgeConnected = true;
                    State.ActiveSerial = preferredWireless;
                    NotifyStateChanged($"Wireless Bridge Ready ({preferredWireless})");
                    return preferredWireless;
                }

                NotifyStateChanged($"Enabling Wireless ADB on port {WirelessAdbPort} via USB...");
                await RunProcessCaptureAsync(adb, $"-s {usbDevice.Serial} tcpip {WirelessAdbPort}", 6000, ct).ConfigureAwait(false);
                await Task.Delay(1600, ct).ConfigureAwait(false);

                if (!string.IsNullOrEmpty(preferredWireless))
                {
                    var (_, connOut, _) = await RunProcessCaptureAsync(adb, $"connect {preferredWireless}", 6000, ct).ConfigureAwait(false);
                    if (connOut.Contains("connected to", StringComparison.OrdinalIgnoreCase))
                    {
                        State.WirelessBridgeConnected = true;
                        State.ActiveSerial = preferredWireless;
                        NotifyStateChanged($"Wireless Bridge Ready ({preferredWireless})");
                        return preferredWireless;
                    }
                }

                State.WirelessBridgeConnected = false;
                State.ActiveSerial = usbDevice.Serial;
                NotifyStateChanged($"Connected via USB ({usbDevice.Serial})");
                return usbDevice.Serial;
            }

            State.WirelessBridgeConnected = false;
            State.ActiveSerial = "";
            NotifyStateChanged("No ADB bridge detected. Connect USB once or pair via Wireless Debugging.");
            return null;
        }

        public async Task<(bool Success, string Message)> PairWirelessDebuggingAsync(string ipPort, string pairingCode, CancellationToken ct = default)
        {
            string? adb = ResolveAdbPath();
            if (string.IsNullOrEmpty(adb)) return (false, "ADB executable not found.");

            string cleanIpPort = ipPort.Trim();
            string cleanCode = pairingCode.Trim();
            if (string.IsNullOrEmpty(cleanIpPort) || string.IsNullOrEmpty(cleanCode))
                return (false, "Please provide both IP:Port and the 6-digit pairing code.");

            NotifyStateChanged($"Pairing with {cleanIpPort}...");
            var (code, stdout, stderr) = await RunProcessCaptureAsync(adb, $"pair {cleanIpPort} {cleanCode}", 15000, ct).ConfigureAwait(false);
            string combined = $"{stdout} {stderr}".Trim();
            bool ok = code == 0 && combined.Contains("Successfully paired", StringComparison.OrdinalIgnoreCase);
            NotifyStateChanged(ok ? $"Paired with {cleanIpPort}" : $"Pairing failed: {combined}");
            return (ok, combined);
        }

        public async Task<(bool Success, string Message)> ConnectWirelessEndpointAsync(string ipPort, CancellationToken ct = default)
        {
            string? adb = ResolveAdbPath();
            if (string.IsNullOrEmpty(adb)) return (false, "ADB executable not found.");

            string cleanIpPort = ipPort.Trim();
            var (code, stdout, stderr) = await RunProcessCaptureAsync(adb, $"connect {cleanIpPort}", 10000, ct).ConfigureAwait(false);
            string combined = $"{stdout} {stderr}".Trim();
            bool ok = code == 0 && combined.Contains("connected to", StringComparison.OrdinalIgnoreCase);
            if (ok)
            {
                State.WirelessBridgeConnected = true;
                State.ActiveSerial = cleanIpPort;
                var hostPart = cleanIpPort.Split(':')[0];
                if (!string.IsNullOrWhiteSpace(hostPart))
                {
                    State.AndroidIp = hostPart;
                    CommandReceiverService.SetTargetAndroidIp(hostPart);
                }
                NotifyStateChanged($"Wireless Bridge Ready ({cleanIpPort})");
            }
            return (ok, combined);
        }

        public async Task<bool> ConfigureFreeformDesktopFlagsAsync(string targetSerial, CancellationToken ct = default)
        {
            string? adb = ResolveAdbPath();
            if (string.IsNullOrEmpty(adb) || string.IsNullOrWhiteSpace(targetSerial)) return false;

            string[] cmds =
            {
                $"-s {targetSerial} shell settings put global enable_freeform_support 1",
                $"-s {targetSerial} shell settings put global force_resizable_activities 1",
                $"-s {targetSerial} shell settings put global enable_non_resizable_multi_window 1"
            };

            bool allOk = true;
            foreach (var cmd in cmds)
            {
                var (code, _, _) = await RunProcessCaptureAsync(adb, cmd, 5000, ct).ConfigureAwait(false);
                if (code != 0) allOk = false;
            }

            if (allOk)
            {
                State.FreeformEnabled = true;
                NotifyStateChanged();
            }
            return allOk;
        }

        private async Task<List<(string Serial, string State)>> GetAdbDevicesAsync(string adbPath, CancellationToken ct)
        {
            var result = new List<(string Serial, string State)>();
            var (code, stdout, _) = await RunProcessCaptureAsync(adbPath, "devices", 5000, ct).ConfigureAwait(false);
            if (code != 0 || string.IsNullOrWhiteSpace(stdout)) return result;

            foreach (var line in stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2) result.Add((parts[0].Trim(), parts[1].Trim()));
            }
            return result;
        }

        private async Task<string?> DetectDeviceWifiIpOverAdbAsync(string adbPath, string serial, CancellationToken ct)
        {
            foreach (string iface in new[] { "wlan0", "ap0", "swlan0" })
            {
                var (code, stdout, _) = await RunProcessCaptureAsync(adbPath, $"-s {serial} shell ip -f inet addr show {iface}", 5000, ct).ConfigureAwait(false);
                if (code == 0 && !string.IsNullOrWhiteSpace(stdout))
                {
                    var m = Regex.Match(stdout, @"inet\s+(\d+\.\d+\.\d+\.\d+)/");
                    if (m.Success) return m.Groups[1].Value;
                }
            }
            return null;
        }

        #endregion

        #region ADB Device Controls (Back, Recents, Volume, Ringer Mode)

        private async Task<string?> GetActiveSerialAsync(CancellationToken ct = default)
        {
            if (!string.IsNullOrEmpty(State.ActiveSerial)) return State.ActiveSerial;
            return await EnsureWirelessTransportAsync(null, ct).ConfigureAwait(false);
        }

        public async Task<bool> SendBackToActiveSessionAsync(string? sessionId = null)
        {
            string? adb = ResolveAdbPath();
            MobileDesktopSession? target = ResolveTargetSession(sessionId);
            string? serial = target?.TargetSerial ?? State.ActiveSerial;
            if (!string.IsNullOrEmpty(adb) && !string.IsNullOrEmpty(serial))
            {
                string cmd = (target != null && target.VirtualDisplayId > 0)
                    ? $"-s {serial} shell input -d {target.VirtualDisplayId} keyevent KEYCODE_BACK"
                    : $"-s {serial} shell input keyevent KEYCODE_BACK";

                var (code, _, _) = await RunProcessCaptureAsync(adb, cmd, 4000).ConfigureAwait(false);
                if (code == 0) return true;
            }

            // Debugging-free Wi-Fi fallback via DroppAccessibilityService (port 8767)
            await AppStreamService.Instance.SendNavActionAsync("BACK").ConfigureAwait(false);
            return true;
        }

        public async Task<bool> SendRecentsToActiveSessionAsync(string? sessionId = null)
        {
            string? adb = ResolveAdbPath();
            MobileDesktopSession? target = ResolveTargetSession(sessionId);
            string? serial = target?.TargetSerial ?? State.ActiveSerial;
            if (!string.IsNullOrEmpty(adb) && !string.IsNullOrEmpty(serial))
            {
                string cmd = (target != null && target.VirtualDisplayId > 0)
                    ? $"-s {serial} shell input -d {target.VirtualDisplayId} keyevent KEYCODE_APP_SWITCH"
                    : $"-s {serial} shell input keyevent KEYCODE_APP_SWITCH";

                var (code, _, _) = await RunProcessCaptureAsync(adb, cmd, 4000).ConfigureAwait(false);
                if (code == 0) return true;
            }

            await AppStreamService.Instance.SendNavActionAsync("RECENTS").ConfigureAwait(false);
            return true;
        }

        public async Task<(int Current, int Max)> GetMediaVolumeAsync()
        {
            string? adb = ResolveAdbPath();
            string? serial = State.ActiveSerial;
            if (!string.IsNullOrEmpty(adb) && !string.IsNullOrEmpty(serial))
            {
                var (code, stdout, _) = await RunProcessCaptureAsync(adb, $"-s {serial} shell cmd media_session volume --stream 3 --get", 4000).ConfigureAwait(false);
                if (code == 0)
                {
                    var m = Regex.Match(stdout, @"volume is\s+(\d+)\s+in range\s+\[\d+\.\.(\d+)\]");
                    if (m.Success && int.TryParse(m.Groups[1].Value, out int cur) && int.TryParse(m.Groups[2].Value, out int max))
                    {
                        CurrentVolume = cur;
                        MaxVolume = max;
                        return (CurrentVolume, MaxVolume);
                    }
                }
            }

            // Debugging-free Wi-Fi fallback over encrypted port 8767
            await SendDeviceAudioCommandOverWifiAsync("GET").ConfigureAwait(false);
            return (CurrentVolume, MaxVolume);
        }

        public async Task<(int Current, int Max)> AdjustVolumeAsync(bool increase)
        {
            string? adb = ResolveAdbPath();
            string? serial = State.ActiveSerial;
            if (!string.IsNullOrEmpty(adb) && !string.IsNullOrEmpty(serial))
            {
                string keycode = increase ? "KEYCODE_VOLUME_UP" : "KEYCODE_VOLUME_DOWN";
                var (code, _, _) = await RunProcessCaptureAsync(adb, $"-s {serial} shell input keyevent {keycode}", 4000).ConfigureAwait(false);
                if (code == 0)
                {
                    return await GetMediaVolumeAsync().ConfigureAwait(false);
                }
            }

            // Debugging-free Wi-Fi fallback over encrypted port 8767
            await SendDeviceAudioCommandOverWifiAsync(increase ? "VOL_UP" : "VOL_DOWN").ConfigureAwait(false);
            return (CurrentVolume, MaxVolume);
        }

        public async Task<string> SetRingerModeAsync(string mode)
        {
            string normalized = mode.ToUpperInvariant() switch
            {
                "VIBRATE" => "VIBRATE",
                "SILENT" => "SILENT",
                _ => "NORMAL"
            };

            string? adb = ResolveAdbPath();
            string? serial = State.ActiveSerial;
            if (!string.IsNullOrEmpty(adb) && !string.IsNullOrEmpty(serial))
            {
                var (code, _, _) = await RunProcessCaptureAsync(adb, $"-s {serial} shell cmd audio set-ringer-mode {normalized}", 4000).ConfigureAwait(false);
                if (code == 0)
                {
                    CurrentRingerMode = normalized;
                    AppLogger.Log("MobileDesktop", $"Ringer mode set to {normalized} via ADB.");
                    AudioStatusUpdated?.Invoke(CurrentVolume, MaxVolume, CurrentRingerMode);
                    return CurrentRingerMode;
                }
            }

            // Debugging-free Wi-Fi fallback over encrypted port 8767
            CurrentRingerMode = normalized;
            await SendDeviceAudioCommandOverWifiAsync("SET_RINGER", normalized).ConfigureAwait(false);
            return CurrentRingerMode;
        }

        public async Task<bool> SendDeviceAudioCommandOverWifiAsync(string action, string? mode = null)
        {
            var payload = new JsonObject
            {
                ["type"] = "DEVICE_AUDIO_CMD",
                ["Type"] = "DEVICE_AUDIO_CMD",
                ["action"] = action
            };
            if (!string.IsNullOrEmpty(mode))
            {
                payload["mode"] = mode;
            }
            return await CommandReceiverService.SendCommandAsync(payload.ToJsonString()).ConfigureAwait(false);
        }

        public void HandleDeviceAudioStatus(JsonNode json)
        {
            try
            {
                int vol = json["volume"]?.GetValue<int>() ?? CurrentVolume;
                int max = json["maxVolume"]?.GetValue<int>() ?? MaxVolume;
                string ringer = json["ringerMode"]?.ToString()?.ToUpperInvariant() ?? CurrentRingerMode;

                CurrentVolume = vol;
                MaxVolume = max > 0 ? max : 15;
                CurrentRingerMode = ringer;
                AudioStatusUpdated?.Invoke(CurrentVolume, MaxVolume, CurrentRingerMode);
            }
            catch (Exception ex)
            {
                AppLogger.Log("MobileDesktop", $"HandleDeviceAudioStatus error: {ex.Message}");
            }
        }

        public async Task<string> CycleRingerModeAsync()
        {
            string next = CurrentRingerMode switch
            {
                "NORMAL" => "VIBRATE",
                "VIBRATE" => "SILENT",
                _ => "NORMAL"
            };
            return await SetRingerModeAsync(next).ConfigureAwait(false);
        }

        private MobileDesktopSession? ResolveTargetSession(string? sessionId)
        {
            lock (_sessionsLock)
            {
                if (!string.IsNullOrEmpty(sessionId))
                {
                    var exact = _activeSessions.FirstOrDefault(s => s.Id == sessionId);
                    if (exact != null) return exact;
                }
                if (!string.IsNullOrEmpty(_activeFocusedSessionId))
                {
                    var focused = _activeSessions.FirstOrDefault(s => s.Id == _activeFocusedSessionId);
                    if (focused != null) return focused;
                }
                return _activeSessions.LastOrDefault();
            }
        }

        #endregion

        #region Launch Modes & Multi-Window Management

        public async Task<(bool Success, string Message)> LaunchSingleAppAsync(
            string packageName,
            string appName,
            AppWindowPreset preset = AppWindowPreset.Landscape,
            DesktopLaunchOptions? options = null,
            IntPtr ownerHwnd = default,
            bool embedInsideParent = false,
            int? windowX = null,
            int? windowY = null,
            int? windowWidth = null,
            int? windowHeight = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(packageName))
                return (false, "Package name is required.");

            // If this app is already open, just focus & restore it!
            MobileDesktopSession? existing;
            lock (_sessionsLock)
            {
                existing = _activeSessions.FirstOrDefault(s =>
                    s.Mode == "App" && s.PackageName.Equals(packageName, StringComparison.OrdinalIgnoreCase));
            }
            if (existing != null)
            {
                FocusSessionWindow(existing.Id);
                return (true, $"Focused {appName}");
            }

            if (!await EnsureEngineInstalledAsync(ct).ConfigureAwait(false))
                return (false, "scrcpy engine is not installed.");

            string? serial = await EnsureWirelessTransportAsync(null, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(serial))
                return (false, "No Android ADB device available. Connect USB once or pair via Wireless Debugging.");

            options ??= new DesktopLaunchOptions();
            // Strictly honor the user's selected Desktop Resolution & DPI (Full HD 1920x1080, 2K 2560x1440, 4K 3840x2160)
            int dispW = preset == AppWindowPreset.Landscape
                ? Math.Clamp((options.Width / 8) * 8, 1280, 3840)
                : 1080;
            int dispH = preset == AppWindowPreset.Landscape
                ? Math.Clamp((options.Height / 8) * 8, 720, 2160)
                : 2280;
            int dispDpi = preset == AppWindowPreset.Landscape
                ? Math.Clamp(options.Dpi, 120, 360)
                : 480;
            string displaySpec = $"{dispW}x{dispH}/{dispDpi}";

            int winW = windowWidth ?? (preset == AppWindowPreset.Landscape ? 1120 : 420);
            int winH = windowHeight ?? (preset == AppWindowPreset.Landscape ? 680 : 820);
            string safeTitle = $"Dropp - {appName}".Replace("\"", "'");
            int port = AllocateScrcpyPort();
            int bitrate = Math.Clamp(options.BitrateMbps, 8, 60);
            // For 4K (3840x2160), default to H.265 if user left H.264 or keep user's choice when supported; H.265 handles 4K60 cleanly
            string codec = options.VideoCodec.Equals("h265", StringComparison.OrdinalIgnoreCase) || dispW >= 3840
                ? "h265"
                : "h264";

            var sb = new StringBuilder();
            sb.Append($"-s {serial} ");
            sb.Append($"--port={port} ");
            sb.Append($"--new-display={displaySpec} ");
            sb.Append($"--start-app={packageName} ");
            sb.Append("--no-vd-system-decorations ");
            sb.Append("--display-ime-policy=hide ");
            sb.Append($"--video-bit-rate={bitrate}M ");
            sb.Append("--max-fps=60 ");
            sb.Append($"--video-codec={codec} ");
            sb.Append($"--window-title=\"{safeTitle}\" ");
            if (embedInsideParent)
            {
                // Pure borderless video surface hosted inside our custom modern WinUI 3 Fluent window frame (no Win7 chrome!)
                sb.Append("--window-borderless ");
            }
            else
            {
                if (windowX.HasValue) sb.Append($"--window-x={windowX.Value} ");
                if (windowY.HasValue) sb.Append($"--window-y={windowY.Value} ");
            }
            sb.Append($"--window-width={winW} ");
            sb.Append($"--window-height={winH} ");
            if (!options.AudioEnabled) sb.Append("--no-audio ");
            if (ShouldDisableScrcpyClipboard()) sb.Append("--no-clipboard-autosync ");

            return await SpawnTrackedScrcpyAsync(
                title: safeTitle,
                shortTitle: appName,
                mode: "App",
                packageName: packageName,
                preset: preset,
                serial: serial,
                args: sb.ToString().Trim(),
                ownerHwnd: ownerHwnd,
                embedInsideParent: embedInsideParent,
                embedX: windowX ?? 48,
                embedY: windowY ?? 28,
                embedWidth: winW,
                embedHeight: winH,
                ct: ct).ConfigureAwait(false);
        }

        public async Task<(bool Success, string Message)> LaunchPhoneMirrorAsync(
            bool turnScreenOff = true,
            DesktopLaunchOptions? options = null,
            CancellationToken ct = default)
        {
            if (!await EnsureEngineInstalledAsync(ct).ConfigureAwait(false))
                return (false, "scrcpy engine is not installed.");

            string? serial = await EnsureWirelessTransportAsync(null, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(serial))
                return (false, "No Android ADB device available. Connect USB once or pair via Wireless Debugging.");

            options ??= new DesktopLaunchOptions();
            int port = AllocateScrcpyPort();
            var sb = new StringBuilder();
            sb.Append($"-s {serial} ");
            sb.Append($"--port={port} ");
            sb.Append("--stay-awake ");
            if (turnScreenOff) sb.Append("--turn-screen-off ");
            sb.Append($"--video-bit-rate={Math.Clamp(options.BitrateMbps, 4, 32)}M ");
            sb.Append("--max-fps=60 ");
            sb.Append($"--video-codec={(options.VideoCodec.Equals("h265", StringComparison.OrdinalIgnoreCase) ? "h265" : "h264")} ");
            sb.Append("--window-title=\"Dropp - Phone Mirror\" ");
            if (!options.AudioEnabled) sb.Append("--no-audio ");
            if (ShouldDisableScrcpyClipboard()) sb.Append("--no-clipboard-autosync ");

            return await SpawnTrackedScrcpyAsync(
                title: "Dropp - Phone Mirror",
                shortTitle: "Phone Mirror",
                mode: "Mirror",
                packageName: "",
                preset: AppWindowPreset.Portrait,
                serial: serial,
                args: sb.ToString().Trim(),
                ownerHwnd: IntPtr.Zero,
                embedInsideParent: false,
                embedX: 0,
                embedY: 0,
                embedWidth: 0,
                embedHeight: 0,
                ct: ct).ConfigureAwait(false);
        }

        private static bool ShouldDisableScrcpyClipboard()
        {
            return App.ClipboardService != null;
        }

        private async Task<(bool Success, string Message)> SpawnTrackedScrcpyAsync(
            string title,
            string shortTitle,
            string mode,
            string packageName,
            AppWindowPreset preset,
            string serial,
            string args,
            IntPtr ownerHwnd,
            bool embedInsideParent,
            int embedX,
            int embedY,
            int embedWidth,
            int embedHeight,
            CancellationToken ct)
        {
            string? scrcpy = ResolveScrcpyPath();
            if (string.IsNullOrEmpty(scrcpy))
                return (false, "scrcpy.exe not found.");

            // Serialize scrcpy-server jar push & socket bootstrap so simultaneous multi-app launches never collide
            await _scrcpyLaunchLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var stderrBuffer = new StringBuilder();
                var psi = new ProcessStartInfo
                {
                    FileName = scrcpy,
                    Arguments = args,
                    WorkingDirectory = _toolsDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                string? adbPath = ResolveAdbPath();
                if (!string.IsNullOrEmpty(adbPath) && File.Exists(adbPath))
                {
                    psi.Environment["ADB"] = adbPath;
                }

                AppLogger.Log("MobileDesktop", $"Launching scrcpy: {scrcpy} {args}");
                var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };

                var session = new MobileDesktopSession
                {
                    Title = title,
                    ShortTitle = shortTitle,
                    Mode = mode,
                    PackageName = packageName,
                    Preset = preset,
                    TargetSerial = serial,
                    Process = proc
                };

                void InspectLine(string data)
                {
                    if (session.VirtualDisplayId <= 0)
                    {
                        var m = Regex.Match(data, @"New display:.*\(id=(\d+)\)", RegexOptions.IgnoreCase);
                        if (m.Success && int.TryParse(m.Groups[1].Value, out int dispId) && dispId > 0)
                        {
                            session.VirtualDisplayId = dispId;
                            NotifySessionsChanged();
                            if (preset == AppWindowPreset.Landscape)
                            {
                                _ = Task.Run(() => ApplyTabletDisplayOptimizationsAsync(serial, dispId));
                            }
                        }
                    }
                }

                proc.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        lock (stderrBuffer)
                        {
                            if (stderrBuffer.Length < 4000) stderrBuffer.AppendLine(e.Data);
                        }
                        AppLogger.Log("scrcpy", e.Data);
                        InspectLine(e.Data);
                    }
                };
                proc.OutputDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        AppLogger.Log("scrcpy", e.Data);
                        InspectLine(e.Data);
                    }
                };

                if (!proc.Start())
                {
                    return (false, "Failed to start scrcpy process.");
                }

                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                lock (_sessionsLock)
                {
                    _activeSessions.Add(session);
                    _activeFocusedSessionId = session.Id;
                }
                NotifySessionsChanged();

                bool processExited = false;
                proc.Exited += (_, _) =>
                {
                    processExited = true;
                    lock (_sessionsLock)
                    {
                        _activeSessions.Remove(session);
                        if (_activeFocusedSessionId == session.Id)
                        {
                            _activeFocusedSessionId = _activeSessions.LastOrDefault()?.Id ?? "";
                        }
                    }
                    NotifySessionsChanged();
                };

                // Wait until scrcpy finishes pushing server and creates its window (up to ~3s)
                for (int i = 0; i < 25; i++)
                {
                    if (processExited) break;
                    try
                    {
                        if (proc.HasExited)
                        {
                            processExited = true;
                            break;
                        }
                        proc.Refresh();
                        if (proc.MainWindowHandle != IntPtr.Zero)
                        {
                            session.WindowHandle = proc.MainWindowHandle;
                            if (embedInsideParent && ownerHwnd != IntPtr.Zero)
                            {
                                EmbedWindowInsideParent(session.WindowHandle, ownerHwnd, embedX, embedY, embedWidth, embedHeight);
                                session.IsEmbeddedChild = true;
                            }
                            else if (ownerHwnd != IntPtr.Zero)
                            {
                                SetWindowLongPtr64(session.WindowHandle, GWLP_HWNDPARENT, ownerHwnd);
                                SetForegroundWindow(session.WindowHandle);
                            }
                            break;
                        }
                    }
                    catch
                    {
                        processExited = true;
                        break;
                    }
                    await Task.Delay(120, ct).ConfigureAwait(false);
                }

                if (processExited)
                {
                    string err;
                    lock (stderrBuffer) { err = stderrBuffer.ToString(); }
                    string errMsg = string.IsNullOrWhiteSpace(err) ? "scrcpy exited unexpectedly." : err.Trim();
                    if (errMsg.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                        errMsg.Contains("offline", StringComparison.OrdinalIgnoreCase) ||
                        errMsg.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) ||
                        errMsg.Contains("no devices", StringComparison.OrdinalIgnoreCase))
                    {
                        State.WirelessBridgeConnected = false;
                        State.ActiveSerial = "";
                    }
                    NotifyStateChanged($"Switching to Standard Wi-Fi Mode ({errMsg})");
                    try { proc.Dispose(); } catch { }
                    return (false, errMsg);
                }

                NotifyStateChanged($"Running: {title}");
                return (true, $"Launched {title}");
            }
            finally
            {
                _scrcpyLaunchLock.Release();
            }
        }

        private async Task ApplyTabletDisplayOptimizationsAsync(string serial, int displayId)
        {
            string? adb = ResolveAdbPath();
            if (string.IsNullOrEmpty(adb) || string.IsNullOrWhiteSpace(serial) || displayId <= 0) return;

            // Lock virtual display to tablet landscape orientation and ignore portrait-only orientation locks
            // so apps render in tablet/desktop mode (or clean tablet letterboxing for portrait-only apps)
            await RunProcessCaptureAsync(adb, $"-s {serial} shell wm set-ignore-orientation-request -d {displayId} true", 4000).ConfigureAwait(false);
            await RunProcessCaptureAsync(adb, $"-s {serial} shell wm user-rotation -d {displayId} lock 0", 4000).ConfigureAwait(false);
            AppLogger.Log("MobileDesktop", $"Applied tablet orientation optimization to virtual display #{displayId}.");
        }

        private static void EmbedWindowInsideParent(IntPtr childHwnd, IntPtr parentHwnd, int x, int y, int width, int height)
        {
            try
            {
                // Ensure existing XAML bridge child HWND(s) have WS_CLIPSIBLINGS so they never paint over embedded app video
                IntPtr sibling = IntPtr.Zero;
                while ((sibling = FindWindowEx(parentHwnd, sibling, null, null)) != IntPtr.Zero)
                {
                    if (sibling == childHwnd) continue;
                    long sibStyle = GetWindowLongPtr64(sibling, GWL_STYLE).ToInt64();
                    if ((sibStyle & WS_CLIPSIBLINGS) == 0)
                    {
                        SetWindowLongPtr64(sibling, GWL_STYLE, new IntPtr(sibStyle | WS_CLIPSIBLINGS));
                    }
                }

                // Strip ALL legacy Win32/Win7 chrome (caption, borders, thickframe, sysmenu) — render pure frameless video
                // inside our modern WinUI 3 Fluent window frame!
                long style = GetWindowLongPtr64(childHwnd, GWL_STYLE).ToInt64();
                style &= ~(WS_POPUP | WS_CAPTION | WS_THICKFRAME | WS_BORDER | WS_DLGFRAME | WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX);
                style |= WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS;
                SetWindowLongPtr64(childHwnd, GWL_STYLE, new IntPtr(style));

                long exStyle = GetWindowLongPtr64(childHwnd, GWL_EXSTYLE).ToInt64();
                exStyle &= ~(WS_EX_APPWINDOW | WS_EX_WINDOWEDGE | WS_EX_CLIENTEDGE);
                SetWindowLongPtr64(childHwnd, GWL_EXSTYLE, new IntPtr(exStyle));

                SetParent(childHwnd, parentHwnd);
                SetWindowPos(childHwnd, HWND_TOP, x, y, width, height, SWP_FRAMECHANGED | SWP_SHOWWINDOW);
                BringWindowToTop(childHwnd);
            }
            catch (Exception ex)
            {
                AppLogger.Log("MobileDesktop", $"EmbedWindowInsideParent error: {ex.Message}");
            }
        }

        public void RepositionEmbeddedWindow(string sessionId, int x, int y, int width, int height, bool bringToTop = false)
        {
            MobileDesktopSession? target;
            lock (_sessionsLock)
            {
                target = _activeSessions.FirstOrDefault(s => s.Id == sessionId);
                if (target != null && bringToTop) _activeFocusedSessionId = target.Id;
            }
            if (target == null) return;

            IntPtr hwnd = ResolveSessionHwnd(target);
            if (hwnd == IntPtr.Zero) return;

            uint flags = SWP_SHOWWINDOW | (bringToTop ? 0 : (SWP_NOZORDER | SWP_NOACTIVATE));
            SetWindowPos(hwnd, HWND_TOP, x, y, Math.Max(200, width), Math.Max(150, height), flags);
            if (bringToTop)
            {
                BringWindowToTop(hwnd);
            }
        }

        public void SetSessionVisible(string sessionId, bool visible)
        {
            MobileDesktopSession? target;
            lock (_sessionsLock)
            {
                target = _activeSessions.FirstOrDefault(s => s.Id == sessionId);
            }
            if (target == null) return;

            IntPtr hwnd = ResolveSessionHwnd(target);
            if (hwnd == IntPtr.Zero) return;
            ShowWindow(hwnd, visible ? SW_SHOW : SW_HIDE);
            if (visible)
            {
                SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                BringWindowToTop(hwnd);
            }
        }

        public void SetEmbeddedWindowsVisible(bool visible)
        {
            List<MobileDesktopSession> snapshot;
            lock (_sessionsLock)
            {
                snapshot = _activeSessions.Where(s => s.IsEmbeddedChild).ToList();
            }

            foreach (var s in snapshot)
            {
                IntPtr hwnd = ResolveSessionHwnd(s);
                if (hwnd == IntPtr.Zero) continue;
                if (visible)
                {
                    if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
                    else ShowWindow(hwnd, SW_SHOW);
                    SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                }
                else
                {
                    ShowWindow(hwnd, SW_HIDE);
                }
            }
        }

        public void FocusSessionWindow(string sessionId)
        {
            MobileDesktopSession? target;
            lock (_sessionsLock)
            {
                target = _activeSessions.FirstOrDefault(s => s.Id == sessionId);
                if (target != null) _activeFocusedSessionId = target.Id;
            }
            if (target == null) return;

            IntPtr hwnd = ResolveSessionHwnd(target);
            if (hwnd != IntPtr.Zero)
            {
                if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
                else ShowWindow(hwnd, SW_SHOW);
                SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
        }

        public void MinimizeAllSessionWindows()
        {
            List<MobileDesktopSession> snapshot;
            lock (_sessionsLock) { snapshot = _activeSessions.ToList(); }
            foreach (var s in snapshot)
            {
                IntPtr hwnd = ResolveSessionHwnd(s);
                if (hwnd != IntPtr.Zero)
                {
                    ShowWindow(hwnd, s.IsEmbeddedChild ? SW_HIDE : SW_MINIMIZE);
                }
            }
        }

        public int TileSessionWindows(int areaLeft, int areaTop, int areaWidth, int areaHeight)
        {
            List<MobileDesktopSession> appSessions;
            lock (_sessionsLock)
            {
                appSessions = _activeSessions.Where(s => s.Mode == "App").ToList();
            }
            if (appSessions.Count == 0) return 0;

            int count = appSessions.Count;
            int cols = count <= 3 ? count : (int)Math.Ceiling(Math.Sqrt(count));
            int rows = (int)Math.Ceiling((double)count / cols);
            int pad = 16;
            int cellW = Math.Max(360, (areaWidth - pad * (cols + 1)) / cols);
            int cellH = Math.Max(420, (areaHeight - pad * (rows + 1)) / rows);
            int tiledCount = 0;

            for (int i = 0; i < count; i++)
            {
                IntPtr hwnd = ResolveSessionHwnd(appSessions[i]);
                if (hwnd == IntPtr.Zero) continue;

                int col = i % cols;
                int row = i / cols;
                int x = areaLeft + pad + col * (cellW + pad);
                int y = areaTop + pad + row * (cellH + pad);

                if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
                else ShowWindow(hwnd, SW_SHOW);
                // Place at HWND_TOP (IntPtr.Zero) without SWP_NOZORDER so tiled windows rise cleanly to the front
                SetWindowPos(hwnd, IntPtr.Zero, x, y, cellW, cellH, SWP_SHOWWINDOW);
                tiledCount++;
            }
            return tiledCount;
        }

        private static IntPtr ResolveSessionHwnd(MobileDesktopSession session)
        {
            if (session.WindowHandle != IntPtr.Zero) return session.WindowHandle;
            try
            {
                if (session.Process != null && !session.Process.HasExited)
                {
                    session.Process.Refresh();
                    session.WindowHandle = session.Process.MainWindowHandle;
                }
            }
            catch { }
            return session.WindowHandle;
        }

        public void StopSession(string sessionId)
        {
            MobileDesktopSession? target = null;
            lock (_sessionsLock)
            {
                target = _activeSessions.FirstOrDefault(s => s.Id == sessionId);
                if (target != null) _activeSessions.Remove(target);
            }

            if (target?.Process != null)
            {
                try
                {
                    if (!target.Process.HasExited)
                    {
                        target.Process.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Log("MobileDesktop", $"Error stopping session {target.Title}: {ex.Message}");
                }
            }
            NotifySessionsChanged();
        }

        public void StopAllSessions()
        {
            List<MobileDesktopSession> snapshot;
            lock (_sessionsLock)
            {
                snapshot = _activeSessions.ToList();
                _activeSessions.Clear();
                _activeFocusedSessionId = "";
            }

            foreach (var session in snapshot)
            {
                try
                {
                    if (session.Process != null && !session.Process.HasExited)
                    {
                        session.Process.Kill(entireProcessTree: true);
                    }
                }
                catch { }
            }

            if (snapshot.Count > 0)
            {
                AppLogger.Log("MobileDesktop", $"Terminated {snapshot.Count} active Mobile Desktop / App Stream session(s).");
                NotifySessionsChanged();
                NotifyStateChanged("All sessions stopped.");
            }
        }

        #endregion

        #region Encrypted App Catalog, Desktop Status & Notifications (Port 8767)

        public async Task<bool> RequestAppsCatalogAsync(bool forceRefresh = false)
        {
            string reqId = Guid.NewGuid().ToString("N");
            var req = new JsonObject
            {
                ["type"] = "GET_APPS_REQ",
                ["Type"] = "GET_APPS_REQ",
                ["requestId"] = reqId,
                ["forceRefresh"] = forceRefresh
            };
            AppLogger.Log("MobileDesktop", $"Sending GET_APPS_REQ (requestId={reqId}, forceRefresh={forceRefresh})...");
            return await CommandReceiverService.SendCommandAsync(req.ToJsonString()).ConfigureAwait(false);
        }

        public async Task<bool> RequestDesktopStatusAsync()
        {
            string reqId = Guid.NewGuid().ToString("N");
            var req = new JsonObject
            {
                ["type"] = "DESKTOP_STATUS_REQ",
                ["Type"] = "DESKTOP_STATUS_REQ",
                ["requestId"] = reqId
            };
            AppLogger.Log("MobileDesktop", $"Sending DESKTOP_STATUS_REQ (requestId={reqId})...");
            return await CommandReceiverService.SendCommandAsync(req.ToJsonString()).ConfigureAwait(false);
        }

        public async Task<bool> RequestActiveNotificationsAsync()
        {
            var req = new JsonObject
            {
                ["type"] = "GET_NOTIFICATIONS_REQ",
                ["Type"] = "GET_NOTIFICATIONS_REQ"
            };
            return await CommandReceiverService.SendCommandAsync(req.ToJsonString()).ConfigureAwait(false);
        }

        public async Task DismissNotificationAsync(string notificationKey)
        {
            if (string.IsNullOrWhiteSpace(notificationKey)) return;
            RemoveNotificationLocal(notificationKey);

            var payload = new JsonObject
            {
                ["type"] = "NOTIFICATION_DISMISS",
                ["Type"] = "NOTIFICATION_DISMISS",
                ["notificationKey"] = notificationKey
            };
            await CommandReceiverService.SendCommandAsync(payload.ToJsonString()).ConfigureAwait(false);
        }

        public async Task ClearAllNotificationsAsync()
        {
            List<string> keys;
            lock (_notifLock)
            {
                keys = _notifications.Select(n => n.NotificationKey).ToList();
                _notifications.Clear();
            }
            NotifyNotificationsChanged();

            foreach (var key in keys)
            {
                if (string.IsNullOrWhiteSpace(key)) continue;
                var payload = new JsonObject
                {
                    ["type"] = "NOTIFICATION_DISMISS",
                    ["Type"] = "NOTIFICATION_DISMISS",
                    ["notificationKey"] = key
                };
                await CommandReceiverService.SendCommandAsync(payload.ToJsonString()).ConfigureAwait(false);
            }
        }

        public void AddOrUpdateNotification(string key, string pkg, string appName, string title, string text, long timestamp)
        {
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(text)) return;
            lock (_notifLock)
            {
                _notifications.RemoveAll(n => !string.IsNullOrEmpty(key) && n.NotificationKey == key);
                _notifications.Insert(0, new DesktopNotificationItem
                {
                    NotificationKey = key,
                    PackageName = pkg,
                    AppName = string.IsNullOrWhiteSpace(appName) ? pkg : appName,
                    Title = string.IsNullOrWhiteSpace(title) ? appName : title,
                    Text = text,
                    Timestamp = timestamp
                });
                if (_notifications.Count > 40)
                {
                    _notifications.RemoveRange(40, _notifications.Count - 40);
                }
            }
            NotifyNotificationsChanged();
        }

        public void RemoveNotificationLocal(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            bool removed;
            lock (_notifLock)
            {
                removed = _notifications.RemoveAll(n => n.NotificationKey == key) > 0;
            }
            if (removed) NotifyNotificationsChanged();
        }

        public void HandleNotificationsListResponse(JsonNode json)
        {
            try
            {
                var arr = json["notifications"]?.AsArray();
                var parsed = new List<DesktopNotificationItem>();
                if (arr != null)
                {
                    foreach (var n in arr)
                    {
                        if (n == null) continue;
                        parsed.Add(new DesktopNotificationItem
                        {
                            NotificationKey = n["notificationKey"]?.ToString() ?? "",
                            PackageName = n["packageName"]?.ToString() ?? "",
                            AppName = n["appName"]?.ToString() ?? "",
                            Title = n["title"]?.ToString() ?? "",
                            Text = n["text"]?.ToString() ?? "",
                            Timestamp = n["timestamp"]?.GetValue<long>() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        });
                    }
                }
                lock (_notifLock)
                {
                    _notifications.Clear();
                    _notifications.AddRange(parsed);
                }
                AppLogger.Log("MobileDesktop", $"Received NOTIFICATIONS_LIST_RES: {parsed.Count} active notification(s).");
                NotifyNotificationsChanged();
            }
            catch (Exception ex)
            {
                AppLogger.Log("MobileDesktop", $"HandleNotificationsListResponse error: {ex.Message}");
            }
        }

        public void HandleGetAppsResponse(JsonNode json)
        {
            try
            {
                string reqId = json["requestId"]?.ToString() ?? "";
                int batchIndex = json["batchIndex"]?.GetValue<int>() ?? 0;
                int totalBatches = json["totalBatches"]?.GetValue<int>() ?? 1;
                var arr = json["apps"]?.AsArray();

                var batchItems = new List<AndroidAppInfo>();
                if (arr != null)
                {
                    foreach (var node in arr)
                    {
                        if (node == null) continue;
                        string pkg = node["packageName"]?.ToString() ?? "";
                        string name = node["appName"]?.ToString() ?? pkg;
                        string icon = node["iconBase64"]?.ToString() ?? "";
                        if (!string.IsNullOrEmpty(pkg))
                        {
                            batchItems.Add(new AndroidAppInfo
                            {
                                PackageName = pkg,
                                AppName = name,
                                IconBase64 = icon
                            });
                        }
                    }
                }

                List<AndroidAppInfo>? completedList = null;
                lock (_catalogLock)
                {
                    if (batchIndex == 0 || (!string.IsNullOrEmpty(reqId) && reqId != _activeRequestId))
                    {
                        _pendingBatch.Clear();
                        _activeRequestId = reqId;
                        _expectedBatches = totalBatches;
                        _receivedBatches = 0;
                    }

                    _pendingBatch.AddRange(batchItems);
                    _receivedBatches++;

                    if (_receivedBatches >= _expectedBatches)
                    {
                        AppsCatalog.Clear();
                        AppsCatalog.AddRange(_pendingBatch);
                        completedList = new List<AndroidAppInfo>(AppsCatalog);
                    }
                }

                if (completedList != null)
                {
                    AppLogger.Log("MobileDesktop", $"Received complete GET_APPS_RES catalog: {completedList.Count} Android apps.");
                    AppsCatalogUpdated?.Invoke(completedList);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Log("MobileDesktop", $"HandleGetAppsResponse error: {ex.Message}");
            }
        }

        public void HandleDesktopStatusResponse(JsonNode json)
        {
            try
            {
                var status = new DesktopDeviceStatus
                {
                    SdkInt = json["sdkInt"]?.GetValue<int>() ?? 0,
                    AndroidRelease = json["androidRelease"]?.ToString() ?? "",
                    DeviceModel = json["deviceModel"]?.ToString() ?? "",
                    ScreenWidth = json["screenWidth"]?.GetValue<int>() ?? 0,
                    ScreenHeight = json["screenHeight"]?.GetValue<int>() ?? 0,
                    DensityDpi = json["densityDpi"]?.GetValue<int>() ?? 0,
                    EnableFreeformSupport = json["enableFreeformSupport"]?.GetValue<bool>() ?? false,
                    ForceResizableActivities = json["forceResizableActivities"]?.GetValue<bool>() ?? false
                };

                DeviceStatus = status;
                State.FreeformEnabled = status.EnableFreeformSupport;
                AppLogger.Log("MobileDesktop", $"Received DESKTOP_STATUS_RES: {status.DeviceModel} (Android {status.AndroidRelease} / SDK {status.SdkInt}, freeform={status.EnableFreeformSupport})");
                DeviceStatusUpdated?.Invoke(status);
                NotifyStateChanged();
            }
            catch (Exception ex)
            {
                AppLogger.Log("MobileDesktop", $"HandleDesktopStatusResponse error: {ex.Message}");
            }
        }

        #endregion

        #region Process Helper

        private static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessCaptureAsync(
            string fileName,
            string arguments,
            int timeoutMs = 10000,
            CancellationToken ct = default)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var proc = new Process { StartInfo = psi };
                if (!proc.Start()) return (-1, "", "Failed to start process.");

                var outTask = proc.StandardOutput.ReadToEndAsync(ct);
                var errTask = proc.StandardError.ReadToEndAsync(ct);

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeoutMs);

                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    return (-1, "", "Command timed out.");
                }

                string stdout = await outTask.ConfigureAwait(false);
                string stderr = await errTask.ConfigureAwait(false);
                return (proc.ExitCode, stdout, stderr);
            }
            catch (Exception ex)
            {
                return (-1, "", ex.Message);
            }
        }

        #endregion
    }
}
