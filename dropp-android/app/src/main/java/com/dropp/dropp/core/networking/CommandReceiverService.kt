package com.dropp.dropp.core.networking

import android.content.Context
import android.net.Uri
import android.util.Log
import com.dropp.dropp.core.security.EncryptionHelper
import com.dropp.dropp.core.security.SecurityManager
import com.dropp.dropp.services.DroppBackgroundService
import com.dropp.dropp.services.FileTransferManager
import com.dropp.dropp.services.NotificationSyncService
import com.dropp.dropp.services.SearchManager
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import org.json.JSONObject
import java.io.BufferedReader
import java.io.InputStreamReader
import java.net.ServerSocket
import java.nio.charset.StandardCharsets

object CommandReceiverService {
    private const val COMMAND_PORT = 8767
    @Volatile
    private var isListening = false
    private var serverSocket: ServerSocket? = null

    fun startListening(context: Context) {
        if (isListening) return
        isListening = true

        CoroutineScope(Dispatchers.IO).launch {
            try {
                val ss = ServerSocket(COMMAND_PORT).apply {
                    reuseAddress = true
                }
                serverSocket = ss
                Log.d("dropp", "Android Command Receiver listening on port $COMMAND_PORT...")

                while (isListening && !ss.isClosed) {
                    try {
                        val socket = ss.accept()

                        // Auto-learn Windows PC IP from incoming connection
                        val remoteIp = socket.inetAddress?.hostAddress
                        if (!remoteIp.isNullOrBlank()) {
                            val cleanIp = if (remoteIp.startsWith("/")) remoteIp.substring(1) else remoteIp
                            CommandTransferManager.targetWindowsIp = cleanIp
                            DroppBackgroundService.fileTransferManager?.setTargetIp(cleanIp)
                            DroppBackgroundService.clipboardManager?.setTargetIp(cleanIp)
                            context.getSharedPreferences("dropp_prefs", Context.MODE_PRIVATE)
                                .edit().putString("last_windows_ip", cleanIp).apply()
                        }

                        // Handle incoming command asynchronously so accept() loop is never blocked
                        CoroutineScope(Dispatchers.IO).launch {
                            try {
                                socket.use { s ->
                                    s.soTimeout = 10000
                                    val reader = BufferedReader(InputStreamReader(s.getInputStream(), StandardCharsets.UTF_8))
                                    val encryptedLine = reader.readLine()
                                    if (!encryptedLine.isNullOrBlank()) {
                                        val masterKey = SecurityManager.getKey(context)
                                        if (masterKey.isNotEmpty()) {
                                            val jsonString = EncryptionHelper.decrypt(encryptedLine, masterKey)
                                            Log.d("dropp", "Decrypted command from Windows: $jsonString")
                                            processCommand(context, jsonString)
                                        } else {
                                            Log.e("dropp", "Cannot decrypt command: MasterKey is empty!")
                                        }
                                    }
                                }
                            } catch (e: Exception) {
                                Log.e("dropp", "Error reading command payload: ${e.message}", e)
                            }
                        }
                    } catch (e: Exception) {
                        if (isListening) {
                            Log.e("dropp", "Error accepting client on port $COMMAND_PORT: ${e.message}")
                        }
                    }
                }
            } catch (e: Exception) {
                Log.e("dropp", "Command Receiver ServerSocket fatal error: ${e.message}", e)
            } finally {
                isListening = false
                try { serverSocket?.close() } catch (_: Exception) {}
            }
        }
    }

    fun stopListening() {
        isListening = false
        try {
            serverSocket?.close()
        } catch (_: Exception) {}
    }

    @Volatile
    private var lastReplyFingerprint: String = ""
    @Volatile
    private var lastReplyTime: Long = 0L

