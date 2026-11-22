# Slotify Bantay: Week 1 implementation plan

Spec: `BANTAY-SPEC.md` v0.2, §8 week 1. Branch: `bantay/week1` (worktree `Slotify-bantay`, cut from `main` @ 0ce5bdd).

**Goal for the week:** the owner can paste a bot token, pair their phone with a 6-digit code, send `/status` and `/help`, and get a test message. Every outgoing message goes through a durable outbox. No alerts yet (week 2).

**Hard rules:** no edits to `RentalServer`, `RentalServer.Core`, `RentalShared`, the clients or firmware. Bantay only references them. `rental.db` is only ever opened with `Mode=ReadOnly`.

---

## 1. Projects

| Project | Target | References | Packages |
|---|---|---|---|
| `windows/src/SlotifyBantay.Core` | net8.0 | `RentalServer.Core` (brings `RentalShared` and `Microsoft.Data.Sqlite`) | `System.Security.Cryptography.ProtectedData` (DPAPI) |
| `windows/src/SlotifyBantay` | net8.0-windows, WPF, `UseWindowsForms` for the tray `NotifyIcon` | `SlotifyBantay.Core` | none |
| `windows/tests/SlotifyBantay.Core.Tests` | net8.0 | `SlotifyBantay.Core` | xunit 2.5.3 etc., same versions as `RentalServer.Core.Tests` |

All three are added to `windows/RentalSystem.sln` under the existing `src` / `tests` folders. That is the only shared file touched; it is a solution file, not a Slotify project.

No Telegram NuGet library: the Bot API calls we need (`getMe`, `getUpdates`, `sendMessage`) are three small JSON calls over `HttpClient`. Fewer dependencies to audit and ship.

Clock: everything time-based takes .NET 8's built-in `TimeProvider`. Tests use a hand-written `FakeTimeProvider` (fixed UTC time + Asia/Manila zone), so no extra test package.

## 2. Components in `SlotifyBantay.Core`

