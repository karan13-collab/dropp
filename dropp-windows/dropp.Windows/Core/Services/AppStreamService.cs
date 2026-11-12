using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using dropp.Windows.Core.Diagnostics;

namespace dropp.Windows.Services
{
    public class AndroidAppInfo
    {
        public string PackageName { get; set; } = "";
        public string AppName { get; set; } = "";
        public string IconBase64 { get; set; } = "";
        public Microsoft.UI.Xaml.Media.ImageSource? IconSource { get; set; }
    }

    public class AppStreamStatusEventArgs : EventArgs
    {
        public string State { get; set; } = "STOPPED";
        public string PackageName { get; set; } = "";
        public string AppName { get; set; } = "";
        public int Width { get; set; }
        public int Height { get; set; }
        public bool TouchEnabled { get; set; }
        public string? Error { get; set; }
    }

    public class AppStreamService : IDisposable
    {
        public const int AppStreamPort = 8769;
        private const uint MagicAPP1 = 0x41505031; // "APP1"

        private static AppStreamService? _instance;
        public static AppStreamService Instance => _instance ??= new AppStreamService();

        private readonly object _catalogLock = new();
        private readonly List<AndroidAppInfo> _pendingBatch = new();
        private int _expectedBatches = 0;
        private int _receivedBatches = 0;

        public List<AndroidAppInfo> AppsCatalog { get; } = new();
        public bool IsStreaming { get; private set; }
        public bool TouchEnabled { get; private set; }
        public string CurrentPackageName { get; private set; } = "";
        public string CurrentAppName { get; private set; } = "";
        public string CaptureMode { get; set; } = "FULL_SCREEN";

        private TcpClient? _tcpClient;
        private CancellationTokenSource? _streamCts;
        private Task? _readerTask;

        public event Action<List<AndroidAppInfo>>? AppsCatalogUpdated;
        public event Action<AppStreamStatusEventArgs>? StatusUpdated;
        public event Action<SoftwareBitmap>? FrameReceived;
        public event Action<double>? FpsUpdated;

        private AppStreamService() { }

        public async Task<bool> RequestAppsListAsync()
        {
            var req = new JsonObject
            {
                ["type"] = "APPS_LIST_REQ",
                ["Type"] = "APPS_LIST_REQ"
            };
            AppLogger.Log("AppStream", "Requesting installed app catalog from Android...");
            return await CommandReceiverService.SendCommandAsync(req.ToJsonString());
        }

