package com.agentremotecontrol.app.ui

import java.time.Duration
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.time.format.DateTimeFormatter

internal enum class SessionState {
    Idle, Running, Waiting, WaitingReply, WaitingApproval, PendingConfirmation,
    Completed, Failed, Stopped, NotLoaded, Unknown
}

object Formatters {
    private val timeFormatter = DateTimeFormatter.ofPattern("HH:mm:ss")
    private val dateTimeFormatter = DateTimeFormatter.ofPattern("MM-dd HH:mm")

    fun formatUtcTimestamp(isoUtc: String?): String {
        if (isoUtc.isNullOrBlank()) return "暂无记录"
        val instant = parseInstant(isoUtc) ?: return isoUtc
        val zone = ZoneId.systemDefault()
        val zoned = instant.atZone(zone)
        val today = LocalDate.now(zone)
        return if (zoned.toLocalDate() == today) {
            zoned.format(timeFormatter)
        } else {
            zoned.format(dateTimeFormatter)
        }
    }

    fun formatEpochMillis(epochMs: Long?): String {
        if (epochMs == null) return "尚未同步"
        val now = System.currentTimeMillis()
        val diffSec = ((now - epochMs) / 1000L).coerceAtLeast(0L)
        val timeText = Instant.ofEpochMilli(epochMs)
            .atZone(ZoneId.systemDefault())
            .format(timeFormatter)
        return when {
            diffSec < 5 -> "刚刚同步 ($timeText)"
            diffSec < 60 -> "${diffSec}秒前 ($timeText)"
            else -> timeText
        }
    }

    fun isRecentlyOnline(lastSeenAtUtc: String?, thresholdSeconds: Long = 60L): Boolean {
        val instant = parseInstant(lastSeenAtUtc) ?: return false
        val secondsAgo = Duration.between(instant, Instant.now()).seconds
        return secondsAgo in -30..thresholdSeconds
    }

    fun latestSeen(summary: String?, snapshot: String?): String? {
        val fromSummary = parseInstant(summary) ?: return snapshot
        val fromSnapshot = parseInstant(snapshot) ?: return summary
        return if (fromSummary >= fromSnapshot) summary else snapshot
    }

    fun sessionStatusLabel(status: String?): String = when (sessionState(status)) {
        SessionState.Idle -> "空闲"
        SessionState.Running -> "运行中"
        SessionState.Waiting -> "等待中"
        SessionState.WaitingReply -> "等待回复"
        SessionState.WaitingApproval -> "等待审批"
        SessionState.PendingConfirmation -> "等待确认"
        SessionState.Completed -> "已完成"
        SessionState.Failed -> "失败"
        SessionState.Stopped -> "已停止"
        SessionState.NotLoaded -> "未加载/待机"
        SessionState.Unknown -> status?.trim()?.takeIf { it.isNotEmpty() } ?: "状态未知"
    }

    fun isSessionBusy(status: String?): Boolean = sessionState(status) == SessionState.Running

    fun isSessionInProgress(status: String?): Boolean = when (sessionState(status)) {
        SessionState.Running, SessionState.Waiting, SessionState.WaitingReply,
        SessionState.WaitingApproval -> true
        else -> false
    }

    fun isPendingConfirmation(status: String?): Boolean =
        sessionState(status) == SessionState.PendingConfirmation

    internal fun sessionState(status: String?): SessionState {
        val normalized = status.orEmpty().trim().lowercase()
            .removePrefix("cascade_run_status_")
            .replace('-', '_')
            .replace(' ', '_')
        return when (normalized) {
            "idle" -> SessionState.Idle
            "running", "in_progress", "inprogress", "active" -> SessionState.Running
            "waiting", "paused" -> SessionState.Waiting
            "waiting_reply", "waiting_input" -> SessionState.WaitingReply
            "waiting_approval" -> SessionState.WaitingApproval
            "pending_confirmation" -> SessionState.PendingConfirmation
            "completed", "done" -> SessionState.Completed
            "failed", "error" -> SessionState.Failed
            "stopped", "cancelled", "canceled", "interrupted" -> SessionState.Stopped
            "unknown", "not_loaded", "notloaded" -> SessionState.NotLoaded
            else -> SessionState.Unknown
        }
    }

    fun commandStatusLabel(status: String?): String = when (status?.lowercase()) {
        "received" -> "服务器已接收"
        "acknowledged" -> "电脑已确认"
        "completed" -> "已完成"
        "failed" -> "执行失败"
        "rejected" -> "已拒绝"
        "expired" -> "已过期"
        "revoked" -> "已撤销"
        null, "" -> "状态未知"
        else -> status
    }

    private fun parseInstant(isoUtc: String?): Instant? {
        if (isoUtc.isNullOrBlank()) return null
        return try {
            Instant.parse(isoUtc.trim())
        } catch (_: Exception) {
            null
        }
    }
}
