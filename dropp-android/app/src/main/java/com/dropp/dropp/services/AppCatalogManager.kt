package com.dropp.dropp.services

import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.drawable.BitmapDrawable
import android.graphics.drawable.Drawable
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
    private const val ICON_SIZE_PX = 48
    private const val BATCH_SIZE = 25

    private val iconCache = ConcurrentHashMap<String, String>()

    data class AppEntry(
        val packageName: String,
        val appName: String,
        val iconBase64: String
    )

    fun handleAppsListRequest(context: Context) {
        CoroutineScope(Dispatchers.IO).launch {
            try {
                val apps = queryLaunchableApps(context)
                Log.i(TAG, "Discovered ${apps.size} launchable Android apps; sending in batches of $BATCH_SIZE...")

                if (apps.isEmpty()) {
                    val emptyPayload = JSONObject().apply {
                        put("type", "APPS_LIST_RES")
                        put("Type", "APPS_LIST_RES")
                        put("batchIndex", 0)
                        put("totalBatches", 1)
                        put("totalCount", 0)
                        put("apps", JSONArray())
                    }
                    CommandTransferManager.sendCommand(context, emptyPayload.toString())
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
                        put("type", "APPS_LIST_RES")
                        put("Type", "APPS_LIST_RES")
                        put("batchIndex", index)
                        put("totalBatches", batches.size)
                        put("totalCount", apps.size)
                        put("apps", arr)
                    }
                    CommandTransferManager.sendCommand(context, payload.toString())
                }
                Log.i(TAG, "Finished sending ${apps.size} apps in ${batches.size} batch(es).")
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

