package com.rentalsystem.android.claims

/**
 * Customer-facing text for the server's closing-time rule (claim/result
 * `reason: "closing_time"`, and `closesAt` / `maxPesos` on a grant).
 * Plain English, 12-hour clock. Pure functions so they are unit-tested.
 */
object ClosingTimeText {
    const val DenyReason = "closing_time"

    /** "22:00" -> "10:00 PM". Anything that is not HH:mm is shown as sent. */
    fun formatClosesAt(raw: String?): String? {
        val text = raw?.trim().orEmpty()
        if (text.isEmpty()) return null
        val match = Regex("""^(\d{1,2}):(\d{2})$""").matchEntire(text) ?: return text
        val hour = match.groupValues[1].toInt()
        val minute = match.groupValues[2].toInt()
        if (hour !in 0..23 || minute !in 0..59) return text
        val suffix = if (hour < 12) "AM" else "PM"
        val hour12 = when (val h = hour % 12) {
            0 -> 12
            else -> h
        }
        return "$hour12:${"%02d".format(minute)} $suffix"
    }

    fun deniedMessage(closesAt: String?): String {
        val time = formatClosesAt(closesAt)
        return if (time != null) {
            "Closing at $time. Coins are off."
        } else {
            "Closing time. Coins are off."
        }
    }

    /** Extra line for the insert-coin screen, or null when there is no limit. */
    fun grantedLimit(maxPesos: Int?, closesAt: String?): String? {
        val time = formatClosesAt(closesAt) ?: return null
        return if (maxPesos != null && maxPesos > 0) {
            "Max ₱$maxPesos: closes at $time."
        } else {
            "Closes at $time."
        }
    }
}
