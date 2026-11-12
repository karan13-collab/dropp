package com.dropp.dropp.ui

import android.app.Activity
import android.content.Context
import android.content.Intent
import android.media.projection.MediaProjectionConfig
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.result.contract.ActivityResultContracts
import com.dropp.dropp.services.AppStreamService

class AppStreamPermissionActivity : ComponentActivity() {

    private var pendingPackageName: String = ""
    private var pendingAppName: String = ""
    private var pendingCaptureMode: String = "SINGLE_APP"
    private var pendingMaxLongSide: Int = 1080
    private var pendingFps: Int = 60
    private var hasDispatchedResult: Boolean = false

    private val projectionLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { result ->
        if (hasDispatchedResult) {
            finish()
            return@registerForActivityResult
        }
        hasDispatchedResult = true
        if (result.resultCode == Activity.RESULT_OK && result.data != null) {
            AppStreamService.startWithProjection(
                this,
                result.resultCode,
                result.data!!,
                pendingPackageName,
                pendingAppName,
                pendingCaptureMode,
                pendingMaxLongSide,
                pendingFps
            )
        } else {
            AppStreamService.sendStreamStatus(
                this,
                state = "PERMISSION_DENIED",
                packageName = pendingPackageName,
                appName = pendingAppName,
                width = 0,
                height = 0,
                error = "Screen capture permission was declined on phone."
            )
        }
        finish()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        AppStreamService.cancelPermissionPromptNotification(this)
        extractExtras(intent)
        requestProjection()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        extractExtras(intent)
    }

    private fun extractExtras(intent: Intent?) {
        pendingPackageName = intent?.getStringExtra(AppStreamService.EXTRA_PACKAGE_NAME).orEmpty()
        pendingAppName = intent?.getStringExtra(AppStreamService.EXTRA_APP_NAME).orEmpty()
        pendingCaptureMode = intent?.getStringExtra(AppStreamService.EXTRA_CAPTURE_MODE) ?: "SINGLE_APP"
        pendingMaxLongSide = intent?.getIntExtra(AppStreamService.EXTRA_MAX_LONG_SIDE, 1080) ?: 1080
        pendingFps = intent?.getIntExtra(AppStreamService.EXTRA_FPS, 60) ?: 60
    }

    private fun requestProjection() {
        val mpm = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        val captureIntent = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            val config = if (pendingCaptureMode.equals("FULL_SCREEN", ignoreCase = true)) {
                MediaProjectionConfig.createConfigForDefaultDisplay()
            } else {
                MediaProjectionConfig.createConfigForUserChoice()
            }
            mpm.createScreenCaptureIntent(config)
        } else {
            mpm.createScreenCaptureIntent()
        }
        projectionLauncher.launch(captureIntent)
    }
}

