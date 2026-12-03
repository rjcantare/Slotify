# Slotify Server UI: which way to build the makeover

Status: **Decision: C, including managing the server from a phone** (owner, 2026-12-03). The design for C is waiting for approval; see §6. The A-vs-C reasoning below is kept as the record of the trade-offs.
Mockups: [`server-ui-mockups.html`](server-ui-mockups.html) (open in a browser, toggle light/dark).

## TL;DR

- **The stack doesn't make the UI look good. The design does.** WPF can draw the mockups pixel for pixel. A web page can look just as dated as the current screen.
- **Recommendation: A, plus a shared "step 0".**
  - Step 0 pulls the server engine out of `MainWindow`.
  - Then reskin the WPF app with a navy/gold design system.
- **Phone view later, as C-lite:** an optional, PIN-protected, mostly read-only status page served by the server. It's opt-in and built on the same engine. It doesn't replace the desktop app.
- **B (WebView2) gives us web styling but not phone access.** It also adds a runtime dependency and an over-the-air (OTA) update trap. Not recommended.

## 1. What the server is today (v1.3.3)

### Projects

- `RentalServer.Core` (net8.0, no UI) holds the business logic and data:
  - sessions, rates, claims, pulses (coin)
  - the admin time service (add / remove / transfer)
  - acceptors, the event log (hash chain)
  - backups, the setup checker
  - PC policy, abuse prevention
  - tablet apps and tablet admin
  - the MQTT service, SQLite (`%ProgramData%\RentalSystem\rental.db`)
- `RentalServer` (WPF) holds everything else, mostly in **`MainWindow.xaml.cs` (≈3,350 lines)**. Besides drawing the screen, it **owns the server's lifecycle**:
  - MQTT connect and retry
  - the 1 s tick loop
  - the auto idle-shutdown dispatch
  - the scheduled backup loop
  - UDP/mDNS discovery
  - the OTA HTTP file server (`:8081`)
  - the online update poller
  - admin command dispatch and ack tracking
  - the Transfer / Add / Remove rules

  All of it starts in `OnLoaded` and stops in `OnClosing`. **Closing the window stops the server.**

### Screens

| Screen | What owners do there | Use |
|---|---|---|
| Main window: station grid (Station / Status / Time Remaining, colour rows) + right "Selected Station" panel | add ±30m/1h/2h or a custom amount, Clear Time, Transfer Time (also by drag-and-drop), restart client / reboot / shut down, shut down idle PCs, remove offline rows | **all day** |
| Coin History | today's coins: time, station, amount, time added | daily |
| Edit Rates | PC / Tablet / Phone: starter unlock ₱, starter time, per-₱ time, add-time rates | occasionally |
| Check Setup | Mosquitto, firewall, network, auto-detect, PCs, tablets, coin box, with fixes | on install, and when something breaks |
| Backup Now / Open Backups (+ the scheduled backup loop) | peace of mind | occasionally |
| Updates | check the manifest, then download, verify and swap the exe | each release |
| Health | broker, DB, acceptor, pending credits, per-station versions, export diagnostics | support |
| Transactions | filter, export CSV, verify the hash chain | disputes |
| PC & Coin Slot Policy | auto-shutdown of idle PCs, auto-close apps, empty-claim ban | rarely |
| Tablet Apps / Import / Tablet Admin password | tablet allow-list | rarely |

### Data and MQTT flows (unchanged by any option)

- **Inbound:**
  - `rental/station/+/status`
  - `…/claim/request`
  - `…/claim/end`
  - `…/credit/ack`
  - `…/command/ack`
  - `…/session/clear`
  - `…/apps`
  - `rental/coinacceptor/+/status`
  - `…/pulse`
- **Outbound:**
  - `rental/config/{rates,pc-policy,abuse-prevention,tablet-apps,tablet-admin,update}`
  - per-station commands and credits

### Install and update facts that constrain the options

- **Installer:** Inno Setup (`server.iss`, admin). It copies the whole publish folder into `Program Files\RentalSystem\Server`. It also:
  - bundles Mosquitto and the VC++ redistributable
  - opens firewall ports **1883, 8081 and UDP 5353 with `profile=any`**
  - registers the autostart task