    private fun processCommand(context: Context, jsonString: String) {
        try {
            val json = JSONObject(jsonString)
            val type = (json.optString("type").ifEmpty { json.optString("Type") }).uppercase()

            when (type) {
                "NOTIFICATION_REPLY", "REPLY" -> {
                    val rawKey = json.optString("notificationKey").ifEmpty { json.optString("NotificationKey") }
                    val notificationKey = if (rawKey.contains("%")) {
                        try { java.net.URLDecoder.decode(rawKey, "UTF-8") } catch (_: Exception) { rawKey }
                    } else rawKey
                    val actionIndex = if (json.has("actionIndex")) json.optInt("actionIndex") else json.optInt("ActionIndex", 0)
                    val resultKey = json.optString("resultKey").ifEmpty { json.optString("ResultKey") }
                    val replyText = json.optString("replyText").ifEmpty { json.optString("ReplyText") }.ifEmpty { json.optString("Text") }

                    val fingerprint = "$notificationKey:$replyText"
                    val now = System.currentTimeMillis()
                    if (now - lastReplyTime < 4000 && lastReplyFingerprint == fingerprint) {
                        Log.w("dropp", "Duplicate NOTIFICATION_REPLY received within 4s, skipping: $fingerprint")
                        return
                    }
                    lastReplyTime = now
                    lastReplyFingerprint = fingerprint

                    if (notificationKey.isNotEmpty()) {
                        NotificationSyncService.executeReply(context, notificationKey, actionIndex, resultKey, replyText)
                    } else {
                        val actionId = json.optString("ActionId").ifEmpty { json.optString("actionId") }
                        if (actionId.isNotEmpty()) {
                            NotificationSyncService.executeReplyLegacy(context, actionId, replyText)
                        } else {
                            Log.w("dropp", "NOTIFICATION_REPLY received with no notificationKey or actionId")
                        }
                    }
                }

                "NOTIFICATION_ACTION", "ACTION" -> {
                    val rawKey = json.optString("notificationKey").ifEmpty { json.optString("NotificationKey") }
                    val notificationKey = if (rawKey.contains("%")) {
                        try { java.net.URLDecoder.decode(rawKey, "UTF-8") } catch (_: Exception) { rawKey }
                    } else rawKey
                    val actionIndex = if (json.has("actionIndex")) json.optInt("actionIndex") else json.optInt("ActionIndex", 0)

                    if (notificationKey.isNotEmpty()) {
                        NotificationSyncService.executeAction(context, notificationKey, actionIndex)
                    } else {
                        Log.w("dropp", "NOTIFICATION_ACTION received with no notificationKey")
                    }
                }

                "NOTIFICATION_DISMISS", "DISMISS" -> {
                    val rawKey = json.optString("notificationKey").ifEmpty { json.optString("NotificationKey") }
                    val notificationKey = if (rawKey.contains("%")) {
                        try { java.net.URLDecoder.decode(rawKey, "UTF-8") } catch (_: Exception) { rawKey }
                    } else rawKey
                    if (notificationKey.isNotEmpty()) {
                        NotificationSyncService.dismissNotification(notificationKey)
                    }
                }

                "CALL_COMMAND" -> {
                    val action = (json.optString("action").ifEmpty { json.optString("Action") }).uppercase()
                    Log.i("dropp", "Received CALL_COMMAND: action=$action")
                    when (action) {
                        "CALL_ANSWER", "ANSWER" -> {
                            com.dropp.dropp.services.CallPassthroughManager.answerCall(context)
                        }
                        "CALL_REJECT", "REJECT", "CALL_END", "END" -> {
                            com.dropp.dropp.services.CallPassthroughManager.rejectOrEndCall(context)
                        }
                        "CALL_AUDIO_START", "AUDIO_START" -> {
                            com.dropp.dropp.services.CallPassthroughManager.startAudioBridge(context)
                        }
                        "CALL_AUDIO_STOP", "AUDIO_STOP" -> {
                            com.dropp.dropp.services.CallPassthroughManager.stopAudioBridge()
                        }
                        "CALL_MIC_MUTE", "MIC_MUTE" -> {
                            val audioManager = context.getSystemService(Context.AUDIO_SERVICE) as android.media.AudioManager
                            audioManager.isMicrophoneMute = true
                            Log.i("dropp", "Microphone muted via CALL_MIC_MUTE command")
                        }
                        "CALL_MIC_UNMUTE", "MIC_UNMUTE" -> {
                            val audioManager = context.getSystemService(Context.AUDIO_SERVICE) as android.media.AudioManager
                            audioManager.isMicrophoneMute = false
                            Log.i("dropp", "Microphone unmuted via CALL_MIC_UNMUTE command")
                        }
                        "CALL_VOIP_BRIDGE_TEST_START" -> {
                            Log.i("dropp", "Starting live hardware self-test of DroppVoipConnectionService -> Windows HFP...")
                            com.dropp.dropp.services.CallAudioBridgeService.shouldRouteToPc = true
                            com.dropp.dropp.services.CallAudioBridgeService.connectHfp(context)
                            com.dropp.dropp.services.DroppVoipConnectionService.activateVoipBridgeForPc(
                                context,
                                "Dropp VoIP Self-Test",
                                "+10000000000"
                            )
                        }
                        "CALL_VOIP_BRIDGE_TEST_STOP" -> {
                            Log.i("dropp", "Stopping live hardware self-test of DroppVoipConnectionService.")
                            com.dropp.dropp.services.CallAudioBridgeService.stopAudioBridge()
                        }
                        else -> {
                            Log.w("dropp", "Unknown CALL_COMMAND action: $action")
                        }
                    }
                }

                "AUDIO_ROUTING_STATUS" -> {
                    val enabled = if (json.has("enabled")) json.optBoolean("enabled") else json.optBoolean("Enabled", false)
                    Log.i("dropp", "Received AUDIO_ROUTING_STATUS from Windows: enabled=$enabled")
                    com.dropp.dropp.services.AudioRoutingManager.setRoutingState(enabled)
                    if (enabled) {
                        com.dropp.dropp.services.AudioRoutingManager.connectA2dp(context)
                    }
                }

                "HFP_STATUS" -> {
                    val connected = if (json.has("connected")) json.optBoolean("connected") else json.optBoolean("Connected", false)
                    Log.i("dropp", "Received HFP_STATUS from Windows: connected=$connected")
                    if (connected && com.dropp.dropp.services.CallAudioBridgeService.shouldRouteToPc) {
                        com.dropp.dropp.services.CallAudioBridgeService.startAudioBridge(context)
                    }
                }

                "SEARCH_REQ" -> {
                    SearchManager.handleSearchRequest(context, json)
                }

                "SEARCH_RES" -> {
                    SearchManager.handleSearchResponse(json)
                }

                "BROWSE_REQ" -> {
                    com.dropp.dropp.services.FileBrowserManager.handleBrowseRequest(context, json)
                }

                "BROWSE_RES" -> {
                    com.dropp.dropp.services.FileBrowserManager.handleBrowseResponse(json)
                }

                "GALLERY_REQ" -> {
                    com.dropp.dropp.services.GalleryManager.handleGalleryRequest(context, json)
                }

                "GALLERY_ALBUMS_REQ" -> {
                    com.dropp.dropp.services.GalleryManager.handleAlbumsRequest(context, json)
                }

                "CAMERA_INFO_REQ" -> {
                    com.dropp.dropp.services.CameraStreamManager.handleCameraInfoRequest(context, json)
                }

                "CAMERA_START_REQ" -> {
                    com.dropp.dropp.services.CameraStreamManager.handleCameraStartRequest(context, json)
                }

                "CAMERA_STOP_REQ" -> {
                    com.dropp.dropp.services.CameraStreamManager.handleCameraStopRequest(context, json)
                }

                "CAMERA_CONTROL_REQ" -> {
                    com.dropp.dropp.services.CameraStreamManager.handleCameraControlRequest(context, json)
                }

                "APPS_LIST_REQ" -> {
                    com.dropp.dropp.services.AppCatalogManager.handleAppsListRequest(context)
                }

                "GET_APPS_REQ" -> {
                    val requestId = json.optString("requestId").ifEmpty { json.optString("RequestId") }
                    val forceRefresh = json.optBoolean("forceRefresh", false)
                    com.dropp.dropp.services.AppCatalogManager.handleGetAppsRequest(context, requestId, forceRefresh)
                }

                "DESKTOP_STATUS_REQ" -> {
                    val requestId = json.optString("requestId").ifEmpty { json.optString("RequestId") }
                    com.dropp.dropp.services.AppCatalogManager.handleDesktopStatusRequest(context, requestId)
                }

                "GET_NOTIFICATIONS_REQ" -> {
                    NotificationSyncService.sendActiveNotificationsList(context)
                }

                "DEVICE_AUDIO_CMD" -> {
                    handleDeviceAudioCommand(context, json)
                }

                "APP_STREAM_START_REQ" -> {
                    val pkg = json.optString("packageName").ifEmpty { json.optString("PackageName") }
                    val appName = json.optString("appName").ifEmpty { json.optString("AppName") }
                    val captureMode = json.optString("captureMode").ifEmpty { json.optString("CaptureMode", "FULL_SCREEN") }
                    val maxLongSide = json.optInt("maxLongSide", 1080)
                    val fps = json.optInt("fps", 60)
                    Log.i("dropp", "Received APP_STREAM_START_REQ: pkg=$pkg, appName=$appName, mode=$captureMode, fps=$fps")
                    com.dropp.dropp.services.AppStreamService.handleStartRequest(context, pkg, appName, captureMode, maxLongSide, fps)
                }

                "APP_STREAM_STOP_REQ" -> {
                    Log.i("dropp", "Received APP_STREAM_STOP_REQ")
                    com.dropp.dropp.services.AppStreamService.stop(context)
                }

                "APP_ACCESSIBILITY_OPEN_REQ" -> {
                    com.dropp.dropp.services.DroppAccessibilityService.openAccessibilitySettings(context)
                }

                "APP_INPUT_EVENT" -> {
                    val svc = com.dropp.dropp.services.DroppAccessibilityService.instance
                    if (svc != null) {
                        val action = (json.optString("action").ifEmpty { json.optString("Action") }).uppercase()
                        when (action) {
                            "TAP" -> {
                                val x = json.optDouble("x", 0.5).toFloat()
                                val y = json.optDouble("y", 0.5).toFloat()
                                svc.dispatchTap(x, y)
                            }
                            "SWIPE" -> {
                                val x1 = json.optDouble("x1", 0.5).toFloat()
                                val y1 = json.optDouble("y1", 0.5).toFloat()
                                val x2 = json.optDouble("x2", 0.5).toFloat()
                                val y2 = json.optDouble("y2", 0.5).toFloat()
                                val dur = json.optLong("durationMs", 240L)
                                svc.dispatchSwipe(x1, y1, x2, y2, dur)
                            }
                            "NAV" -> {
                                val nav = json.optString("navAction").ifEmpty { json.optString("NavAction") }
                                svc.performNavAction(nav)
                            }
                        }
                    } else {
                        Log.d("dropp", "APP_INPUT_EVENT ignored: DroppAccessibilityService is not enabled.")
                    }
                }

                "STREAM_REQ" -> {
                    val fileId = json.optString("id").ifEmpty { json.optString("Id") }
                    val isPreview = if (json.has("isPreview")) json.optBoolean("isPreview") else json.optBoolean("IsPreview", false)
                    Log.i("dropp", "Received STREAM_REQ for id=$fileId, isPreview=$isPreview")
                    if (fileId.isNotEmpty()) {
                        val uri = Uri.parse(fileId)
                        val ftm = DroppBackgroundService.fileTransferManager ?: FileTransferManager(context)
                        ftm.sendFile(uri, isPreview)
                    }
                }

                "DISCOVERY_PING" -> {
                    val pong = JSONObject().apply {
                        put("type", "DISCOVERY_PONG")
                        put("Type", "DISCOVERY_PONG")
                    }
                    CommandTransferManager.sendCommand(context, pong.toString())
                }

                "DISCOVERY_PONG" -> {
                    Log.i("dropp", "Received DISCOVERY_PONG from Windows. Active link confirmed.")
                }

                else -> {
                    Log.w("dropp", "Unknown command type received: $type")
                }
            }
        } catch (e: Exception) {
            Log.e("dropp", "Error processing command JSON: ${e.message}", e)
        }
    }