### 2.1 `bantay.db` (`Storage/`)
- `BantayPaths`: `%ProgramData%\Slotify\Bantay\bantay.db` and `logs\`. Tests pass a temp path.
- `BantayDatabase.InitializeAsync()`: creates the six tables from spec §5 (WAL on), seeds the single `bantay_config`, `bantay_costs` and `bantay_state` rows. `alert_flags` default: all of A2–A7 on.
- Small repositories: `ConfigRepository` (token blob, enabled), `ChatRepository`, `OutboxRepository`, `StateRepository`.

**Three additions to the spec §5 schema** (Bantay owns this DB, so this does not touch Slotify; I will update the spec to match):
1. `bantay_outbox.chat_id`: one row per recipient chat. If the owner's phone gets the message and the co-owner's send fails, only the co-owner's row is retried, so nobody gets duplicates.
2. `bantay_outbox.status` (`pending` | `sent` | `expired`) and `next_attempt_at`: needed for backoff and expiry.
3. `bantay_state.telegram_offset`: the last Telegram `update_id` handled, so a restart doesn't re-run old commands.

### 2.2 Read-only Slotify access (`Slotify/`)
- `RentalDbLocator`: path from `RentalDatabase.GetDefaultDatabasePath()`. Note: that method walks up from the exe looking for `RentalSystem.sln`, so a dev build reads `windows/data/rental.db`; an installed build reads `%ProgramData%\RentalSystem\rental.db`. Overridable for tests.
- `RentalDbReader`: opens `Data Source=…;Mode=ReadOnly`, never runs `PRAGMA journal_mode` or anything that writes.
- `SchemaGuard`: runs `PRAGMA table_info` on the tables Bantay reads and returns `Compatible` / `Incompatible(missing: [...])` / `NotFound`.
  - Required: `event_log(id, ts, event_type, station_id, amount_pesos, seconds_credited, payload)`, `stations(station_id, device_type, display_name, is_online)`, `sessions(station_id, ended_at, remaining_sec, is_locked, updated_at)`, `acceptors(acceptor_id, is_online)`.
  - Extra columns are fine (Slotify may add). A missing table or column → "Hindi compatible ang Slotify version na ito, i-update ang Bantay." and Bantay stops reading `rental.db`.
- `ShopSnapshot` read for `/status`: stations, open sessions, coin box online, coins today (`SUM(amount_pesos)` of `coin_credit` since local midnight; Slotify writes `ts` as `yyyy-MM-ddTHH:mm:ss.fffZ`, so a UTC string compare works).
  - Remaining time = `remaining_sec − (now − updated_at)` while unlocked, because Slotify only saves remaining time when it changes. Week 2 replaces the station/session part with live MQTT data.
- `ServerProcessProbe`: `Process.GetProcessesByName("RentalServer")`, behind `IServerProcessProbe` for tests.

### 2.3 Telegram (`Telegram/`)
- `ITelegramClient`: `GetMeAsync`, `GetUpdatesAsync(offset, timeoutSec)`, `SendMessageAsync(chatId, text)`.
- `TelegramClient`: HTTPS to `api.telegram.org`, long-poll `timeout=50`, plain text (no `parse_mode`, so names with `_` or `*` can't break messages). Handles `ok:false`, HTTP 429 `retry_after`, and timeouts. **The token never appears in logs or exception messages**: URLs are redacted to `/bot***/`.
- `FakeTelegramClient` (in tests): in-memory inbox and sent list.

### 2.4 Token protection (`Security/`)
- `ISecretProtector` with `DpapiSecretProtector` (`ProtectedData`, `DataProtectionScope.LocalMachine`, fixed app entropy), as the spec says. Tests use a fake plus one Windows-only round-trip test.

### 2.5 Pairing and allowlist (`Pairing/`)
- `PairingService.StartPairing()` → 6-digit code from a crypto RNG, valid for 10 minutes, single use. Starting a new one replaces the old one.
- `/pair 123456` from an unpaired chat: correct and fresh → chat added (first = `owner`, then `co-owner`, groups = `group`), reply "✅ Paired na! …".
- Brute-force guard: after **5 wrong codes** the current code is cancelled and the owner has to make a new one in settings. Anyone can find a bot by username, so this matters.
- Max 3 chats: a 4th gets "Puno na ang listahan (3 chats). Mag-remove muna sa Bantay settings."
- Messages from unpaired chats (other than `/pair`) are ignored with no reply, and logged as `chat_id` only.

### 2.6 Commands (`Commands/`)
- `CommandRouter`: parses `/cmd@BotName args` (the `@BotName` form is what Telegram sends in groups).
- `/status` → `StatusFormatter` (pure function). Example:
  ```
  📍 Slotify Bantay — 3:42 PM
  PC-01 ▶ 12:30 left
  PC-02 ⏸ idle
  PC-08 ❌ offline
  TAB-1 ▶ 05:10 left
  Coin box: ✅ online
  Server app: ✅ tumatakbo
  Kita ngayong araw: ₱1,284
  ```
  If the schema guard failed: the station part is replaced with the "Hindi compatible…" line. If `rental.db` is missing: "Hindi makita ang Slotify database. Naka-install ba ang Slotify server?"
- `/help` → Taglish command list. Week-1 version lists only `/status` and `/help`, then grows as commands land.
- Unknown command from a paired chat → "Hindi ko kilala ang command na 'yan. I-type ang /help."

### 2.7 Outbox (`Outbox/`)
- `Outbox.EnqueueAsync(kind, text, dedupKey?)`: writes one `pending` row per paired chat **before** anything is sent.
- `OutboxSender.SendDueAsync()`: sends due rows oldest first.
  - Success → `sent`.
  - Failure → `attempts+1`, `last_error` (redacted), backoff 5 s → 15 s → 30 s → 1 m → 2 m → 5 m (cap).
  - Telegram 403 "bot was blocked by the user" → mark that row `expired` and log it, with no endless retries.
- **Late tag:** if a message goes out more than 2 minutes after `created_at`, it gets the suffix "(late: nangyari 2:14 PM)" in shop local time.
- **Expiry:** command replies older than 10 minutes and alerts older than 24 hours become `expired`, so a long internet outage doesn't end in a flood of stale `/status` replies.

### 2.8 Bot host (`BantayHost`)
Three loops on a `CancellationToken`, started by the tray app:
1. **Update loop:** `getUpdates(offset)` → pairing/commands → replies go into the outbox → offset saved.
2. **Sender loop:** `SendDueAsync` every 5 s, or right away when something is enqueued.
3. **Heartbeat:** writes `last_alive_at` every 30 s. The A4a alert that uses it comes in week 2, but it starts recording now.

If no token is set, the host idles and the tray shows "Walang bot token pa".

## 3. Tray app (`SlotifyBantay`)
- Single instance (`Global\SlotifyBantay` mutex, same pattern as the server).
- Tray icon with the menu **Settings**, **Mag-send ng test message**, **Exit**, and a tooltip status ("Bantay: connected", "Walang internet, naka-queue ang N message", "Hindi compatible…").
- **Settings window:**
  - Bot token (masked box) and **I-save**. It checks the token with `getMe` and shows "Bot: @YourShopBot ✅"; a bad token gets a Taglish error and is not saved.
  - **Gumawa ng pairing code** shows the 6-digit code and a 10-minute countdown, plus the instruction "I-send sa bot: /pair 123456".
  - A paired chats list (label, role, date) with **Remove**.
  - **Mag-send ng test message** queues "🧪 Test lang po ito mula sa Slotify Bantay. Gumagana!" to all paired chats.
  - Status lines for the Slotify DB (Compatible / Incompatible / Not found) and the server app (running or not).
  - A fixed privacy note: "Dadaan sa Telegram servers ang mga mensahe."
- Start-at-login and the installer are week 4 (`bantay.iss`). For week 1 it's run from the build output.
- Logging: a daily file in `%ProgramData%\Slotify\Bantay\logs\`, with the token redacted.

## 4. TDD order (red → green → refactor, one commit per green step)

Every Core item below gets its failing test first, then the code. No test touches the network.

1. Test-project skeleton plus `FakeTimeProvider`, then a solution build.
2. `BantayDatabase`: tables and columns exist, seed rows, idempotent re-init.
3. `SchemaGuard` against a **real Slotify schema**, created in a temp file by Slotify's own `EventLogRepository` / `StationRepository` / `SessionRepository` / `AcceptorRepository` `InitializeAsync()`:
   - compatible;
   - extra column → compatible;
   - missing column or table → incompatible, listing what is missing;
   - no file → NotFound.
4. `RentalDbReader`:
   - a read-only connection rejects `INSERT`;
   - reads while a writer connection holds the WAL open;
   - live-remaining math;
   - coins-today at the PH midnight boundary.
5. `StatusFormatter`: idle/active/offline/tablet lines, peso formatting, incompatible and not-found variants.
6. `DpapiSecretProtector` round trip; the token stored as a blob, never as text.
7. `TelegramClient` via a fake `HttpMessageHandler`:
   - parses `getUpdates`/`getMe`;
   - `ok:false` → typed error;
   - 429 `retry_after`;
   - the token is never in exception text.
8. `PairingService`:
   - valid pair;
   - expired code;
   - wrong code ×5 → locked;
   - single use;
   - full at 3;
   - already paired;
   - new code replaces old.
9. `CommandRouter` / update processing:
   - an unpaired chat is ignored;
   - `/status@Bot` parsing;
   - `/help`, unknown command;
   - the offset is saved.
10. `Outbox` + `OutboxSender`:
    - save-then-send;
    - per-chat rows;
    - the backoff schedule;
    - the late tag;
    - the expiry rules;
    - 403 blocked → expired;
    - the outbox survives a "restart" (new instances on the same db file).
11. `BantayHost` wiring smoke test with fakes: a pair → status → reply round trip.
12. Tray app and settings window (thin, no unit tests; checked by running it).
13. Code review pass over the whole diff, fixes, then a final `dotnet build` + `dotnet test` of the **whole solution**, so Slotify's own tests still pass too.

## 5. Week-1 done checklist
- [ ] `dotnet build windows/RentalSystem.sln` has 0 errors and no new warnings in Bantay projects
- [ ] `dotnet test` passes for all test projects (Slotify's existing ones included)
- [ ] `git diff main --stat` shows no files under the Slotify projects; only new `SlotifyBantay*` folders, `docs/bantay/`, and the `.sln`
- [ ] Demo note (`docs/bantay/demo-week1.md`): what I ran and saw. A live Telegram test needs your bot token, which only you can paste; without it, the demo uses the fake client plus the real app showing "Walang bot token pa".
- [ ] Week-2 starting list

## 6. Open points
- **The .NET 8 SDK is not installed on this PC** (`dotnet` isn't found anywhere). I can't build or test until it is. The proposal is `winget install Microsoft.DotNet.SDK.8` (official Microsoft package), with your OK.
- `%ProgramData%\Slotify\Bantay` is created on first run under your user account. The week-4 installer will set folder permissions properly.
