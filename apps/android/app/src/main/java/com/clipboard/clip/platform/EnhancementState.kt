package com.clipboard.clip.platform

import android.content.Context
import android.content.pm.PackageManager
import rikka.shizuku.Shizuku

enum class EnhancementPhase { Off, NotInstalled, NotRunning, PermissionRequired, NotificationRequired, Connecting, Listening, Paused, Degraded, Unsupported }
data class EnhancementState(val wanted: Boolean = false, val phase: EnhancementPhase = EnhancementPhase.Off, val problem: String? = null) {
    val capability: CaptureCapability get() = when (phase) {
        EnhancementPhase.Listening -> CaptureCapability.Available
        EnhancementPhase.PermissionRequired, EnhancementPhase.NotificationRequired -> CaptureCapability.PermissionRequired
        EnhancementPhase.Degraded -> CaptureCapability.Error
        else -> CaptureCapability.Unavailable
    }
}
object ShizukuEnvironment {
    fun inspect(context: Context): EnhancementPhase = try {
        @Suppress("DEPRECATION")
        context.packageManager.getPackageInfo("moe.shizuku.privileged.api", 0)
        when {
            !Shizuku.pingBinder() -> EnhancementPhase.NotRunning
            Shizuku.getVersion() < 13 || Shizuku.getUid() != 2000 -> EnhancementPhase.Unsupported
            Shizuku.checkSelfPermission() != PackageManager.PERMISSION_GRANTED -> EnhancementPhase.PermissionRequired
            else -> EnhancementPhase.Connecting
        }
    } catch (_: PackageManager.NameNotFoundException) { EnhancementPhase.NotInstalled }
    catch (_: RuntimeException) { EnhancementPhase.NotRunning }
}
