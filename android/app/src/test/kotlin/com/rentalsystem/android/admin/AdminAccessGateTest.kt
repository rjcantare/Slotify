package com.rentalsystem.android.admin

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class AdminAccessGateTest {
    private var now = 1_000L
    private val gate = AdminAccessGate(clock = { now }, maxFailedAttempts = 3, lockoutMillis = 60_000L)

    @Test
    fun correctPasswordEntersMaintenanceOnce() {
        assertEquals(AdminAccessGate.AttemptResult.Granted, gate.recordAttempt(passwordValid = true))
        assertTrue(gate.maintenanceActive)
    }

    @Test
    fun maintenanceStaysActiveUntilExplicitExit() {
        gate.recordAttempt(passwordValid = true)
        // Simulates the Activity being recreated: the gate is process-level,
        // so a fresh Activity reads the same flag without a new password.
        assertTrue(gate.maintenanceActive)
        gate.exitMaintenance()
        assertFalse(gate.maintenanceActive)
    }

    @Test
    fun wrongPasswordsCountDownThenLockOut() {
        assertEquals(AdminAccessGate.AttemptResult.Wrong(2), gate.recordAttempt(false))
        assertEquals(AdminAccessGate.AttemptResult.Wrong(1), gate.recordAttempt(false))
        assertEquals(AdminAccessGate.AttemptResult.LockedOut(60_000L), gate.recordAttempt(false))
        assertFalse(gate.maintenanceActive)
    }

    @Test
    fun correctPasswordIsRefusedDuringLockout() {
        repeat(3) { gate.recordAttempt(false) }
        now += 10_000L
        val result = gate.recordAttempt(true)
        assertTrue(result is AdminAccessGate.AttemptResult.LockedOut)
        assertFalse(gate.maintenanceActive)
        assertEquals(50_000L, gate.lockoutRemainingMillis())
    }

    @Test
    fun lockoutExpires() {
        repeat(3) { gate.recordAttempt(false) }
        now += 60_000L
        assertEquals(0L, gate.lockoutRemainingMillis())
        assertEquals(AdminAccessGate.AttemptResult.Granted, gate.recordAttempt(true))
    }

    @Test
    fun successResetsFailedCount() {
        gate.recordAttempt(false)
        gate.recordAttempt(false)
        gate.recordAttempt(true)
        gate.exitMaintenance()
        assertEquals(AdminAccessGate.AttemptResult.Wrong(2), gate.recordAttempt(false))
    }
}