- **Publish:** self-contained, `PublishSingleFile`, compressed. The native WPF and SQLite DLLs stay **loose next to the exe**.
- **OTA update (Updates button):** the `OnlineUpdatePoller` republishes the GitHub `update.json` to the broker. The button downloads **only `RentalServer.exe`**, checks its SHA-256, writes `.exe.new`, and a batch file swaps it. **Only the exe ever changes over the air.** A new loose file (a native DLL, a `wwwroot` folder) never reaches shops that update with the button.
- **Autostart:** `schtasks /SC ONLOGON /RL LIMITED`, so the server runs **unelevated**. An OTA update can't add firewall rules or URL ACLs. Any new port needs one installer run.
- **Diskless:** the shop runs iCafe8 diskless. Writable state must stay in `%ProgramData%` / `%LocalAppData%`, never next to the exe.
- **Bantay** (unmerged, `bantay/week2`):
  - **Reads `rental.db` directly** (`RentalDbReader`, `SchemaGuard`), so the makeover must not change the DB schema without telling Bantay.
  - It only *adds* projects to `RentalSystem.sln`. No collision unless we restructure projects. If we do, we coordinate with Bantay first.

### The Transfer rule (must survive the redesign)

Transfer is allowed only when all of these hold:

- the source and target are **different** stations
- both are **Windows PCs**
- both are **online**
- **neither** has an active coin-claim window
- the source has **more than 0 s** of live time
- the target has **0 s** (locked / no time)
- no add-time action is in progress

Today the owner must Ctrl-click **exactly two** grid rows, and then a button elsewhere lights up. Nothing explains why it is grey. In v1.3.3 owners report it is *always* grey. **Root cause (BugFixer, v1.3.4, commit `5acb4c8`):** the rule only enabled Transfer with exactly two rows selected, so with the usual one-row selection it was always grey. The rule now lives in `RentalServer.Core/Admin/TransferTimePlanner.cs` (8 tests). **The redesign must call `TransferTimePlanner.Plan()` and not re-implement the rule.**
- **Source:** an online PC (not a tablet or phone) with time left and no open coin claim.
- **Targets:** `Plan().Targets` = online PCs with no time and no open claim. A valid two-row pair still works.

**Redesign fix (all options):** start the transfer from the source PC's action sheet: "Ilipat ang oras → pick target".

- The picker lists **only valid targets** (online, locked PCs with no claim).
- Invalid ones are hidden or show the reason.
- There is no multi-select puzzle and no unexplained grey button.
- Drag-and-drop can stay as a shortcut.

### Where each current action goes (nothing is dropped)

| Today | New home |
|---|---|
| ±30m / 1h / 2h, custom add/remove (sec/min/hr) | Unit action sheet: "Dagdag oras" / "Bawas oras" chips + custom field. Multi-select still applies to all selected |
| Clear Time | Action sheet, "I-clear ang oras" (confirm) |
| Transfer Time (header button, panel button, drag-and-drop) | Action sheet, "Ilipat ang oras" → target picker; drag-and-drop kept |
| Restart Client / Reboot PC / Shut Down PC | Action sheet, "PC" row (confirm on reboot/shutdown) |
| Shut Down Idle PCs | Dashboard header button |
| Remove Offline Stations | Dashboard "Alisin ang offline…" + Check Setup row action |
| Turn Acceptor LED Off | Health page, coin box card (rare safety action) |
| Retry (reconnect) | Status pill in the sidebar footer/header: "Reconnect" when offline |
| "…" open station details, Details expander (DB path, acceptor, sessions) | Action sheet header "Details" link; DB path → Health |
| Coin History, Transactions, Health | Sidebar pages |
| Check Setup, Edit Rates, PC & Coin Slot Policy, Tablet Apps / Import / Tablet Admin password | Sidebar pages (Rates keeps every current field: locked starter max ₱, starter time, normalize-from ₱, per-₱ time, and the ₱1/₱5/₱10/₱20 add-time table, per PC/Tablet/Phone) |
| Updates, Backup Now, Open Backups, backup status | "Backup & Updates" page (+ status in sidebar footer) |
| Version text, broker status + tooltip | Sidebar brand + footer |

New, display-only (derived from existing data, no schema change): today's sales KPI, "vs kahapon", sales per hour / per unit. These read the existing coin and event tables.

## 2. Step 0 (shared by every option): pull the engine out of the window

Move the lifecycle and rules out of `MainWindow.xaml.cs` into a UI-free `ServerHost` and view models (in `RentalServer`, or a new `RentalServer.App` project, coordinated with Bantay first):

