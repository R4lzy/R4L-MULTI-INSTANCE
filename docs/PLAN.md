# R4L Multi Instance - plan

Design notes and the phase breakdown. Phases 1 and 2 are built. The technical notes for later phases are things to verify against the current Roblox Player before building UI around them.

## Ground rules

- Local only. No backend, no telemetry, no analytics. Direct calls to Roblox's own public endpoints only.
- Plaintext cookies never touch disk, logs, or URLs. Decrypt only in memory at the moment an account is used.
- One Win32 process, C# on .NET 10, no NuGet dependencies so far (DPAPI, HTTP, and JSON come from the BCL).
- Pure black-and-white monochrome UI (`#0A0A0C` background, `#121214` panels and inputs, `#1E1E22` cards, `#FFFFFF` text, `#71717A` / `#A1A1AA` muted grays; white primary buttons with dark text; no color accents or gradients, including dialogs, toasts, error boxes, scrollbars, and focus rings). App, window, and header logo come from the R4L favicon (`src/R4L.MultiInstance/Assets/r4l-logo.png` and the generated `r4l.ico`).

## Phase 1 - Local account vault (done)

What shipped:

- `CookieParser` accepts a raw value or a full `Cookie` header and normalizes it.
- `RobloxApiClient` verifies the cookie with `GET https://users.roblox.com/v1/users/authenticated` and fetches a 150x150 headshot via `thumbnails.roblox.com`.
- `CookieProtector` encrypts with DPAPI (CurrentUser scope, app-specific entropy). Nothing is written in plaintext.
- `AccountStore` stores `accounts.json` (schema version 1) with atomic temp-file writes and an `accounts.json.bak` copy of the previous save.
- `AccountService` handles add (refreshes on duplicate Roblox user ID), update cookie (rejects a cookie belonging to a different user), and remove (also deletes the cached avatar). In-memory state rolls back if a save fails.
- WPF UI: single window, account list with avatars, search, add/update dialogs, remove confirmation, loading/error/empty/no-results states, toasts.
- 22 tests in a dependency-free console runner.

Intentionally not in Phase 1: launching Roblox, automatic cookie refresh, importing cookies from browsers.

## Phase 2 - Launch multiple Roblox instances (done)

Goal: pick a saved account, click Launch, and get a Roblox Player window signed in as that account, even when another instance is already running.

What shipped:

1. **Singleton lock** (`RobloxSingletonLock`). Roblox's client creates a named event, `ROBLOX_singletonEvent`, when it starts; when another object already holds that name, the client's `CreateEventW` fails and it keeps running as an extra instance. The app creates a never-owned mutex with that exact name (the same trick RoALT uses) once the first launch gets past the checks, and keeps it until the app closes; the handle is only closed on dispose, never released as a mutex.
   - An existing event with the name means Roblox is already running: the app reports `RobloxAlreadyRunning` and does not take over.
   - An existing mutex (e.g. held by an elevated tool), semaphore, waitable timer, or file mapping with the name is accepted as-is because it blocks Roblox the same way.
   - Access denied is reported as `LockElevated`; anything else as `LockUnavailable`.
2. **Per-account sign-in** (`RobloxApiClient.GetAuthenticationTicketAsync`):
   - `GET https://auth.roblox.com/v1/client-assertion/` with the cookie, `Referer: https://www.roblox.com/`, and `Origin: https://www.roblox.com`. If it succeeds with a JSON object body of at most 8 KB, that body is sent verbatim as the ticket request body; otherwise the body is `{}` (Roblox treats the assertion as optional).
   - `POST https://auth.roblox.com/v1/authentication-ticket/` with `Content-Type: application/json` (no charset), the same cookie, `Referer`, and `Origin`.
   - A CSRF challenge (403 with `x-csrf-token` and without `rblx-challenge-id`) is retried once with `X-CSRF-TOKEN`. A `rblx-challenge-id` response means Roblox wants interactive verification, so there is no retry and it surfaces as an invalid cookie.
   - The ticket is read from the `rbx-authentication-ticket` response header.
   - Failure mapping: 401/403 → `InvalidCookie`, 429 → `RateLimited`, timeout/network error → `Network`, missing ticket → `BadResponse`, other non-2xx → `HttpError`. Error messages never echo the cookie or ticket.
   - `LaunchUriBuilder` builds `roblox-player:1+launchmode:play+gameinfo:<encodeURIComponent(ticket)>+launchtime:<unix ms>+browsertrackerid:<16-digit id>+robloxLocale:en_us+gameLocale:en_us`, which opens the Home screen (no place).
