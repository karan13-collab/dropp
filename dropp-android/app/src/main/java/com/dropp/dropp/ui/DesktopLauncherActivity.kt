package com.dropp.dropp.ui

import android.app.ActivityOptions
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.drawable.BitmapDrawable
import android.graphics.drawable.Drawable
import android.os.BatteryManager
import android.os.Build
import android.os.Bundle
import android.util.Log
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

class DesktopLauncherActivity : ComponentActivity() {
    companion object {
        private const val TAG = "DesktopLauncher"
    }

    data class DesktopApp(
        val packageName: String,
        val label: String,
        val icon: ImageBitmap?
    )

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val currentDisplayId = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            display?.displayId ?: 0
        } else {
            @Suppress("DEPRECATION")
            windowManager.defaultDisplay?.displayId ?: 0
        }
        Log.i(TAG, "DesktopLauncherActivity created on displayId=$currentDisplayId")

        setContent {
            MaterialTheme(colorScheme = darkColorScheme()) {
                MobileDesktopScreen(
                    displayId = currentDisplayId,
                    loadApps = { loadInstalledApps() },
                    getBatteryPercent = { readBatteryPercent() },
                    onLaunchApp = { pkg -> launchAppOnCurrentDisplay(pkg) }
                )
            }
        }
    }

    private fun readBatteryPercent(): Int {
        return try {
            val intent = registerReceiver(null, IntentFilter(Intent.ACTION_BATTERY_CHANGED))
            val level = intent?.getIntExtra(BatteryManager.EXTRA_LEVEL, -1) ?: -1
            val scale = intent?.getIntExtra(BatteryManager.EXTRA_SCALE, 100) ?: 100
            if (level >= 0 && scale > 0) (level * 100) / scale else 100
        } catch (_: Exception) {
            100
        }
    }

    private fun loadInstalledApps(): List<DesktopApp> {
        val pm = packageManager
        val mainIntent = Intent(Intent.ACTION_MAIN, null).apply {
            addCategory(Intent.CATEGORY_LAUNCHER)
        }
        val resolveInfos = pm.queryIntentActivities(mainIntent, PackageManager.MATCH_ALL)
        val seen = HashSet<String>()
        val list = ArrayList<DesktopApp>()

        for (ri in resolveInfos) {
            val pkg = ri.activityInfo?.packageName ?: continue
            if (pkg == packageName) continue
            if (!seen.add(pkg)) continue

            val label = try {
                ri.loadLabel(pm)?.toString()?.trim().orEmpty().ifBlank { pkg }
            } catch (_: Exception) {
                pkg
            }

            val iconBmp = try {
                drawableToImageBitmap(ri.loadIcon(pm), 96)
            } catch (_: Exception) {
                null
            }

            list.add(DesktopApp(pkg, label, iconBmp))
        }

        list.sortBy { it.label.lowercase() }
        return list
    }

    private fun drawableToImageBitmap(drawable: Drawable, sizePx: Int): ImageBitmap {
        val bitmap = if (drawable is BitmapDrawable && drawable.bitmap != null) {
            Bitmap.createScaledBitmap(drawable.bitmap, sizePx, sizePx, true)
        } else {
            Bitmap.createBitmap(sizePx, sizePx, Bitmap.Config.ARGB_8888).also { bmp ->
                val canvas = Canvas(bmp)
                drawable.setBounds(0, 0, canvas.width, canvas.height)
                drawable.draw(canvas)
            }
        }
        return bitmap.asImageBitmap()
    }

    private fun launchAppOnCurrentDisplay(pkg: String) {
        try {
            val launchIntent = packageManager.getLaunchIntentForPackage(pkg)
            if (launchIntent == null) {
                Log.w(TAG, "No launch intent for package: $pkg")
                return
            }
            launchIntent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_RESET_TASK_IF_NEEDED)

            val currentDisplayId = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                display?.displayId ?: 0
            } else {
                @Suppress("DEPRECATION")
                windowManager.defaultDisplay?.displayId ?: 0
            }

            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && currentDisplayId != 0) {
                val options = ActivityOptions.makeBasic()
                options.setLaunchDisplayId(currentDisplayId)
                startActivity(launchIntent, options.toBundle())
                Log.i(TAG, "Launched $pkg on virtual displayId=$currentDisplayId")
            } else {
                startActivity(launchIntent)
                Log.i(TAG, "Launched $pkg on default display")
            }
        } catch (e: Exception) {
            Log.e(TAG, "Failed to launch $pkg on virtual display: ${e.message}", e)
        }
    }
}

