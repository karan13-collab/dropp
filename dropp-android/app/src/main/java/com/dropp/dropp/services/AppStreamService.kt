package com.dropp.dropp.services

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.graphics.Bitmap
import android.graphics.PixelFormat
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.ImageReader
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.IBinder
import android.os.Looper
import android.provider.Settings
import android.util.DisplayMetrics
import android.util.Log
import android.view.Display
import android.view.WindowManager
import androidx.core.app.NotificationCompat
import com.dropp.dropp.MainActivity
import com.dropp.dropp.core.networking.CommandTransferManager
import com.dropp.dropp.ui.AppStreamPermissionActivity
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.DataOutputStream
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

class AppStreamService : Service() {

    companion object {
        private const val TAG = "AppStreamService"
        const val APP_STREAM_PORT = 8769
        private const val MAGIC_APP1 = 0x41505031 // "APP1"

        const val ACTION_START = "com.dropp.dropp.action.START_APP_STREAM"
        const val ACTION_SWITCH_APP = "com.dropp.dropp.action.SWITCH_APP_STREAM"
        const val ACTION_STOP = "com.dropp.dropp.action.STOP_APP_STREAM"

        const val EXTRA_RESULT_CODE = "extra_result_code"
        const val EXTRA_RESULT_DATA = "extra_result_data"
        const val EXTRA_PACKAGE_NAME = "extra_package_name"
        const val EXTRA_APP_NAME = "extra_app_name"
        const val EXTRA_CAPTURE_MODE = "extra_capture_mode"
        const val EXTRA_MAX_LONG_SIDE = "extra_max_long_side"
        const val EXTRA_FPS = "extra_fps"

        private const val NOTIFICATION_ID = 4050
        private const val NOTIFICATION_PROMPT_ID = 4051
        private const val CHANNEL_ID = "dropp_app_stream"
        private const val PROMPT_CHANNEL_ID = "dropp_app_stream_prompt"

        @Volatile
        var isRunning: Boolean = false
            private set

        @Volatile
        var currentPackageName: String = ""
            private set

        @Volatile
        var currentAppName: String = ""
            private set

        @Volatile
        var currentCaptureMode: String = "SINGLE_APP"
            private set

        fun handleStartRequest(
            context: Context,
            packageName: String,
            appName: String,
            captureMode: String = "SINGLE_APP",
            maxLongSide: Int = 1080,
            fps: Int = 60
        ) {
            val appCtx = context.applicationContext
            val normalizedMode = if (captureMode.equals("FULL_SCREEN", ignoreCase = true) || packageName.isBlank()) "FULL_SCREEN" else "SINGLE_APP"

            if (isRunning) {
                val modeChanged = !normalizedMode.equals(currentCaptureMode, ignoreCase = true)
                val singleAppChanged = normalizedMode == "SINGLE_APP" && packageName.isNotBlank() && packageName != currentPackageName
                if (!modeChanged && !singleAppChanged) {
                    val intent = Intent(appCtx, AppStreamService::class.java).apply {
                        action = ACTION_SWITCH_APP
                        putExtra(EXTRA_PACKAGE_NAME, packageName)
                        putExtra(EXTRA_APP_NAME, appName)
                        putExtra(EXTRA_CAPTURE_MODE, normalizedMode)
                        putExtra(EXTRA_MAX_LONG_SIDE, maxLongSide)
                        putExtra(EXTRA_FPS, fps)
                    }
                    appCtx.startService(intent)
                    return
                }
                // Capture mode changed or switching isolated single app: stop current projection and re-prompt
                stop(appCtx)
            }

            sendStreamStatus(
                appCtx,
                state = "WAITING_PERMISSION",
                packageName = packageName,
                appName = appName,
                width = 0,
                height = 0
            )

            val permIntent = Intent(appCtx, AppStreamPermissionActivity::class.java).apply {
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                putExtra(EXTRA_PACKAGE_NAME, packageName)
                putExtra(EXTRA_APP_NAME, appName)
                putExtra(EXTRA_CAPTURE_MODE, normalizedMode)
                putExtra(EXTRA_MAX_LONG_SIDE, maxLongSide)
                putExtra(EXTRA_FPS, fps)
            }

            if (Settings.canDrawOverlays(appCtx)) {
                try {
                    appCtx.startActivity(permIntent)
                    return
                } catch (e: Exception) {
                    Log.w(TAG, "Direct startActivity failed even with overlay: ${e.message}")
                }
            }

            // Fallback / standard Android 10+ BAL-safe path: high-priority fullScreenIntent + heads-up notification
            showPermissionPromptNotification(appCtx, permIntent, appName.ifBlank { packageName })
            try {
                appCtx.startActivity(permIntent)
            } catch (e: Exception) {
                Log.w(TAG, "Background startActivity blocked (expected without SYSTEM_ALERT_WINDOW): ${e.message}")
            }
        }

        private fun showPermissionPromptNotification(context: Context, permIntent: Intent, displayAppName: String) {
            val nm = context.getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                val ch = NotificationChannel(
                    PROMPT_CHANNEL_ID,
                    "App Stream Consent",
                    NotificationManager.IMPORTANCE_HIGH
                ).apply {
                    description = "Prompts to allow streaming an app to your Windows PC"
                    lockscreenVisibility = Notification.VISIBILITY_PUBLIC
                }
                nm.createNotificationChannel(ch)
            }

            val pendingIntent = PendingIntent.getActivity(
                context,
                NOTIFICATION_PROMPT_ID,
                permIntent,
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )

            val notification = NotificationCompat.Builder(context, PROMPT_CHANNEL_ID)
                .setSmallIcon(android.R.drawable.ic_menu_view)
                .setContentTitle("Stream $displayAppName to PC")
                .setContentText("Tap to allow screen streaming to Dropp on Windows")
                .setPriority(NotificationCompat.PRIORITY_HIGH)
                .setCategory(NotificationCompat.CATEGORY_CALL)
                .setAutoCancel(true)
                .setContentIntent(pendingIntent)
                .setFullScreenIntent(pendingIntent, true)
                .build()

            nm.notify(NOTIFICATION_PROMPT_ID, notification)
        }

