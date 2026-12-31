# R4L Multi Instance - plan

Design notes and the phase breakdown. Phase 1 is built. The technical notes for later phases are things to verify against the current Roblox Player before building UI around them.

## Ground rules

- Local only. No backend, no telemetry, no analytics. Direct calls to Roblox's own public endpoints only.
- Plaintext cookies never touch disk, logs, or URLs. Decrypt only in memory at the moment an account is used, and zero the buffer when done.
- One Win32 process, C# on .NET 10, no NuGet dependencies so far (DPAPI, HTTP, and JSON come from the BCL).
- Dark monochrome UI in the R4L palette (`#04050A` background, `#0A0D16` surfaces, `#5B7CFF` accent used only on primary actions).

## Phase 1 - Local account vault (done)

What ships in this repo now:

- `CookieParser` accepts a raw value or a full `Cookie` header and normalizes it.
- `RobloxApiClient` verifies the cookie with `GET https://users.roblox.com/v1/users/authenticated` and fetches a 150x150 headshot via `thumbnails.roblox.com`.
- `CookieProtector` encrypts with DPAPI (CurrentUser scope, app-specific entropy). Nothing is written in plaintext.
- `AccountStore` stores `accounts.json` (schema version 1) with atomic temp-file writes and an `accounts.json.bak` copy of the previous save.
- `AccountService` handles add (refreshes on duplicate Roblox user ID), update cookie (rejects a cookie belonging to a different user), and remove (also deletes the cached avatar). In-memory state rolls back if a save fails.
- WPF UI: single window, account list with avatars, search, add/update dialogs, remove confirmation, loading/error/empty/no-results states, toasts.
- 22 tests in a dependency-free console runner.

Intentionally not in Phase 1: launching Roblox, automatic cookie refresh, importing cookies from browsers.

## Phase 2 - Launch multiple Roblox instances (next)

Goal: pick a saved account, click Launch, and get a Roblox Player window signed in as that account, even when another instance is already running.

Open questions to answer first by inspecting the installed player and the existing `MultipleRobloxInstances.exe` on the desktop. Do not bundle third-party binaries without checking their license; reimplement the behavior if needed.

1. **Singleton lock.** Roblox Player normally refuses to start a second instance. Find what it holds (named mutex, event, window class) in the installed `RobloxPlayerBeta.exe`, confirm the bypass works on the current version, and reimplement it natively.
2. **Per-account sign-in.** Launch through the `roblox-player:` protocol with an authentication ticket:
   - `POST https://auth.roblox.com/v1/authentication-ticket` with the account cookie and an `X-CSRF-TOKEN` taken from the 403 response to a probe request.
   - Pass the ticket through the `roblox-player:1+launchmode:play+gameinfo:<ticket>+launchtime:<ms>+placelauncherurl:<url>+...` URI, or the command line the launcher hands to `RobloxPlayerBeta.exe`.
   - Verify the exact token set against the current player version before building UI around it.
3. **Install detection.** Find the newest `%LOCALAPPDATA%\Roblox\Versions\version-*\RobloxPlayerBeta.exe`. Handle "player not installed" and self-updates that change the folder name.
4. **Process tracking.** Record PID and start time per launch, show a "Running" state per account, and clear it when the window closes. Do not persist PIDs across restarts.
5. **Failures.** Expired cookie (401/403 from the ticket endpoint) asks the user to update the cookie. Also cover network failures and a missing player.

Update `LastUsedAtUtc` when an account is launched; the field already exists in `accounts.json`.

## Phase 3 - Join a game

- Accept `roblox://` links and `roblox.com/games/<placeId>/...` URLs and offer "Join with account" for one or several saved accounts.
- Pass `placeId`, `gameInstanceId` (job ID), and launch data through the same ticket and launch pipeline.
- Optional: a per-account default game.

## Phase 4 - Packaging and release

- Single-file self-contained publish:
  `dotnet publish src/R4L.MultiInstance -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true`
- App icon and version info. A GitHub Actions workflow that builds, runs the tests, and attaches the exe/zip to a release.
- Pick a license before the repo goes public.
- README screenshots: empty state, account list, add dialog.