@Composable
private fun MobileDesktopScreen(
    displayId: Int,
    loadApps: () -> List<DesktopLauncherActivity.DesktopApp>,
    getBatteryPercent: () -> Int,
    onLaunchApp: (String) -> Unit
) {
    var allApps by remember { mutableStateOf<List<DesktopLauncherActivity.DesktopApp>>(emptyList()) }
    var recentApps by remember { mutableStateOf<List<DesktopLauncherActivity.DesktopApp>>(emptyList()) }
    var searchQuery by remember { mutableStateOf("") }
    var isLoading by remember { mutableStateOf(true) }
    var refreshTrigger by remember { mutableIntStateOf(0) }
    var clockText by remember { mutableStateOf("") }
    var batteryPct by remember { mutableIntStateOf(100) }

    LaunchedEffect(refreshTrigger) {
        isLoading = true
        allApps = withContext(Dispatchers.IO) { loadApps() }
        isLoading = false
    }

    LaunchedEffect(Unit) {
        val sdf = SimpleDateFormat("EEE, MMM d • HH:mm", Locale.getDefault())
        while (true) {
            clockText = sdf.format(Date())
            batteryPct = getBatteryPercent()
            delay(15_000)
        }
    }

    val filteredApps = remember(allApps, searchQuery) {
        val q = searchQuery.trim()
        if (q.isEmpty()) allApps
        else allApps.filter {
            it.label.contains(q, ignoreCase = true) || it.packageName.contains(q, ignoreCase = true)
        }
    }

    val launchAndRecord: (DesktopLauncherActivity.DesktopApp) -> Unit = { app ->
        recentApps = (listOf(app) + recentApps.filterNot { it.packageName == app.packageName }).take(8)
        onLaunchApp(app.packageName)
    }

    val desktopGradient = Brush.linearGradient(
        colors = listOf(
            Color(0xFF070B16),
            Color(0xFF0E172A),
            Color(0xFF13203B),
            Color(0xFF0B1325)
        )
    )

    Column(
        modifier = Modifier
            .fillMaxSize()
            .background(desktopGradient)
            .statusBarsPadding()
            .navigationBarsPadding()
    ) {
        // Top Desktop Bar
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .background(Color(0xCC0B1120))
                .padding(horizontal = 24.dp, vertical = 14.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.SpaceBetween
        ) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                Box(
                    modifier = Modifier
                        .size(34.dp)
                        .clip(RoundedCornerShape(10.dp))
                        .background(Color(0xFF3B82F6)),
                    contentAlignment = Alignment.Center
                ) {
                    Text("D", color = Color.White, fontWeight = FontWeight.Bold, fontSize = 18.sp)
                }
                Column {
                    Text(
                        text = "Dropp Mobile Desktop",
                        color = Color.White,
                        fontWeight = FontWeight.Bold,
                        fontSize = 16.sp
                    )
                    Text(
                        text = "Virtual Display #$displayId • ${allApps.size} Apps",
                        color = Color(0xFF94A3B8),
                        fontSize = 11.sp
                    )
                }
            }

            OutlinedTextField(
                value = searchQuery,
                onValueChange = { searchQuery = it },
                placeholder = { Text("Search Android apps...", color = Color(0xFF94A3B8), fontSize = 13.sp) },
                singleLine = true,
                shape = RoundedCornerShape(12.dp),
                colors = OutlinedTextFieldDefaults.colors(
                    focusedBorderColor = Color(0xFF3B82F6),
                    unfocusedBorderColor = Color(0xFF334155),
                    focusedTextColor = Color.White,
                    unfocusedTextColor = Color.White,
                    focusedContainerColor = Color(0x881E293B),
                    unfocusedContainerColor = Color(0x661E293B)
                ),
                modifier = Modifier
                    .widthIn(min = 240.dp, max = 380.dp)
                    .height(50.dp)
            )

            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(14.dp)) {
                Text(
                    text = "🔋 $batteryPct%",
                    color = Color(0xFFE2E8F0),
                    fontSize = 12.sp,
                    fontWeight = FontWeight.Medium
                )
                Text(
                    text = clockText,
                    color = Color(0xFFE2E8F0),
                    fontSize = 13.sp,
                    fontWeight = FontWeight.SemiBold
                )
                FilledTonalButton(
                    onClick = { refreshTrigger++ },
                    contentPadding = PaddingValues(horizontal = 14.dp, vertical = 6.dp),
                    shape = RoundedCornerShape(8.dp)
                ) {
                    Text("Refresh", fontSize = 12.sp)
                }
            }
        }

        // Main App Grid Area
        Box(
            modifier = Modifier
                .weight(1f)
                .fillMaxWidth()
                .padding(horizontal = 28.dp, vertical = 20.dp)
        ) {
            if (isLoading) {
                Column(
                    modifier = Modifier.align(Alignment.Center),
                    horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.spacedBy(12.dp)
                ) {
                    CircularProgressIndicator(color = Color(0xFF3B82F6))
                    Text("Loading Android workspace apps...", color = Color(0xFFCBD5E1), fontSize = 14.sp)
                }
            } else {
                LazyVerticalGrid(
                    columns = GridCells.Adaptive(minSize = 112.dp),
                    verticalArrangement = Arrangement.spacedBy(16.dp),
                    horizontalArrangement = Arrangement.spacedBy(16.dp),
                    modifier = Modifier.fillMaxSize()
                ) {
                    items(filteredApps, key = { it.packageName }) { app ->
                        DesktopAppTile(app = app, onClick = { launchAndRecord(app) })
                    }
                }
            }
        }

        // Bottom DeX-style Taskbar
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .background(Color(0xDD090F1E))
                .border(width = 1.dp, color = Color(0x33475569))
                .padding(horizontal = 24.dp, vertical = 10.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.SpaceBetween
        ) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                Box(
                    modifier = Modifier
                        .clip(RoundedCornerShape(10.dp))
                        .background(Color(0xFF1E293B))
                        .clickable { searchQuery = "" }
                        .padding(horizontal = 14.dp, vertical = 8.dp)
                ) {
                    Text("All Apps", color = Color.White, fontSize = 12.sp, fontWeight = FontWeight.SemiBold)
                }

                if (recentApps.isNotEmpty()) {
                    Text("Recent:", color = Color(0xFF94A3B8), fontSize = 12.sp)
                    LazyRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        items(recentApps, key = { "recent_${it.packageName}" }) { app ->
                            Row(
                                modifier = Modifier
                                    .clip(RoundedCornerShape(10.dp))
                                    .background(Color(0xAA1E293B))
                                    .clickable { launchAndRecord(app) }
                                    .padding(horizontal = 10.dp, vertical = 6.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(6.dp)
                            ) {
                                app.icon?.let { bmp ->
                                    Image(
                                        bitmap = bmp,
                                        contentDescription = app.label,
                                        modifier = Modifier.size(20.dp).clip(RoundedCornerShape(5.dp))
                                    )
                                }
                                Text(
                                    text = app.label,
                                    color = Color(0xFFE2E8F0),
                                    fontSize = 12.sp,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                            }
                        }
                    }
                } else {
                    Text(
                        text = "Tip: Click any app to open it on this desktop • Right-click or Alt+H to navigate",
                        color = Color(0xFF94A3B8),
                        fontSize = 12.sp
                    )
                }
            }

            Box(
                modifier = Modifier
                    .clip(CircleShape)
                    .background(Color(0x3310B981))
                    .padding(horizontal = 12.dp, vertical = 5.dp)
            ) {
                Text("Independent Workspace Active", color = Color(0xFF34D399), fontSize = 11.sp, fontWeight = FontWeight.SemiBold)
            }
        }
    }
}

