# Slotify Bantay: Week 2 implementation plan

Spec §8 week 2: the MQTT watcher, the server-process watcher, and `AlertRules` A2, A3, A4a and A4b, with tests.
Branch `bantay/week2`, cut from `bantay/week1`. Same rules as week 1: zero Slotify changes, read-only, TDD.

## What Slotify actually does (read from its code, because it shapes the rules)
- `rental/station/{id}/status` is retained and is also the LWT. The LWT payload is only `{"online":false,"deviceId":…}`.
- `rental/station/{id}/session` is retained and published **only on changes**. Live remaining = `remainingSec − (now − updatedAt)` while unlocked.
- When a PC goes offline, the server does **not** lock its session; the time keeps running. So A2 captures the remaining time *at the moment of going offline*.
- Messages that arrive because they were retained (on subscribe) have `Retain = true`. Live changes arrive with `Retain = false`. Bantay uses this to tell "already offline before Bantay started" from "just went offline".
- The broker is `127.0.0.1:1883`, anonymous, MQTT 3.1.1 (from `RentalServer/appsettings.json`).

## Components (all in `SlotifyBantay.Core` except where noted)
1. **`Mqtt/BantayMqttMessages`**: parses the three topics into small records. Unknown or garbage payloads are ignored, never thrown.
2. **`Live/ShopState`**: the latest known status and session per station, plus coin box status. `/status` overlays this on the `rental.db` snapshot. Live online state and remaining time win; names and coins still come from the DB. When MQTT has no data, `/status` falls back to the DB exactly as in week 1.
3. **`Alerts/AlertRules`**: pure. Events plus an explicit `now` go in, `Alert`s come out. No I/O, no timers of its own; time moves only through `Tick(now)`.
   - **A2:** a live (non-retained) `online:false` while the last session is unlocked with live remaining > 0. Alert after 60 s if the PC is still offline, cancelled if it reconnects. Shows the time left at the moment it dropped: "⚠️ PC-07 nag-offline habang may 23 min pa. Na-unplug, na-kill ang client, o nawalan ng kuryente?"
     - If several PCs drop in the same tick (a brownout on the PC side), they are combined into one message instead of 12.
   - **A3:** a coin box offline for 2 min (a retained offline at startup counts too, because "customers can't pay" matters even if it started before Bantay). "⚠️ Offline ang coin box. Hindi makakapaghulog ang customers."
     - Plus a recovery line: "✅ Online na ulit ang coin box (offline ng 14 min)."
   - **A4b:** the `RentalServer` process missing for 2 min (polled every 30 s). "🛑 Hindi tumatakbo ang Slotify server app. Walang makakapag-hulog."
     - Plus a recovery line.
   - **A4a** (`PowerGapRule`): at startup, if `last_alive_at` is more than 2 min old:
     - **Windows booted after `last_alive_at`** → "🔌 Naka-off ang server PC mula 1:05 PM hanggang 1:31 PM (26 min). Brownout?"
     - **Otherwise** (PC was on, but asleep or Bantay was closed) → "⏸ Hindi nakabantay ang Bantay mula … (26 min). Naka-sleep ang PC o sarado ang Bantay."
     - The same check runs on the heartbeat while running, which catches the PC sleeping (spec §10 risk 2).
4. **`Alerts/AlertDispatcher`**:
   - honours `alert_flags`;
   - enforces the 10-minute same-alert dedup, using `bantay_outbox.dedup_key` + `created_at` so it survives a restart;
   - combines A2s;
   - enqueues one outbox row per paired chat.

   Mute and quiet hours are week 3; A4a and A4b are marked `Urgent` now so they can bypass them later.
5. **`Live/BantayEngine`**: one serialized queue for MQTT events, server-process polls and ticks (every 5 s), so the rules are never called from two threads. It refreshes station display names from `rental.db` every minute.
6. **`Mqtt/MqttWatcher`**:
   - an MQTTnet 5 client (same library version as Slotify), clean session, client id `slotify-bantay-{machine}`;
   - subscribes QoS 1 to the three wildcards and **publishes nothing**;
   - reconnects with backoff;
   - exposes the connection state for the tray and `/status`.
7. **Wiring:** `BantayHost` gains the engine and watcher. The settings window and tray show the MQTT state. A4a runs once at startup, before the heartbeat overwrites `last_alive_at`.

## Tests (red first)
- **Parsing:** each payload shape, LWT, garbage, wrong topic.
- **`ShopState` overlay:** live state wins over DB, DB-only stations keep the DB state, no MQTT data → DB unchanged.
- **`AlertRules`** (fake clock):
  - **A2:** offline then reconnect within 60 s → no alert; offline 60 s → alert with the right minutes; locked or zero-time session → none; retained offline at startup → none; 3 PCs in one tick → one combined message.
  - **A3:** 2-minute threshold, a retained offline at startup alerts, recovery message.
  - **A4b:** missing 2 min → alert, back → recovery, a single missed poll → nothing.
  - **A4a:** booted after the last heartbeat → "naka-off"; no boot → "hindi nakabantay"; gap under 2 min → nothing; first run (no heartbeat) → nothing.
- **`AlertDispatcher`:** flags off → dropped; the same key within 10 min → dropped, after 10 min → sent; dedup survives a new instance; no paired chats → dropped and logged.
- **Integration:** an **in-process MQTT broker** (MQTTnet.Server) on a random port replays retained + live messages (session start, LWT, reconnect) through the real `MqttWatcher` → engine → outbox. *This replaces "local Mosquitto" from spec §7*: there is no Mosquitto on this PC, and an in-process broker speaks the same protocol with no install. It can be re-run against real Mosquitto in the shop pilot.

## Done for week 2
- `dotnet build` and `dotnet test` of the full solution are green; Slotify projects are untouched.
- A demo note showing:
  - the alerts produced by a replayed brownout and coin-box-unplug script;
  - the tray showing the MQTT state.