        fun cancelPermissionPromptNotification(context: Context) {
            val nm = context.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager
            nm?.cancel(NOTIFICATION_PROMPT_ID)
        }

        fun startWithProjection(
            context: Context,
            resultCode: Int,
            data: Intent,
            packageName: String,
            appName: String,
            captureMode: String = "SINGLE_APP",
            maxLongSide: Int = 1080,
            fps: Int = 60
        ) {
            val appCtx = context.applicationContext
            val intent = Intent(appCtx, AppStreamService::class.java).apply {
                action = ACTION_START
                putExtra(EXTRA_RESULT_CODE, resultCode)
                putExtra(EXTRA_RESULT_DATA, data)
                putExtra(EXTRA_PACKAGE_NAME, packageName)
                putExtra(EXTRA_APP_NAME, appName)
                putExtra(EXTRA_CAPTURE_MODE, captureMode)
                putExtra(EXTRA_MAX_LONG_SIDE, maxLongSide)
                putExtra(EXTRA_FPS, fps)
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                appCtx.startForegroundService(intent)
            } else {
                appCtx.startService(intent)
            }
        }

        fun stop(context: Context) {
            if (!isRunning) return
            val intent = Intent(context.applicationContext, AppStreamService::class.java).apply {
                action = ACTION_STOP
            }
            context.applicationContext.startService(intent)
        }

