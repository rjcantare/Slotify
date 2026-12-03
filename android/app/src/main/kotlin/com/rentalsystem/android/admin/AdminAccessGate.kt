package com.rentalsystem.android.admin

/**
 * Process-wide admin access state for the tablet kiosk.
 *
 * Lives in the Application (not the Activity) so it survives MainActivity
 * being destroyed and recreated. Before this, `maintenanceMode` was a plain
 * Activity field: when Android recreated the Activity (rotation, a heavy game
 * like Roblox pushing the kiosk out of memory, a theme/font change while the
 * owner was in Settings) the flag reset to false, onResume re-engaged the
 * kiosk, and the owner had to type the admin password a second time.
 *
 * It also holds the wrong-password lockout so recreating the Activity cannot
 * reset the attempt counter. A process restart (reboot, crash) clears both,
 * which is the safe direction: the tablet comes back locked.
 */
class AdminAccessGate(
    private val clock: () -> Long,
    private val maxFailedAttempts: Int = DefaultMaxFailedAttempts,
    private val lockoutMillis: Long = DefaultLockoutMillis
) {
    @Volatile
    var maintenanceActive: Boolean = false
        private set

    private var failedAttempts = 0
    private var lockedUntil = 0L

    /** Milliseconds left in the lockout, or 0 when a password may be tried. */
    @Synchronized
    fun lockoutRemainingMillis(): Long {
        val remaining = lockedUntil - clock()
        return if (remaining > 0) remaining else 0L
    }

    /**
     * Records one password attempt. [passwordValid] is the verifier's result;
     * the gate never sees the password. Returns what the UI should do.
     */
    @Synchronized
    fun recordAttempt(passwordValid: Boolean): AttemptResult {
        if (lockoutRemainingMillis() > 0) {
            return AttemptResult.LockedOut(lockoutRemainingMillis())
        }
        if (passwordValid) {
            failedAttempts = 0
            maintenanceActive = true
            return AttemptResult.Granted
        }
        failedAttempts++
        if (failedAttempts >= maxFailedAttempts) {
            failedAttempts = 0
            lockedUntil = clock() + lockoutMillis
            return AttemptResult.LockedOut(lockoutMillis)
        }
        return AttemptResult.Wrong(maxFailedAttempts - failedAttempts)
    }

    /** Server-initiated admin open (already authorised on the server PC). */
    fun enterFromServer() {
        maintenanceActive = true
    }

    fun exitMaintenance() {
        maintenanceActive = false
    }

    sealed class AttemptResult {
        object Granted : AttemptResult()
        data class Wrong(val attemptsLeft: Int) : AttemptResult()
        data class LockedOut(val remainingMillis: Long) : AttemptResult()
    }

    companion object {
        const val DefaultMaxFailedAttempts = 5
        const val DefaultLockoutMillis = 60_000L
    }
}
