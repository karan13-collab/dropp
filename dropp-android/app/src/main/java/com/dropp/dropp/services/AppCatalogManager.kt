package com.dropp.dropp.services

import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.drawable.BitmapDrawable
import android.graphics.drawable.Drawable
import android.os.Build
import android.provider.Settings
import android.util.Base64
import android.util.Log
import com.dropp.dropp.core.networking.CommandTransferManager
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.util.concurrent.ConcurrentHashMap

object AppCatalogManager {
    private const val TAG = "AppCatalogManager"
    private const val ICON_SIZE_PX = 64
    private const val BATCH_SIZE = 20

    private val iconCache = ConcurrentHashMap<String, String>()

    @Volatile
    private var cachedApps: List<AppEntry>? = null

    data class AppEntry(
        val packageName: String,
        val appName: String,
        val iconBase64: String
    )

    fun invalidateCache() {
        cachedApps = null
    }

    /**
     * Legacy handler for APPS_LIST_REQ (used by MediaProjection AppStreamService).
     */
    fun handleAppsListRequest(context: Context) {
        sendCatalogBatched(
            context = context,
            responseType = "APPS_LIST_RES",
            requestId = "",
            forceRefresh = false
        )
    }

    /**
     * Mobile Desktop handler for GET_APPS_REQ with requestId & optional forceRefresh.
     */
    fun handleGetAppsRequest(context: Context, requestId: String, forceRefresh: Boolean = false) {
        sendCatalogBatched(
            context = context,
            responseType = "GET_APPS_RES",
            requestId = requestId,
            forceRefresh = forceRefresh
        )
    }

    /**
     * Returns Android SDK version, device model, screen dimensions, and freeform window support status.
     */
    fun handleDesktopStatusRequest(context: Context, requestId: String) {
        CoroutineScope(Dispatchers.IO).launch {
            try {
                val dm = context.resources.displayMetrics
                val freeformEnabled = try {
                    Settings.Global.getInt(context.contentResolver, "enable_freeform_support", 0) == 1
                } catch (_: Exception) {
                    false
                }
                val forceResizable = try {
                    Settings.Global.getInt(context.contentResolver, "force_resizable_activities", 0) == 1
                } catch (_: Exception) {
                    false
                }

                val manufacturer = Build.MANUFACTURER?.trim().orEmpty()
                val model = Build.MODEL?.trim().orEmpty()
                val fullModel = if (model.startsWith(manufacturer, ignoreCase = true)) {
                    model
                } else {
                    "$manufacturer $model".trim()
                }

                val payload = JSONObject().apply {
                    put("type", "DESKTOP_STATUS_RES")
                    put("Type", "DESKTOP_STATUS_RES")
                    if (requestId.isNotEmpty()) put("requestId", requestId)
                    put("sdkInt", Build.VERSION.SDK_INT)
                    put("androidRelease", Build.VERSION.RELEASE ?: "")
                    put("deviceModel", fullModel)
                    put("screenWidth", dm.widthPixels)
                    put("screenHeight", dm.heightPixels)
                    put("densityDpi", dm.densityDpi)
                    put("enableFreeformSupport", freeformEnabled)
                    put("forceResizableActivities", forceResizable)
                }

                CommandTransferManager.sendCommandSync(context, payload.toString())
                Log.i(TAG, "Sent DESKTOP_STATUS_RES (SDK=${Build.VERSION.SDK_INT}, model=$fullModel, freeform=$freeformEnabled)")
            } catch (e: Exception) {
                Log.e(TAG, "Failed to send DESKTOP_STATUS_RES: ${e.message}", e)
            }
        }
    }

    private fun sendCatalogBatched(
        context: Context,
        responseType: String,
        requestId: String,
        forceRefresh: Boolean
    ) {
        CoroutineScope(Dispatchers.IO).launch {
            try {
                val apps = if (!forceRefresh && cachedApps != null) {
                    cachedApps!!
                } else {
                    queryLaunchableApps(context).also { cachedApps = it }
                }

                Log.i(TAG, "Sending ${apps.size} launchable apps via $responseType in batches of $BATCH_SIZE (requestId=$requestId)...")

                if (apps.isEmpty()) {
                    val emptyPayload = JSONObject().apply {
                        put("type", responseType)
                        put("Type", responseType)
                        if (requestId.isNotEmpty()) put("requestId", requestId)
                        put("batchIndex", 0)
                        put("totalBatches", 1)
                        put("totalCount", 0)
                        put("apps", JSONArray())
                    }
                    CommandTransferManager.sendCommandSync(context, emptyPayload.toString())
                    return@launch
                }

                val batches = apps.chunked(BATCH_SIZE)
                batches.forEachIndexed { index, batch ->
                    val arr = JSONArray()
                    for (entry in batch) {
                        arr.put(JSONObject().apply {
                            put("packageName", entry.packageName)
                            put("appName", entry.appName)
                            put("iconBase64", entry.iconBase64)
                        })
                    }

                    val payload = JSONObject().apply {
                        put("type", responseType)
                        put("Type", responseType)
                        if (requestId.isNotEmpty()) put("requestId", requestId)
                        put("batchIndex", index)
                        put("totalBatches", batches.size)
                        put("totalCount", apps.size)
                        put("apps", arr)
                    }
                    CommandTransferManager.sendCommandSync(context, payload.toString())
                }
                Log.i(TAG, "Finished sending ${apps.size} apps in ${batches.size} batch(es) via $responseType.")
            } catch (e: Exception) {
                Log.e(TAG, "Failed to build/send app catalog: ${e.message}", e)
            }
        }
    }

    private fun queryLaunchableApps(context: Context): List<AppEntry> {
        val pm = context.packageManager
        val mainIntent = Intent(Intent.ACTION_MAIN, null).apply {
            addCategory(Intent.CATEGORY_LAUNCHER)
        }

        val resolveInfos = pm.queryIntentActivities(mainIntent, PackageManager.MATCH_ALL)
        val seen = HashSet<String>()
        val result = ArrayList<AppEntry>()

        for (ri in resolveInfos) {
            val actInfo = ri.activityInfo ?: continue
            val pkg = actInfo.packageName ?: continue
            if (pkg == context.packageName) continue
            if (!seen.add(pkg)) continue

            val label = try {
                ri.loadLabel(pm)?.toString()?.trim().orEmpty().ifBlank { pkg }
            } catch (_: Exception) {
                pkg
            }

            val iconB64 = iconCache.getOrPut(pkg) {
                try {
                    val drawable = ri.loadIcon(pm)
                    drawableToPngBase64(drawable)
                } catch (_: Exception) {
                    ""
                }
            }

            result.add(AppEntry(pkg, label, iconB64))
        }

        result.sortBy { it.appName.lowercase() }
        return result
    }

    private fun drawableToPngBase64(drawable: Drawable): String {
        val bitmap = if (drawable is BitmapDrawable && drawable.bitmap != null) {
            Bitmap.createScaledBitmap(drawable.bitmap, ICON_SIZE_PX, ICON_SIZE_PX, true)
        } else {
            Bitmap.createBitmap(ICON_SIZE_PX, ICON_SIZE_PX, Bitmap.Config.ARGB_8888).also { bmp ->
                val canvas = Canvas(bmp)
                drawable.setBounds(0, 0, canvas.width, canvas.height)
                drawable.draw(canvas)
            }
        }

        val baos = ByteArrayOutputStream()
        bitmap.compress(Bitmap.CompressFormat.PNG, 90, baos)
        return Base64.encodeToString(baos.toByteArray(), Base64.NO_WRAP)
    }
}
