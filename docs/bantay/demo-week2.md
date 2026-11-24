# Slotify Bantay: Week 2 demo note

Branch `bantay/week2` (cut from `bantay/week1`), 25 Nov 2026. Plan: [plan-week2.md](plan-week2.md).

## What was built
- **`Mqtt/BantayMqttMessages`**: parses `rental/station/+/status`, `rental/station/+/session` and `rental/coinacceptor/+/status` using Slotify's own `RentalShared` message records.
  - It ignores garbage, other topics, and payloads whose `deviceId` names a different device (the same rule as Slotify's server).
- **`Mqtt/MqttWatcher`**: a listen-only MQTTnet 5 client (the same version as Slotify).
  - It uses MQTT 3.1.1 with a clean session, QoS 1 subscriptions, and Slotify's own `ReconnectBackoff` (1 s → 60 s).
  - **It publishes nothing**; the integration test checks this at the broker.
- **`Live/ShopState`**: the live per-station status and session, plus the coin box. `/status` now overlays it on `rental.db`: live online state and remaining time win, while names, hidden stations and coins still come from the DB.
  - When MQTT is down, `/status` uses the DB and ends with "⚠️ Hindi konektado ang Bantay sa MQTT broker…".
- **`Alerts/AlertRules`** (pure, fake-clock tested): A2, A3 (+ recovery), A4b (+ recovery).
- **`Alerts/PowerGapRule`**: A4a at startup, from the boot time vs the last heartbeat, and on a heartbeat gap while running (PC slept).
- **`Alerts/AlertDispatcher`**: on/off flags, the 10-minute dedup (persisted in the outbox, so it survives restarts), and **several PC drops in one tick → one message**.
- **`Live/BantayEngine`**: a single loop that serializes MQTT signals, ticks (5 s), server-app polls (30 s) and display-name refreshes (60 s).
- **Wiring:** the host runs the engine and watcher and checks A4a *before* the heartbeat overwrites `last_alive_at`.
  - The tray tooltip shows "MQTT ✗" when disconnected.
  - The settings window has an "MQTT broker" status row.
  - `--mqtt host:port` overrides the default `127.0.0.1:1883`.

## What I ran and saw
1. **Tests:** `dotnet test` of all three test projects → **358/358 pass**:

   | Test project | Passed |
   |---|---|
   | SlotifyBantay.Core.Tests | 142 (was 91) |
   | RentalServer.Core.Tests | 184 |
   | RentalClient.Windows.Tests | 32 |

   The Bantay suite ran green 3× in a row.
2. **Build:**
   - All code compiles with 0 errors.
   - The tray app built clean into a scratch folder (0 warnings, 0 errors).
   - A full in-place solution build could not overwrite `SlotifyBantay\bin\Debug\...` because the week-1 Bantay you started on 24 Nov is still running and locks those files. Those were the only errors (MSB3021/3027 file locks plus MSB3026 retry warnings).
3. **Integration tests** (in-process MQTT broker on a random localhost port, real `MqttWatcher` → engine → outbox):
   - Retained state on connect is not treated as news.
   - A PC with paid time whose **real LWT** fires (socket cut, no DISCONNECT) → A2 with the right minutes.
   - A PC that reconnects within 60 s → no alert.
   - Broker restart → the watcher reconnects and Bantay never published anything.
4. **Replay demo** (scratch console: real broker, watcher, engine and dispatcher with thresholds shortened to seconds; message wording is the real code's; **nothing sent to Telegram**). Script:
   - PC-01/02/03 lose power and PC-03 comes back in time;
   - coin box unplugged, then back;
   - server app closed, then back;
   - coin box drops again within 10 min.

   Queued messages:
   ```
   ⚠️ 2 PC/tablet ang nag-offline habang may oras pa: PC-01 (23 min), PC-02 (10 min). Brownout sa mga PC, sira ang LAN/switch, o na-unplug?
   ⚠️ Offline ang coin box. Hindi makakapaghulog ang customers.
   ✅ Online na ulit ang coin box (offline ng 1 min).
   🛑 Hindi tumatakbo ang Slotify server app. Walang makakapag-hulog.
   ✅ Tumatakbo na ulit ang Slotify server app (patay ng 1 min).
   log: Alert A3:coin-01 suppressed (same alert within 10 min).
   ```
5. **Live Telegram (24 Nov, week-1 build):**
   - The token was accepted (`@TPH_bantay_bot`), the owner chat was paired, and the test message plus two labelled PREVIEW messages were delivered.
   - The token audit found the token only DPAPI-encrypted in `bantay.db`; it is not in the logs, the db/wal bytes, or any tracked file or git history.
6. `git diff main --name-only` → only `SlotifyBantay*` folders, `docs/bantay/`, and `windows/RentalSystem.sln`. **No Slotify project changed.**

## Decisions and findings
- **A2 uses the time left at the moment the PC dropped.** Slotify keeps the session running while a PC is offline, so later session messages don't matter.
- **Retained vs live:**
  - A retained "offline" at startup is *not* an A2: the PC was already down before Bantay, and A4a covers Bantay's own gap.
  - A retained coin-box offline *does* start A3, because customers can't pay right now.
- **Found by TDD:**
  - All A4a alerts shared one dedup key, so a second, separate gap (PC off at noon, asleep at 3 PM) was silently dropped. Each gap is now keyed by its start time.
  - A test computed boot time relative to the moving fake clock; fixed.
- **Integration test vs spec §7:** it uses MQTTnet's in-process broker instead of Mosquitto. There is no Mosquitto on this PC, and the protocol is the same. The shop pilot will exercise real Mosquitto.

## Known gaps (week 3 or later)
- If a coin-box alert was suppressed by dedup, its recovery line still goes out. It's harmless but could confuse; consider pairing them.
- Bantay gives no alert when the **MQTT broker itself** is down for minutes. The tray and `/status` show it, but nothing pings the owner. This is cheap to add as an urgent alert.
- At boot, if Bantay starts more than 2 minutes before `RentalServer`, A4b could fire once. Watch for this in the pilot; a startup grace would fix it.
- `bantay_outbox` housekeeping (deleting sent rows older than 30 days) is still open from week 1.

## Week 3 starts with
1. The event-log poller (`event_log` `id > last_event_log_id`, every 15 s, read-only) feeding A5 staff time actions, with the 3 delivery modes (instant / every 30 min / daily).
2. A6 (no coins for N hours during open hours) with the 3 open-hours modes, including a window past midnight.
3. `/mute 1h`, `/unmute`, and quiet hours. A4a and A4b are already marked `Urgent`, so they bypass these.
4. The known gaps above, starting with the broker-down alert.