        public void HandleAppsListResponse(JsonNode json)
        {
            try
            {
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
                    if (batchIndex == 0)
                    {
                        _pendingBatch.Clear();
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
                    AppLogger.Log("AppStream", $"Received complete Android app catalog ({completedList.Count} apps).");
                    AppsCatalogUpdated?.Invoke(completedList);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Log("AppStream", $"Error parsing APPS_LIST_RES: {ex.Message}");
            }
        }

        public async Task<bool> StartAppStreamAsync(AndroidAppInfo app, string? captureMode = null, int maxLongSide = 840, int fps = 60)
        {
            string mode = !string.IsNullOrWhiteSpace(captureMode)
                ? captureMode
                : (string.IsNullOrWhiteSpace(app.PackageName) ? "FULL_SCREEN" : "SINGLE_APP");
            CurrentPackageName = app.PackageName;
            CurrentAppName = app.AppName;

            var req = new JsonObject
            {
                ["type"] = "APP_STREAM_START_REQ",
                ["Type"] = "APP_STREAM_START_REQ",
                ["packageName"] = app.PackageName,
                ["appName"] = app.AppName,
                ["captureMode"] = mode,
                ["maxLongSide"] = maxLongSide,
                ["fps"] = fps
            };

            AppLogger.Log("AppStream", $"Sending APP_STREAM_START_REQ for {app.AppName} ({app.PackageName}) mode={mode} fps={fps}...");
            return await CommandReceiverService.SendCommandAsync(req.ToJsonString());
        }

        public Task<bool> StartFullScreenMirrorAsync(int maxLongSide = 840, int fps = 60)
        {
            var fullScreenTarget = new AndroidAppInfo
            {
                PackageName = "",
                AppName = "Phone Screen"
            };
            return StartAppStreamAsync(fullScreenTarget, "FULL_SCREEN", maxLongSide, fps);
        }

        public async Task StopAppStreamAsync()
        {
            DisconnectSocket();
            IsStreaming = false;
            var req = new JsonObject
            {
                ["type"] = "APP_STREAM_STOP_REQ",
                ["Type"] = "APP_STREAM_STOP_REQ"
            };
            await CommandReceiverService.SendCommandAsync(req.ToJsonString());
        }

        public void HandleStreamStatus(JsonNode json)
        {
            string state = (json["state"] ?? json["State"])?.ToString()?.ToUpperInvariant() ?? "STOPPED";
            string pkg = json["packageName"]?.ToString() ?? CurrentPackageName;
            string appName = json["appName"]?.ToString() ?? CurrentAppName;
            int width = json["width"]?.GetValue<int>() ?? 0;
            int height = json["height"]?.GetValue<int>() ?? 0;
            bool touchEnabled = json["touchEnabled"]?.GetValue<bool>() ?? false;
            string? error = json["error"]?.ToString();

            TouchEnabled = touchEnabled;
            CurrentPackageName = pkg;
            CurrentAppName = appName;

            AppLogger.Log("AppStream", $"APP_STREAM_STATUS: state={state}, app={appName}, size={width}x{height}, touch={touchEnabled}");

            if (state == "STREAMING")
            {
                IsStreaming = true;
                EnsureConnectedToStreamSocket();
            }
            else if (state == "STOPPED" || state == "PERMISSION_DENIED" || state == "ERROR")
            {
                IsStreaming = false;
                DisconnectSocket();
            }

            StatusUpdated?.Invoke(new AppStreamStatusEventArgs
            {
                State = state,
                PackageName = pkg,
                AppName = appName,
                Width = width,
                Height = height,
                TouchEnabled = touchEnabled,
                Error = error
            });
        }

        private void EnsureConnectedToStreamSocket()
        {
            if (_readerTask != null && !_readerTask.IsCompleted) return;

            string? targetIp = CommandReceiverService.TargetAndroidIp;
            if (string.IsNullOrEmpty(targetIp)) return;

            _streamCts?.Cancel();
            _streamCts = new CancellationTokenSource();
            var token = _streamCts.Token;

            _readerTask = Task.Run(() => ConnectAndReadFramesAsync(targetIp, token), token);
        }

        private async Task ConnectAndReadFramesAsync(string targetIp, CancellationToken token)
        {
            TcpClient? client = null;
            try
            {
                for (int attempt = 1; attempt <= 6 && !token.IsCancellationRequested; attempt++)
                {
                    try
                    {
                        client = new TcpClient { NoDelay = true, ReceiveBufferSize = 1024 * 1024 };
                        await client.ConnectAsync(targetIp, AppStreamPort, token);
                        break;
                    }
                    catch
                    {
                        client?.Dispose();
                        client = null;
                        await Task.Delay(300, token);
                    }
                }

                if (client == null || !client.Connected)
                {
                    AppLogger.Log("AppStream", $"Failed to connect to {targetIp}:{AppStreamPort}");
                    return;
                }

                _tcpClient = client;
                AppLogger.Log("AppStream", $"Connected to Android AppStream socket {targetIp}:{AppStreamPort}");

                using var stream = client.GetStream();
                byte[] headerBuf = new byte[16];
                var fpsSw = Stopwatch.StartNew();
                int frameCount = 0;

                byte[]? latestJpeg = null;
                var frameSignal = new SemaphoreSlim(0, 1);
                var decodeTask = Task.Run(async () =>
                {
                    while (!token.IsCancellationRequested)
                    {
                        try
                        {
                            await frameSignal.WaitAsync(token);
                        }
                        catch (OperationCanceledException) { break; }

                        var nextJpeg = Interlocked.Exchange(ref latestJpeg, null);
                        if (nextJpeg == null) continue;

                        var bmp = await DecodeJpegToSoftwareBitmapAsync(nextJpeg);
                        if (bmp != null)
                        {
                            frameCount++;
                            if (fpsSw.ElapsedMilliseconds >= 1000)
                            {
                                double fps = frameCount * 1000.0 / fpsSw.ElapsedMilliseconds;
                                FpsUpdated?.Invoke(fps);
                                frameCount = 0;
                                fpsSw.Restart();
                            }
                            FrameReceived?.Invoke(bmp);
                        }
                    }
                }, token);

                try
                {
                    while (!token.IsCancellationRequested && client.Connected)
                    {
                        if (!await ReadExactAsync(stream, headerBuf, 16, token)) break;

                        uint magic = BinaryPrimitives.ReadUInt32BigEndian(headerBuf.AsSpan(0, 4));
                        if (magic != MagicAPP1)
                        {
                            AppLogger.Log("AppStream", $"Invalid frame magic 0x{magic:X8}, closing stream.");
                            break;
                        }

                        int payloadLen = BinaryPrimitives.ReadInt32BigEndian(headerBuf.AsSpan(4, 4));
                        if (payloadLen <= 0 || payloadLen > 12 * 1024 * 1024) break;

                        byte[] jpeg = new byte[payloadLen];
                        if (!await ReadExactAsync(stream, jpeg, payloadLen, token)) break;

                        Interlocked.Exchange(ref latestJpeg, jpeg);
                        if (frameSignal.CurrentCount == 0)
                        {
                            try { frameSignal.Release(); } catch { }
                        }
                    }
                }
                finally
                {
                    frameSignal.Dispose();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLogger.Log("AppStream", $"Stream reader ended: {ex.Message}");
            }
            finally
            {
                try { client?.Close(); } catch { }
            }
        }

        private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int count, CancellationToken token)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), token);
                if (read == 0) return false;
                offset += read;
            }
            return true;
        }

        private static async Task<SoftwareBitmap?> DecodeJpegToSoftwareBitmapAsync(byte[] jpegBytes)
        {
            try
            {
                using var ms = new InMemoryRandomAccessStream();
                await ms.WriteAsync(jpegBytes.AsBuffer());
                ms.Seek(0);

                var decoder = await BitmapDecoder.CreateAsync(ms);
                return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            }
            catch
            {
                return null;
            }
        }

        private void DisconnectSocket()
        {
            try { _streamCts?.Cancel(); } catch { }
            try { _tcpClient?.Close(); } catch { }
            _tcpClient = null;
        }

        public Task SendTapAsync(double xRatio, double yRatio)
        {
            var payload = new JsonObject
            {
                ["type"] = "APP_INPUT_EVENT",
                ["action"] = "TAP",
                ["x"] = Math.Clamp(xRatio, 0.0, 1.0),
                ["y"] = Math.Clamp(yRatio, 0.0, 1.0)
            };
            return CommandReceiverService.SendCommandAsync(payload.ToJsonString());
        }

        public Task SendSwipeAsync(double x1, double y1, double x2, double y2, int durationMs = 240)
        {
            var payload = new JsonObject
            {
                ["type"] = "APP_INPUT_EVENT",
                ["action"] = "SWIPE",
                ["x1"] = Math.Clamp(x1, 0.0, 1.0),
                ["y1"] = Math.Clamp(y1, 0.0, 1.0),
                ["x2"] = Math.Clamp(x2, 0.0, 1.0),
                ["y2"] = Math.Clamp(y2, 0.0, 1.0),
                ["durationMs"] = durationMs
            };
            return CommandReceiverService.SendCommandAsync(payload.ToJsonString());
        }

        public Task SendNavActionAsync(string navAction)
        {
            var payload = new JsonObject
            {
                ["type"] = "APP_INPUT_EVENT",
                ["action"] = "NAV",
                ["navAction"] = navAction
            };
            return CommandReceiverService.SendCommandAsync(payload.ToJsonString());
        }

        public Task RequestOpenAccessibilitySettingsAsync()
        {
            var payload = new JsonObject
            {
                ["type"] = "APP_ACCESSIBILITY_OPEN_REQ"
            };
            return CommandReceiverService.SendCommandAsync(payload.ToJsonString());
        }

        public void Dispose()
        {
            DisconnectSocket();
            _streamCts?.Dispose();
        }
    }
}