@Composable
private fun DesktopAppTile(
    app: DesktopLauncherActivity.DesktopApp,
    onClick: () -> Unit
) {
    Column(
        modifier = Modifier
            .clip(RoundedCornerShape(14.dp))
            .background(Color(0x551E293B))
            .border(1.dp, Color(0x3364748B), RoundedCornerShape(14.dp))
            .clickable(onClick = onClick)
            .padding(vertical = 12.dp, horizontal = 8.dp),
        horizontalAlignment = Alignment.CenterHorizontally,
        verticalArrangement = Arrangement.spacedBy(8.dp)
    ) {
        Box(
            modifier = Modifier
                .size(54.dp)
                .clip(RoundedCornerShape(14.dp))
                .background(Color(0x44334155)),
            contentAlignment = Alignment.Center
        ) {
            if (app.icon != null) {
                Image(
                    bitmap = app.icon,
                    contentDescription = app.label,
                    modifier = Modifier.size(46.dp).clip(RoundedCornerShape(11.dp))
                )
            } else {
                Text(
                    text = app.label.take(1).uppercase(),
                    color = Color.White,
                    fontSize = 20.sp,
                    fontWeight = FontWeight.Bold
                )
            }
        }
        Text(
            text = app.label,
            color = Color(0xFFF1F5F9),
            fontSize = 12.sp,
            fontWeight = FontWeight.Medium,
            textAlign = TextAlign.Center,
            maxLines = 2,
            overflow = TextOverflow.Ellipsis,
            lineHeight = 15.sp
        )
    }
}