- `ServerHost`: start/stop, MQTT, tick, backups, discovery, the OTA file server, the update poller
- `StationsViewModel`: rows, selection, live time, and `CanTransfer(source, target, out reason)`
- one command object per action (AddTime, RemoveTime, Clear, Transfer, Power, Backup, Update…)
- dialogs go through an `IDialogService` instead of `MessageBox.Show`, so any front-end can confirm

Then the UI is just a skin over view models. Members (#1), points (#8), vouchers (#9) and the game menu (#10) become new view models plus pages, not more code in a 3,000-line window. Core services, MQTT topics and the DB schema stay untouched.

- **Effort:** about 1–2 weeks, in small PRs, each one shipping the *same-looking* app.
- **Risk:** medium. Tick, backup and dispatch move, so each step gets a regression pass on a test PC.

## 3. The options

| | **A. WPF reskin** | **B. WebView2 hybrid** | **C. Local web app (browser / phone)** |
|---|---|---|---|
| What it is | Same app; new XAML styles and templates, light/dark resource dictionaries, card-grid dashboard, side nav | Same exe hosts a WebView2 control; HTML/CSS/JS UI talks to C# via a JS bridge | Server hosts an HTTP UI (ASP.NET Core or the existing `HttpListener`); owner opens it in a browser, including a phone on the LAN |
| Can it look like the mockups? | **Yes** | Yes | Yes |
| Effort after step 0 | ~2–3 weeks | ~3–4 weeks (bridge, two languages, packaging) | ~4–6 weeks (API, auth, live updates over WebSocket/SSE, plus a desktop launcher) |
| Install / OTA impact | **None**: still one exe | Needs `WebView2Loader.dll` (native) **and** the WebView2 Runtime. With the exe-only OTA, the DLL must be bundled into the exe (`IncludeNativeLibrariesForSelfExtract`) or shops must re-run the installer once. Runtime: built into Win 11, usually present on Win 10 through Edge, **must be checked on the shop server PC**. The user-data folder must move to `%LocalAppData%` (Program Files isn't writable) | ASP.NET Core makes the self-contained exe bigger, so every OTA download gets bigger. A new port needs a firewall rule, so **one installer run per shop**. Reusing `HttpListener` on 8081 avoids that, but serves the panel on a port already open to the whole LAN |
| Diskless | Same as today | WebView2 cache in `%LocalAppData%`, which needs testing on iCafe8 | Same as today plus browser state |
| Security | Same as today (local desktop) | Same | **New attack surface.** Customer phones and tablets share the LAN, and 8081 is `profile=any`. Needs a PIN login with lockout, LAN-only binding, CSRF protection, and off-by-default for writes. (Context: the broker already allows anonymous LAN connections, so this isn't the only gap. It is a new, more tempting one: "add time" from a phone.) |
| Offline robustness | Same | Same (local) | The browser tab can drop or sleep; the desktop still needs a window or tray app so the owner sees *something* when the server starts |
| Risk to production | **Lowest** | Medium (new runtime, packaging) | **Highest** (rewrite of every screen, auth, new port) |
| What changes for owners | Same app, much nicer screen | Same app, nicer screen (same as A from the owner's side) | Can also check the shop from a phone. Must remember a PIN; maybe a one-time reinstall |
| Dev speed for later features | Good after step 0 (XAML) | Good (HTML) | Good (HTML) |

### Honest notes

- **A vs B look:** owners can't tell them apart. B's gain is ours (faster styling in HTML). Its costs land on shops (runtime and packaging). The mockups are HTML, but turning them into XAML is straightforward work.
- **C's real gain is phone access, not looks.** That is useful: "how much did the shop make today, is PC-07 still running?" from home or from the counter. But most of the value is **read-only**. We can get it with a small status page later, without rewriting the main UI or exposing add-time to the Wi-Fi.
- **The whole-rewrite risk is real.** The current server is in production in a 12-PC shop. A has the smallest blast radius. Each step can ship behind the same installer and update path.

## 4. Recommendation

1. **Step 0** (engine out of the window, rules into view models). It also serves members, points, vouchers and the game menu.
2. **Option A:** WPF reskin from the approved mockups, in steps:
   1. design tokens and styles (light/dark)
   2. new shell: side nav + header with server status
   3. dashboard + unit grid + station action sheet (with the new Transfer flow)
   4. coin history page
   5. rates and settings pages
   6. Check Setup, Backup and Updates pages
3. **Later, optional, C-lite "Phone view":**
   - read-mostly (units, time left, today's sales, coin box status)
   - PIN login with lockout, off by default, LAN only
   - installed with the next full installer release, which adds a firewall rule
   - built on the same `ServerHost`

   Write actions, if any, come later after a separate security review.

No DB schema changes, no MQTT changes, and no new runtimes in A. Releases stay with BugFixer.

## 5. Decisions needed from the owner

- [ ] Option: **A** (recommended) / B / C
- [ ] Mockup direction approved, or what to change
- [ ] Phone view later: yes / no / not now

## 6. Plan for C (chosen)

### Verified on a dev PC (2026-12-03, .NET SDK 10, net8.0-windows, self-contained single-file, compressed)

| | Today (WPF only) | + ASP.NET Core (Kestrel) + pages embedded in the exe |
|---|---|---|
| Server exe size | 67.9 MB | 79.1 MB (**+11 MB per OTA download**) |
| Loose files next to the exe | the 5 WPF `*_cor3.dll` | same 5, plus `aspnetcorev2_inprocess.dll`. That's the IIS module. Kestrel doesn't need it: the test ran fine with it deleted, so we exclude it from publish |
| Pages (`wwwroot`) | n/a | embedded resources (`ManifestEmbeddedFileProvider`): **no folder to ship** |
| Runs unelevated | yes | yes: Kestrel on `127.0.0.1` needs no urlacl or admin |

**Result:** C can ship through the existing exe-only Updates button. Only *phone* access needs a new inbound firewall rule, which comes with the next full installer release.

### Phases (the shop always keeps a working UI)

1. **Step 0:** move the engine out of `MainWindow` into `ServerHost` + view models (§2). The app looks the same.
2. **Web server in-process, localhost only.** The WPF window stays the main UI. It adds:
   - a JSON API
   - live updates over server-sent events
   - embedded pages
3. **Web pages up to parity** with the table in §1: dashboard, action sheet, transfer, coin history, rates, settings, Check Setup, backup/updates, health, transactions, tablets. The owner can use both UIs during this phase.
4. **Phone access.** Off by default. It turns on only after both of these:
   - the owner enables it
   - Check Setup sees the firewall rule for the web port (added by the installer, `profile=any`)

   Until then it binds to **loopback only**. An unelevated exe listening on the LAN without a rule can trigger the Windows firewall prompt, and a "Cancel" there leaves a block rule.
5. **The WPF window shrinks** to a tray icon plus a launcher. Closing the browser never stops the server. The desktop opens the panel in:
   - an Edge `--app=` window when Edge exists
   - otherwise the default browser (some iCafe8 images and this dev PC have no Edge)

**Effort:** step 0 1–2 weeks; web UI to parity 4–6 weeks; phone access with pairing and security 1–2 weeks. **About 7–10 weeks in total,** in small PRs.

### Security (phone *management* means writes over the shop LAN)

- **Plain HTTP on shared Wi-Fi.** Customers know the Wi-Fi password, so traffic can be sniffed. Mitigations:
  - **Pair each phone** by scanning a QR code shown on the server screen. Each phone gets a long random token, has a name, appears in a device list and can be revoked.
  - **Owner PIN as a second factor**, with lockout (5 wrong attempts = 15 min).
  - Short sessions.
  - **Every phone action is logged with the device name** in the event log / Transactions.
- **Localhost is still an attack surface.** Any web page in a browser on the server PC can try to POST to `localhost` (CSRF) or reach it through DNS rebinding. Every request goes through:
  - a Host header allow-list
  - an Origin check
  - a custom header and anti-forgery token on every write
  - `SameSite=Strict`, `HttpOnly` cookies
- **What a phone may do** (owner chooses on the "Phone access" page). Suggested defaults:
  - add / remove / transfer / clear time: **on**
  - restart client: on
  - reboot / shut down PCs: **off** (toggle)
  - rates, settings, updates, backup restore, phone access itself: **desktop only**
- The broker's anonymous LAN access is unchanged, and it's out of scope for this change.

### Constraints carried over

- No DB schema change without telling Bantay (it reads `rental.db` directly).
- No MQTT topic changes.
- The installer, the OTA exe swap and diskless behaviour stay working at every phase.
- Writable state stays in `%ProgramData%` / `%LocalAppData%`.
- Putting the web code inside `RentalServer` / `RentalServer.Core` doesn't touch the `.sln`. A separate `RentalServer.Web` project would, so coordinate with Bantay first.
