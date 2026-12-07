package com.rentalsystem.android.mqtt

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable

@Serializable
data class ClaimResultMessage(
    @SerialName("requestId") val requestId: String = "",
    @SerialName("result") val result: String = "",
    @SerialName("claimId") val claimId: String? = null,
    @SerialName("windowSec") val windowSec: Int? = null,
    @SerialName("acceptorId") val acceptorId: String? = null,
    @SerialName("reason") val reason: String? = null,
    @SerialName("heldBy") val heldBy: String? = null,
    @SerialName("banUntil") val banUntil: String? = null,
    // Closing time (server feature, optional). "HH:mm" in server local time.
    // Sent on denied/closing_time and on granted when closing time is set.
    @SerialName("closesAt") val closesAt: String? = null,
    // Granted only: most pesos this claim can take before the server closes
    // the slot itself because the time would run past closing.
    @SerialName("maxPesos") val maxPesos: Int? = null
)
