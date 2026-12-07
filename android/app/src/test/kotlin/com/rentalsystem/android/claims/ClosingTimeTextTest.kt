package com.rentalsystem.android.claims

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class ClosingTimeTextTest {
    @Test
    fun formatsTwelveHourClock() {
        assertEquals("10:00 PM", ClosingTimeText.formatClosesAt("22:00"))
        assertEquals("12:30 AM", ClosingTimeText.formatClosesAt("00:30"))
        assertEquals("12:05 PM", ClosingTimeText.formatClosesAt("12:05"))
        assertEquals("9:15 AM", ClosingTimeText.formatClosesAt("9:15"))
    }

    @Test
    fun unexpectedValuesShownAsSentOrHidden() {
        assertEquals("late", ClosingTimeText.formatClosesAt("late"))
        assertEquals("25:00", ClosingTimeText.formatClosesAt("25:00"))
        assertNull(ClosingTimeText.formatClosesAt(null))
        assertNull(ClosingTimeText.formatClosesAt("  "))
    }

    @Test
    fun deniedMessage() {
        assertEquals("Closing at 10:00 PM. Coins are off.", ClosingTimeText.deniedMessage("22:00"))
        assertEquals("Closing time. Coins are off.", ClosingTimeText.deniedMessage(null))
    }

    @Test
    fun grantedLimit() {
        assertEquals("Max ₱8: closes at 10:00 PM.", ClosingTimeText.grantedLimit(8, "22:00"))
        assertEquals("Closes at 10:00 PM.", ClosingTimeText.grantedLimit(null, "22:00"))
        assertNull(ClosingTimeText.grantedLimit(8, null))
    }
}
