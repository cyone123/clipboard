package com.clipboard.clip.lan

import android.os.SystemClock
import org.json.JSONObject
import java.util.UUID

class LanRealtime(private val clock: () -> Long = SystemClock::elapsedRealtime) {
    private val seen = mutableMapOf<String, Long>()
    private var latest: JSONObject? = null
    private var expires = 0L
    private var counter = 0L
    val latestId: String? @Synchronized get() = latest?.getString("messageId")
    @Synchronized fun clear() { latest = null; expires = 0; seen.clear() }
    @Synchronized fun current(id: String) = latest?.getString("messageId") == id && clock() < expires
    @Synchronized fun local(device: String, asset: JSONObject) {
        receive(JSONObject().put("messageId", UUID.randomUUID().toString().replace("-", "")).put("originDeviceId", device)
            .put("logicalCounter", maxOf(counter, asset.getLong("logicalCounter")) + 1).put("asset", asset).put("remainingMs", 15000))
    }
    @Synchronized fun receive(message: JSONObject): Boolean {
        val asset = message.getJSONObject("asset"); LanProtocol.validate(asset); require(asset.getString("kind") == "upsert")
        val id = message.getString("messageId"); val origin = message.getString("originDeviceId"); val version = message.getLong("logicalCounter"); val remaining = message.getInt("remainingMs")
        require(LanProtocol.id(id) && LanProtocol.id(origin) && version in 1..LanProtocol.INTEGER_LIMIT && remaining in 1..15000)
        val now = clock(); seen.entries.removeAll { it.value <= now }; counter = maxOf(counter, version)
        if (id in seen || seen.size >= 512) return false
        seen[id] = now + 15000
        latest?.let { old -> if (version < old.getLong("logicalCounter") || version == old.getLong("logicalCounter") && origin <= old.getString("originDeviceId")) return false }
        latest = JSONObject(message.toString()); expires = now + remaining; return true
    }
    @Synchronized fun export(seenId: String?): JSONObject? {
        val remaining = expires - clock() - 3000
        return latest?.takeIf { it.getString("messageId") != seenId && remaining > 0 }?.let { JSONObject(it.toString()).put("remainingMs", remaining) }
    }
}

object LanRetry {
    fun delayMillis(failures: Int, jitter: Double): Long = (longArrayOf(1, 3, 10, 30, 60)[(failures - 1).coerceIn(0, 4)] * 1000 * (0.8 + jitter.coerceIn(0.0, 1.0) * 0.4)).toLong()
}
