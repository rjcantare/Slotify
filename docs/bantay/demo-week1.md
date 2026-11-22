# Slotify Bantay: Week 1 demo note

Branch `bantay/week1`, 22 Nov 2026. Plan: [plan-week1.md](plan-week1.md).

## What was built
- **`SlotifyBantay.Core`** (net8.0):
  - `bantay.db` schema;
  - read-only `rental.db` reader + schema guard;
  - `/status` formatter;
  - DPAPI token store;
  - Telegram Bot API client (`getMe` / long-poll `getUpdates` / `sendMessage`);
  - pairing + 3-chat allowlist;
  - `/status` `/help` `/pair` handling;
  - outbox with retry, backoff, late tag and expiry;
  - background host (update, sender and heartbeat loops);
  - the `BantayService` facade the tray app calls.
- **`SlotifyBantay`** (WPF tray app):
  - tray icon with Settings / test message / Exit and a status tooltip;
  - a settings window with token, pairing code with countdown, paired chats with Remove, test message, live status and the privacy note;
  - single instance.
- **`SlotifyBantay.Core.Tests`**: 91 tests, no network. `rental.db` tests use a temp DB created by Slotify's **own** repositories, so they check the real schema.

## What I ran and saw
1. `dotnet build windows/RentalSystem.sln --no-incremental` → **0 errors**.
   - 1 warning, in Slotify's existing `RentalServer/MainWindow.xaml.cs:3040` (CS4014). It was there before and was not touched.
   - The Bantay projects have 0 warnings.
2. `dotnet test windows/RentalSystem.sln` → **all pass**:

   | Test project | Passed |
   |---|---|
   | SlotifyBantay.Core.Tests | 91 |
   | RentalServer.Core.Tests | 184 |
   | RentalClient.Windows.Tests | 32 |

   The Bantay suite also ran 3× in a row green, after fixing one test race (see below).
3. `git diff main --name-only` → only new `SlotifyBantay*` folders, `docs/bantay/`, and `windows/RentalSystem.sln`. **No Slotify project files changed.**
4. I made a demo `rental.db` (5 PCs + 1 tablet, 3 running, 1 offline, 4 coins = ₱40) with Slotify's own repositories in a scratch console app, then:
   - **The `/status` text Bantay would send** (real `ShopStatusProvider` against that DB):
     ```
     📍 Slotify Bantay — 4:17 PM
     ▶ 3 may gumagamit · ⏸ 2 idle · ❌ 1 offline

     PC-01 ▶ 29:06 left
     PC-02 ⏸ idle
     PC-03 ▶ 1:09:06 left
     PC-04 ⏸ idle
     PC-05 ❌ offline
     TAB-01 ▶ 09:06 left

     Coin box: ✅ online
     Server app: 🛑 hindi tumatakbo
     Kita ngayong araw: ₱40
     ```
   - **The tray app**, started with `SlotifyBantay.exe --rental-db <demo db>`:
     - It created `C:\ProgramData\Slotify\Bantay\bantay.db` and `logs\bantay-20261122.log`.
     - The settings window opened on first run.
     - Status shows "Walang bot token pa", Slotify database "✓ Compatible", and server app "✗ hindi tumatakbo" (correct: no Slotify server on this PC).
     - Starting it a second time shows "Tumatakbo na ang Slotify Bantay…" and does not start a second copy.

![Settings window](week1-settings.png)

**Not demoed live:** a real Telegram round trip. It needs your bot token, which only you can create and paste. Everything up to the HTTP call is covered: a fake-HTTP test for every Bot API reply shape, and a host test that runs pair → `/status` → reply through the real loops with an in-memory Telegram.

**Your 5-minute live check:**
1. @BotFather → `/newbot`.
2. Run `SlotifyBantay.exe`, paste the token, click I-save. It should show "Bot: @YourBot ✓".
3. Click Gumawa ng pairing code, then send `/pair 123456` to the bot.
4. Send `/status`, then click Mag-send ng test message.

## Decisions made along the way
- **`bantay.db` additions to spec §5** (Bantay's own DB, not Slotify's):
  - `bantay_outbox.chat_id`, `status` and `next_attempt_at`: one row per recipient, so a retry never duplicates to another chat.
  - `bantay_state.telegram_offset`.
  - **The spec file still shows the v0.2 schema.** I left it alone because it belongs to the research session; these columns should be copied into §5.
- **The outbox expires old messages:** replies and test messages after 10 min, alerts after 24 h. A 403 (bot blocked) or a group upgraded to a supergroup expires that chat's row instead of retrying.
- **Pairing guard:**
  - 5 wrong codes cancel the code.
  - Unpaired chats get no reply unless a code is currently active.
  - Message text from strangers is never logged.
- **Switching bots** (a different number before `:` in the token) resets the Telegram update offset. Without that, the new bot's messages would be skipped. A BotFather `/revoke` keeps the same bot ID, so its offset is kept.
- **WPF draws emoji in black and white**, so the desktop UI uses ✓ ✗ ⚠. Telegram messages keep their color emoji.
- **`rental.db` handling:**
  - Connections use `Mode=ReadOnly;Pooling=False`. Bantay never holds a handle between reads, so Slotify's backup/restore can still replace the file.
  - Tested while the "server" holds a WAL connection open, and after it closes (no `-wal`/`-shm` files).
  - A hash check confirms reads never modify the file.
- **Fixed during TDD:**
  - The test race: Microsoft.Data.Sqlite's pool clearing is global, so one test's cleanup could checkpoint another test's DB mid-assert.
  - `TelegramClient` no longer mutates a shared `HttpClient`, which would throw after its first request.

## Week 2 starts with
1. `MqttWatcher` (MQTTnet, read-only subscribe to the retained `rental/station/+/status`, `rental/station/+/session` and `rental/coinacceptor/+/status`) feeding a live `ShopState`. Then `/status` uses live MQTT for stations, sessions and the coin box, and `rental.db` only for coins and names.
2. `ServerProcessWatcher`: a 30 s poll of the existing `ServerProcessProbe`, with a 2-minute threshold.
3. `AlertRules` (pure, fake clock) for:
   - A2: offline during a paid session, with a 60 s reconnect grace;
   - A3: coin box offline for over 2 min;
   - A4a: shop PC was off, from the `last_alive_at` heartbeat that is already being written;
   - A4b: server app not running for over 2 min;
   - plus the 10-minute same-alert dedup using `dedup_key`.
4. The alert → outbox path to all paired chats, then the integration test that replays recorded MQTT messages through a local Mosquitto.
5. Carry-overs:
   - `bantay_outbox` housekeeping (delete sent rows older than 30 days);
   - copy the schema additions into spec §5;
   - folder permissions for `%ProgramData%\Slotify\Bantay` when the installer creates it (week 4).