3. **Install detection** (`PlayerLocator`): third-party `roblox-player` handler (a bootstrapper other than RoALT) → official registry `clientExe` that is a real player outside a bootstrapper folder → newest official player under the Versions folders → any registered `clientExe` → Roblox's own registered handler → the registered `version` name inside any Versions folder → newest player anywhere. Microsoft Store (`WindowsApps`) paths are excluded everywhere; bootstrapper `Versions` folders (Bloxstrap, Fishstrap, Froststrap, Voidstrap) are skipped for the official choice. A `RobloxPlayerLauncher.exe` / `RobloxPlayerInstaller.exe` handler resolves to the sibling `RobloxPlayerBeta.exe` when present. Bootstrapper handler arguments before `%1` are forwarded before the launch URI; the client is started directly (`UseShellExecute = false`), not through the shell or protocol handler.
4. **Shared login files** (`RobloxSharedFileLock`). Off by default: holding `RobloxCookies.dat` and `appStorage.json` under `%LOCALAPPDATA%\Roblox\LocalStorage` open with `FileShare.None` makes the Roblox client fail to load its auth token, so every instance fell back to the same shared login (all instances looked like the same account). By default the app leaves Roblox's login files alone; each client signs in via the ticket of its own launch. Set `SharedFilePaths` to hold them open (`OpenOrCreate`, read-only, `FileShare.None`) if you want the old behavior, which stops Roblox error 773 when several clients save the same cookie file at once. It never truncates existing data, creates missing files, and is released as soon as the last launched client exits or a launch fails, so a normal Roblox launch works again afterwards. The singleton lock stays held until the app closes.
5. **Launch and tracking** (`RobloxLaunchService`, `RobloxProcessStarter`). Launches are serialized with a semaphore; an account already running (or launching) is rejected with `AccountAlreadyRunning`; the client process is wrapped in `IRobloxProcess` and monitored with `WaitForExitAsync`. On exit, tracking is cleared and `InstanceExited` is raised; the file locks are released when the last instance exits. On a successful start, `AccountService.MarkUsed` stamps `LastUsedAtUtc` in the vault (a failed save does not fail the launch). Nothing is persisted across restarts. Closing the app disposes the handles and locks but leaves Roblox running. The ticket and launch URI are never logged or persisted.
6. **Failures**: `PlayerNotInstalled`, `RobloxAlreadyRunning`, `LockElevated`, `LockUnavailable`, `AccountAlreadyRunning`, `PlayerStartFailed`, plus ticket API errors (`InvalidCookie`, `RateLimited`, `Network`, `HttpError`, `BadResponse`), each mapped to a clear toast.
7. **UI**: per-row primary **Launch** button (`Launch` / `Launching...` / `Running`, disabled while busy), header subtitle "Local account vault · Multi-instance launcher", row tooltip now includes the last used time, error toasts stay 9 s (6 s for normal toasts), app version 0.2.0.

Verification:

- 26 new tests (48 total) cover ticket request/CSRF/fallback/failure mapping, URI encoding, locator helpers, the singleton lock, the shared file locks, and launch-service scenarios against a fake Roblox API and fake process starter.
- Live against Roblox: a fake cookie gets 401 from `auth.roblox.com/v1/client-assertion/` and the ticket method surfaces `InvalidCookie`; with the real Roblox client running, Launch surfaces `RobloxAlreadyRunning` (toast shown for 9 s) and leaves the vault, Roblox's files, and the running Roblox process untouched.
- Not verified live during development (no valid cookie was available): a successful ticket exchange and real multi-instance launch, real `RobloxPlayerBeta.exe` exit tracking, bootstrapper argument forwarding with a real bootstrapper, the elevated-lock branch, and the shared-file-lock error against a live Roblox client. Check these first when testing with a real account.

Known limitations: Home screen launches only (no game join yet), no takeover of an already-running Roblox, one running instance per saved account, Microsoft Store Roblox unsupported.

## UI refresh (done)

- New pure monochrome theme (`R4LTheme.xaml`): `#0A0A0C` window, `#121214` panels and inputs, `#1E1E22` cards, `#FFFFFF` text, `#71717A` / `#A1A1AA` muted grays, 1 px borders, shared `FocusVisualStyle`, monochrome scrollbars, tooltips, error boxes, toasts, and dialogs. No color accents or gradients.
- R4L favicon as the app icon (`Assets/r4l.ico`, multi-size PNG-compressed ICO), window icon, and header logo (`Assets/r4l-logo.png`).
- Header with logo, "Multi Instance" title, subtitle, and white `+ Add Account` button. Search row with magnifier icon and placeholder "Search by name, username, note, or ID..." plus the account count on the right.
- Account cards: 50 px circular avatar with ring, bold display name and muted `@username`, `ID <id>  •  <note>` line, white pill `Launch` button with play icon (`Launch` / `Launching...` / `Running`), dark outline `Update Cookie` (refresh icon) and `Remove` (trash icon) buttons. Buttons keep accessible names for UI Automation and screen readers.
- Footer with padlock icon, "Local only. Cookies are encrypted with Windows DPAPI. Data: ..." and an `Open data folder` link with folder icon.
- Dialogs and confirm card restyled (charcoal panels with drop shadow, white primary buttons, outline secondary buttons, monochrome error boxes); `Remove account` is now a white primary button. Empty, no-results, loading, and read-error states restyled to match.

## Phase 3 - Join a game (next)

- Accept `roblox://` links and `roblox.com/games/<placeId>/...` URLs and offer "Join with account" for one or several saved accounts.
- Pass `placeId`, `gameInstanceId` (job ID), and launch data through the same ticket and `LaunchUriBuilder` pipeline (add the place tokens the current player expects; verify them against the installed client).
- Optional: a per-account default game.

## Phase 4 - Packaging and release

- Single-file self-contained publish:
  `dotnet publish src/R4L.MultiInstance -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true`
- Version info (`Version`, `Product`, `Description`) and the R4L app icon are already in the csproj (`ApplicationIcon`). A GitHub Actions workflow that builds, runs the tests, and attaches the exe/zip to a release.
- Pick a license before the repo goes public.
- README screenshots: empty state, account list, add dialog.