    private fun handleDeviceAudioCommand(context: Context, json: JSONObject) {
        try {
            val audioManager = context.getSystemService(Context.AUDIO_SERVICE) as android.media.AudioManager
            val action = (json.optString("action").ifEmpty { json.optString("Action") }).uppercase()

            when (action) {
                "VOL_UP" -> {
                    try {
                        audioManager.adjustStreamVolume(
                            android.media.AudioManager.STREAM_MUSIC,
                            android.media.AudioManager.ADJUST_RAISE,
                            android.media.AudioManager.FLAG_SHOW_UI
                        )
                    } catch (e: Exception) {
                        Log.w("dropp", "VOL_UP adjustStreamVolume notice: ${e.message}")
                    }
                }
                "VOL_DOWN" -> {
                    try {
                        audioManager.adjustStreamVolume(
                            android.media.AudioManager.STREAM_MUSIC,
                            android.media.AudioManager.ADJUST_LOWER,
                            android.media.AudioManager.FLAG_SHOW_UI
                        )
                    } catch (e: Exception) {
                        Log.w("dropp", "VOL_DOWN adjustStreamVolume notice: ${e.message}")
                    }
                }
                "SET_RINGER" -> {
                    val modeStr = (json.optString("mode").ifEmpty { json.optString("Mode") }).uppercase()
                    val nm = context.getSystemService(Context.NOTIFICATION_SERVICE) as? android.app.NotificationManager
                    val canSilence = nm?.isNotificationPolicyAccessGranted == true
                    val targetMode = when (modeStr) {
                        "SILENT" -> if (canSilence) android.media.AudioManager.RINGER_MODE_SILENT else android.media.AudioManager.RINGER_MODE_VIBRATE
                        "VIBRATE" -> android.media.AudioManager.RINGER_MODE_VIBRATE
                        else -> android.media.AudioManager.RINGER_MODE_NORMAL
                    }
                    try {
                        audioManager.ringerMode = targetMode
                    } catch (e: Exception) {
                        Log.w("dropp", "SET_RINGER ($modeStr) notice: ${e.message}")
                    }
                }
            }

            val curVol = audioManager.getStreamVolume(android.media.AudioManager.STREAM_MUSIC)
            val maxVol = audioManager.getStreamMaxVolume(android.media.AudioManager.STREAM_MUSIC)
            val ringerModeStr = when (audioManager.ringerMode) {
                android.media.AudioManager.RINGER_MODE_SILENT -> "SILENT"
                android.media.AudioManager.RINGER_MODE_VIBRATE -> "VIBRATE"
                else -> "NORMAL"
            }

            val res = JSONObject().apply {
                put("type", "DEVICE_AUDIO_STATUS")
                put("Type", "DEVICE_AUDIO_STATUS")
                put("volume", curVol)
                put("maxVolume", maxVol)
                put("ringerMode", ringerModeStr)
            }
            CommandTransferManager.sendCommand(context, res.toString())
        } catch (e: Exception) {
            Log.e("dropp", "handleDeviceAudioCommand error: ${e.message}", e)
        }
    }
}