        fun sendStreamStatus(
            context: Context,
            state: String,
            packageName: String,
            appName: String,
            width: Int,
            height: Int,
            error: String? = null
        ) {
            try {
                val payload = JSONObject().apply {
                    put("type", "APP_STREAM_STATUS")
                    put("Type", "APP_STREAM_STATUS")
                    put("state", state)
                    put("State", state)
                    put("packageName", packageName)
                    put("appName", appName)
                    put("port", APP_STREAM_PORT)
                    put("width", width)
                    put("height", height)
                    put("touchEnabled", DroppAccessibilityService.isEnabled())
                    if (!error.isNullOrBlank()) {
                        put("error", error)
                    }
                }
                CommandTransferManager.sendCommand(context, payload.toString())
            } catch (e: Exception) {
                Log.w(TAG, "Failed to send APP_STREAM_STATUS ($state): ${e.message}")
            }
        }
    }

    private var mediaProjection: MediaProjection? = null
    private var virtualDisplay: VirtualDisplay? = null
    private var imageReader: ImageReader? = null
    private var captureThread: HandlerThread? = null
    private var captureHandler: Handler? = null

    private var serverSocket: ServerSocket? = null
    private var activeClient: Socket? = null
    private var dataOut: DataOutputStream? = null
    private val socketLock = Any()

    private data class PendingFrame(val width: Int, val height: Int, val jpegBytes: ByteArray)

    private val isEncodingFrame = AtomicBoolean(false)
    private val isSendScheduled = AtomicBoolean(false)
    private val pendingFrame = AtomicReference<PendingFrame?>(null)
    private var sendExecutor = Executors.newSingleThreadExecutor()
    private var reusableBitmap: Bitmap? = null
    private val reusableBaos = ByteArrayOutputStream(96 * 1024)

    private var lastFrameSentNs = 0L
    private var targetFps = 60
    private var maxLongSidePx = 1080
    private var streamWidth = 540
    private var streamHeight = 1200
    private var screenDensityDpi = 320

    private var displayManager: DisplayManager? = null
    private val displayListener = object : DisplayManager.DisplayListener {
        override fun onDisplayAdded(displayId: Int) {}
        override fun onDisplayRemoved(displayId: Int) {}
        override fun onDisplayChanged(displayId: Int) {
            if (displayId == Display.DEFAULT_DISPLAY && isRunning) {
                checkAndResizeForOrientation()
            }
        }
    }

    private val projectionCallback = object : MediaProjection.Callback() {
        override fun onStop() {
            Log.i(TAG, "MediaProjection stopped by system or user.")
            stopStreamingInternal()
        }
    }

    override fun onCreate() {
        super.onCreate()
        createNotificationChannel()
        displayManager = getSystemService(Context.DISPLAY_SERVICE) as? DisplayManager
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                stopStreamingInternal()
                return START_NOT_STICKY
            }

            ACTION_SWITCH_APP -> {
                val pkg = intent.getStringExtra(EXTRA_PACKAGE_NAME).orEmpty()
                val app = intent.getStringExtra(EXTRA_APP_NAME).orEmpty()
                val mode = intent.getStringExtra(EXTRA_CAPTURE_MODE) ?: if (pkg.isBlank()) "FULL_SCREEN" else "SINGLE_APP"
                currentCaptureMode = mode
                if (pkg.isNotBlank()) {
                    currentPackageName = pkg
                    currentAppName = app.ifBlank { pkg }
                    launchTargetApp(pkg)
                } else {
                    currentPackageName = ""
                    currentAppName = app.ifBlank { "Phone Screen" }
                }
                sendStreamStatus(this, "STREAMING", currentPackageName, currentAppName, streamWidth, streamHeight)
                return START_NOT_STICKY
            }

            ACTION_START -> {
                if (isRunning) {
                    val pkg = intent.getStringExtra(EXTRA_PACKAGE_NAME).orEmpty()
                    val app = intent.getStringExtra(EXTRA_APP_NAME).orEmpty()
                    if (pkg.isNotBlank()) {
                        currentPackageName = pkg
                        currentAppName = app.ifBlank { pkg }
                        launchTargetApp(pkg)
                    }
                    return START_NOT_STICKY
                }

                val resultCode = intent.getIntExtra(EXTRA_RESULT_CODE, 0)
                val resultData: Intent? = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                    intent.getParcelableExtra(EXTRA_RESULT_DATA, Intent::class.java)
                } else {
                    @Suppress("DEPRECATION")
                    intent.getParcelableExtra(EXTRA_RESULT_DATA)
                }

                if (resultCode == 0 || resultData == null) {
                    Log.e(TAG, "Invalid MediaProjection credentials.")
                    stopSelf()
                    return START_NOT_STICKY
                }

                currentPackageName = intent.getStringExtra(EXTRA_PACKAGE_NAME).orEmpty()
                currentAppName = intent.getStringExtra(EXTRA_APP_NAME).orEmpty().ifBlank { currentPackageName.ifBlank { "Phone Screen" } }
                currentCaptureMode = intent.getStringExtra(EXTRA_CAPTURE_MODE) ?: "SINGLE_APP"
                maxLongSidePx = intent.getIntExtra(EXTRA_MAX_LONG_SIDE, 1080).coerceIn(640, 1920)
                targetFps = intent.getIntExtra(EXTRA_FPS, 60).coerceIn(15, 120)
                if (sendExecutor.isShutdown) {
                    sendExecutor = Executors.newSingleThreadExecutor()
                }

                val notification = buildNotification()
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)
                } else {
                    startForeground(NOTIFICATION_ID, notification)
                }

                startStreamingInternal(resultCode, resultData)
                return START_NOT_STICKY
            }
        }
        return START_NOT_STICKY
    }

    private fun startStreamingInternal(resultCode: Int, resultData: Intent) {
        try {
            val mpManager = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
            val projection = mpManager.getMediaProjection(resultCode, resultData)
            if (projection == null) {
                sendStreamStatus(this, "ERROR", currentPackageName, currentAppName, 0, 0, "Failed to obtain MediaProjection.")
                stopSelf()
                return
            }

            mediaProjection = projection
            isRunning = true

            captureThread = HandlerThread("DroppAppStreamThread").also { it.start() }
            captureHandler = Handler(captureThread!!.looper)
            projection.registerCallback(projectionCallback, captureHandler)

            displayManager?.registerDisplayListener(displayListener, captureHandler)

            computeStreamDimensions()
            startTcpServer()
            createVirtualDisplayAndReader()

            val targetPkg = currentPackageName
            if (targetPkg.isNotBlank()) {
                Handler(Looper.getMainLooper()).postDelayed({
                    if (isRunning) {
                        launchTargetApp(targetPkg)
                    }
                }, 150L)
            }

            sendStreamStatus(this, "STREAMING", currentPackageName, currentAppName, streamWidth, streamHeight)
            Log.i(TAG, "AppStreamService started: ${streamWidth}x${streamHeight} @ ${targetFps}fps for $currentPackageName")
        } catch (e: Exception) {
            Log.e(TAG, "Failed to start AppStreamService: ${e.message}", e)
            sendStreamStatus(this, "ERROR", currentPackageName, currentAppName, 0, 0, e.message)
            stopStreamingInternal()
        }
    }

    private fun computeStreamDimensions() {
        val wm = getSystemService(Context.WINDOW_SERVICE) as WindowManager
        val realW: Int
        val realH: Int
        val dpi: Int

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            val bounds = wm.currentWindowMetrics.bounds
            realW = bounds.width().coerceAtLeast(1)
            realH = bounds.height().coerceAtLeast(1)
            dpi = resources.configuration.densityDpi
        } else {
            val metrics = DisplayMetrics()
            @Suppress("DEPRECATION")
            wm.defaultDisplay.getRealMetrics(metrics)
            realW = metrics.widthPixels.coerceAtLeast(1)
            realH = metrics.heightPixels.coerceAtLeast(1)
            dpi = metrics.densityDpi
        }

        val scale = (maxLongSidePx.toFloat() / maxOf(realW, realH).toFloat()).coerceAtMost(1.0f)
        val w = ((realW * scale).toInt() / 2) * 2
        val h = ((realH * scale).toInt() / 2) * 2

        streamWidth = w.coerceAtLeast(240)
        streamHeight = h.coerceAtLeast(240)
        screenDensityDpi = ((dpi * scale).toInt()).coerceIn(120, 480)
    }

    private fun checkAndResizeForOrientation() {
        val prevW = streamWidth
        val prevH = streamHeight
        computeStreamDimensions()
        if (streamWidth != prevW || streamHeight != prevH) {
            Log.i(TAG, "Display orientation changed -> resizing VirtualDisplay to ${streamWidth}x${streamHeight}")
            try {
                val oldReader = imageReader
                val newReader = ImageReader.newInstance(streamWidth, streamHeight, PixelFormat.RGBA_8888, 3)
                newReader.setOnImageAvailableListener({ reader -> onImageAvailable(reader) }, captureHandler)
                imageReader = newReader
                virtualDisplay?.resize(streamWidth, streamHeight, screenDensityDpi)
                virtualDisplay?.surface = newReader.surface
                oldReader?.close()
                sendStreamStatus(this, "STREAMING", currentPackageName, currentAppName, streamWidth, streamHeight)
            } catch (e: Exception) {
                Log.w(TAG, "Resize error: ${e.message}")
            }
        }
    }

    private fun createVirtualDisplayAndReader() {
        imageReader?.close()
        val reader = ImageReader.newInstance(streamWidth, streamHeight, PixelFormat.RGBA_8888, 3)
        reader.setOnImageAvailableListener({ r -> onImageAvailable(r) }, captureHandler)
        imageReader = reader

        virtualDisplay = mediaProjection?.createVirtualDisplay(
            "DroppAppStream",
            streamWidth,
            streamHeight,
            screenDensityDpi,
            DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR,
            reader.surface,
            null,
            captureHandler
        )
    }

    private fun onImageAvailable(reader: ImageReader) {
        val image = try {
            reader.acquireLatestImage()
        } catch (_: Exception) {
            null
        } ?: return

        try {
            if (!isRunning || dataOut == null) {
                image.close()
                return
            }

            val nowNs = System.nanoTime()
            val minIntervalNs = 1_000_000_000L / targetFps
            if (nowNs - lastFrameSentNs < minIntervalNs) {
                image.close()
                return
            }

            if (!isEncodingFrame.compareAndSet(false, true)) {
                image.close()
                return
            }

            try {
                val plane = image.planes[0]
                val buffer = plane.buffer
                val pixelStride = plane.pixelStride
                val rowStride = plane.rowStride
                val w = image.width
                val h = image.height
                val rowPadding = rowStride - pixelStride * w
                val paddedW = w + rowPadding / pixelStride

                var bmp = reusableBitmap
                if (bmp == null || bmp.isRecycled || bmp.width != paddedW || bmp.height != h) {
                    bmp?.recycle()
                    bmp = Bitmap.createBitmap(paddedW, h, Bitmap.Config.ARGB_8888)
                    reusableBitmap = bmp
                }
                bmp.copyPixelsFromBuffer(buffer)

                reusableBaos.reset()
                if (rowPadding > 0) {
                    val cropped = Bitmap.createBitmap(bmp, 0, 0, w, h)
                    cropped.compress(Bitmap.CompressFormat.JPEG, 60, reusableBaos)
                    cropped.recycle()
                } else {
                    bmp.compress(Bitmap.CompressFormat.JPEG, 60, reusableBaos)
                }
                val jpegBytes = reusableBaos.toByteArray()
                lastFrameSentNs = nowNs

                pendingFrame.set(PendingFrame(w, h, jpegBytes))
                scheduleFrameSend()
            } catch (e: Exception) {
                Log.w(TAG, "Frame encode error: ${e.message}")
            } finally {
                isEncodingFrame.set(false)
            }
        } finally {
            try { image.close() } catch (_: Exception) {}
        }
    }

    private fun scheduleFrameSend() {
        if (!isSendScheduled.compareAndSet(false, true)) return
        if (sendExecutor.isShutdown) {
            isSendScheduled.set(false)
            return
        }
        sendExecutor.execute {
            try {
                while (isRunning) {
                    val frame = pendingFrame.getAndSet(null) ?: break
                    synchronized(socketLock) {
                        val out = dataOut
                        if (out != null) {
                            out.writeInt(MAGIC_APP1)
                            out.writeInt(frame.jpegBytes.size)
                            out.writeInt(frame.width)
                            out.writeInt(frame.height)
                            out.write(frame.jpegBytes)
                            out.flush()
                        }
                    }
                }
            } catch (e: Exception) {
                Log.w(TAG, "Frame write error (client likely disconnected): ${e.message}")
                closeClientOnly()
            } finally {
                isSendScheduled.set(false)
                if (isRunning && pendingFrame.get() != null) {
                    scheduleFrameSend()
                }
            }
        }
    }

    private fun startTcpServer() {
        if (serverSocket != null && !serverSocket!!.isClosed) return

        CoroutineScope(Dispatchers.IO).launch {
            try {
                val server = ServerSocket().apply {
                    reuseAddress = true
                    bind(InetSocketAddress(APP_STREAM_PORT))
                }
                serverSocket = server
                Log.i(TAG, "AppStream TCP Server listening on port $APP_STREAM_PORT...")

                while (isRunning && !server.isClosed) {
                    try {
                        val client = server.accept()
                        client.tcpNoDelay = true
                        client.sendBufferSize = 256 * 1024
                        Log.i(TAG, "Windows AppStream client connected: ${client.inetAddress.hostAddress}")

                        synchronized(socketLock) {
                            closeClientOnly()
                            activeClient = client
                            dataOut = DataOutputStream(client.getOutputStream())
                        }
                    } catch (e: Exception) {
                        if (isRunning) {
                            Log.w(TAG, "AppStream accept warning: ${e.message}")
                        }
                    }
                }
            } catch (e: Exception) {
                Log.e(TAG, "AppStream ServerSocket error: ${e.message}", e)
            }
        }
    }

    private fun launchTargetApp(packageName: String) {
        try {
            val launchIntent = packageManager.getLaunchIntentForPackage(packageName)?.apply {
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_RESET_TASK_IF_NEEDED)
            }
            if (launchIntent != null) {
                startActivity(launchIntent)
                Log.i(TAG, "Launched Android app '$packageName' for streaming.")
            } else {
                Log.w(TAG, "No launch intent found for package '$packageName'.")
            }
        } catch (e: Exception) {
            Log.e(TAG, "Failed to launch '$packageName': ${e.message}", e)
        }
    }

    private fun closeClientOnly() {
        synchronized(socketLock) {
            try { dataOut?.close() } catch (_: Exception) {}
            try { activeClient?.close() } catch (_: Exception) {}
            dataOut = null
            activeClient = null
        }
    }

    @Synchronized
    private fun stopStreamingInternal() {
        if (!isRunning && mediaProjection == null && serverSocket == null) {
            stopSelf()
            return
        }
        isRunning = false

        try { displayManager?.unregisterDisplayListener(displayListener) } catch (_: Exception) {}
        try { virtualDisplay?.release() } catch (_: Exception) {}
        virtualDisplay = null

        try { imageReader?.close() } catch (_: Exception) {}
        imageReader = null

        try { mediaProjection?.unregisterCallback(projectionCallback) } catch (_: Exception) {}
        try { mediaProjection?.stop() } catch (_: Exception) {}
        mediaProjection = null

        closeClientOnly()
        try { serverSocket?.close() } catch (_: Exception) {}
        serverSocket = null

        captureThread?.quitSafely()
        captureThread = null
        captureHandler = null

        pendingFrame.set(null)
        try { reusableBitmap?.recycle() } catch (_: Exception) {}
        reusableBitmap = null
        try { sendExecutor.shutdownNow() } catch (_: Exception) {}

        sendStreamStatus(this, "STOPPED", currentPackageName, currentAppName, 0, 0)
        currentPackageName = ""
        currentAppName = ""

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
            stopForeground(STOP_FOREGROUND_REMOVE)
        } else {
            @Suppress("DEPRECATION")
            stopForeground(true)
        }
        stopSelf()
        Log.i(TAG, "AppStreamService stopped cleanly.")
    }

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val channel = NotificationChannel(
                CHANNEL_ID,
                "Dropp App Streaming",
                NotificationManager.IMPORTANCE_LOW
            )
            (getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager).createNotificationChannel(channel)
        }
    }

    private fun buildNotification(): Notification {
        val stopIntent = Intent(this, AppStreamService::class.java).apply { action = ACTION_STOP }
        val stopPi = PendingIntent.getService(
            this,
            0,
            stopIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val openPi = PendingIntent.getActivity(
            this,
            1,
            Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("Dropp App Streaming")
            .setContentText("Streaming ${currentAppName.ifBlank { "Android App" }} to Windows PC")
            .setSmallIcon(android.R.drawable.ic_menu_share)
            .setOngoing(true)
            .setContentIntent(openPi)
            .addAction(android.R.drawable.ic_media_pause, "Stop", stopPi)
            .build()
    }

    override fun onDestroy() {
        stopStreamingInternal()
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null
}

