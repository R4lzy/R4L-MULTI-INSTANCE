# R4L Multi Instance

Free, local Roblox multi-instance manager for Windows. Save your Roblox accounts once, then launch several of them at the same time, each signed in as its own account.

No server, no telemetry, no account data leaving your PC. The only network calls the app makes are to Roblox's own public API endpoints, to verify cookies, fetch avatars, and get one-time login tickets.

## Status

Phase 1 (local account vault) and Phase 2 (multi-instance launching) are done.

- [x] Save accounts by pasting a `.ROBLOSECURITY` cookie
- [x] Verify cookies against Roblox and pull username, display name, and headshot
- [x] Encrypt cookies at rest with Windows DPAPI (CurrentUser scope)
- [x] Refresh an existing account by adding its cookie again (no duplicates)
- [x] Update an account's cookie after checking it belongs to the same Roblox user
- [x] Remove an account and its cached avatar
- [x] Search accounts by display name, username, note, or user ID
- [x] Launch a saved account to the Roblox Home screen with one click
- [x] Run several accounts side by side, one Roblox instance per saved account
- [x] Per-account `Launch` / `Launching...` / `Running` state that clears when the Roblox window closes
- [x] Use the official Roblox Player, or the bootstrapper registered as your `roblox-player` handler (Bloxstrap, Fishstrap, Froststrap, Voidstrap)
- [ ] Join a specific game or server from the app (next; see [docs/PLAN.md](docs/PLAN.md))

## Requirements

- Windows 10 or 11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download) to build from source
- Roblox Player installed from [roblox.com](https://www.roblox.com). The Microsoft Store version can't be started with a `roblox-player:` link, so it isn't supported.

## Build, run, test

```powershell
# build everything
dotnet build R4L.MultiInstance.slnx -c Release

# run the app
dotnet run --project src/R4L.MultiInstance -c Release
```

The built app is at `src\R4L.MultiInstance\bin\Release\net10.0-windows\R4L.MultiInstance.exe`.

```powershell
# run the test suite (50 tests, no NuGet packages)
dotnet run --project tests/R4L.MultiInstance.Tests -c Release
```

## Adding an account

1. Log in at [roblox.com](https://www.roblox.com) in your browser.
2. Press F12, open the **Application** tab, expand **Cookies** -> `https://www.roblox.com`, and copy the **Value** of `.ROBLOSECURITY`.
3. In R4L Multi Instance, click **Add Account**, paste the value, optionally add a note, then click **Verify and add**.

The app checks the cookie with `https://users.roblox.com/v1/users/authenticated`, fetches the account's headshot, and saves the account. A full `Cookie: .ROBLOSECURITY=...` header copied from another tool also works; the app extracts the value.

## Launching Roblox

1. If Roblox is already open (including its tray icon), close it completely first. The app does not take over a Roblox session that is already running; if one is open, **Launch** shows *"Roblox is already running. Close Roblox (including its tray icon), then click Launch again."* You only need to do this once, before the first launch from the app.
2. Click **Launch** on a saved account. The app asks Roblox for a one-time login ticket for that account, then starts your Roblox client directly with a `roblox-player:` launch URI. The account opens on the Roblox Home screen.
3. The row shows **Launching...** while the ticket is requested, then **Running** while that Roblox window is open. Hover the row to see when the account was added, last verified, and last used.
4. Click **Launch** on more accounts to run them side by side. Each saved account can have one running instance at a time; close that account's window before launching it again.
5. When you close a Roblox window, its row goes back to **Launch**. Closing R4L Multi Instance leaves your running Roblox windows alone.

What happens behind the scenes:

- **Single-instance bypass.** Roblox Player normally refuses to start when another instance is running because of a named event (`ROBLOX_singletonEvent`). Once the first launch gets past the checks, the app holds a never-owned mutex with that name until you close it, so Roblox's own check fails and each launch becomes an extra instance. This is the same trick RoALT uses.
- **Shared login files (off by default).** Holding `%LOCALAPPDATA%\Roblox\LocalStorage\RobloxCookies.dat` and `appStorage.json` open read-only with no sharing makes the Roblox client fail to load its auth token, so every instance fell back to the same shared login (all instances looked like the same account). By default the app leaves Roblox's login files alone; each client signs in via the ticket of its own launch. Set `SharedFilePaths` to hold them open (`OpenOrCreate`, read-only, `FileShare.None`) if you want the old behavior. The locks are released as soon as the last of those Roblox windows closes, and when you close the app.
- **Client detection.** The app starts whatever Windows uses for `roblox-player:` links: a third-party bootstrapper if one is registered, otherwise Roblox's own registered player, otherwise the newest player under `%LOCALAPPDATA%\Roblox\Versions`. Bootstrappers get their own arguments before the launch URI, the same way a browser passes them. Microsoft Store installs are skipped.
- **Login tickets.** The ticket is fetched from `auth.roblox.com` with the decrypted cookie, used once in the launch URI, and never written to disk or logged. Roblox's client consumes it.

If a launch fails, the row returns to **Launch** and a toast explains what went wrong: cookie rejected (update the cookie for that account), rate limit or network trouble, Roblox already running, locked files, or no supported Roblox install found.

## Where your data lives

Everything is stored in `%APPDATA%\R4L Multi Instance\`:

| File | Contents |
| --- | --- |
| `accounts.json` | Account metadata (user ID, username, display name, note, timestamps) and DPAPI-encrypted cookies. Never contains a plaintext cookie. |
| `accounts.json.bak` | Copy of the previous `accounts.json`, written before each save. |
| `avatars\<userId>.png` | Cached Roblox headshots. |

Writes go to a temp file first and then replace `accounts.json`, so a crash mid-save cannot leave a half-written vault. If `accounts.json` is ever corrupted, the app shows the error with the file path, leaves the file untouched, and lets you retry or open the data folder (where `.bak` is waiting).

## Security notes

- Your `.ROBLOSECURITY` cookie is equivalent to your password while it is valid. Do not share it, and only paste it into software you trust.
- Cookies are encrypted with Windows DPAPI under the current Windows user. They cannot be decrypted by another Windows user or on another PC. Copying `accounts.json` to another machine keeps account names and notes readable, but the cookies will not decrypt.
- Removing an account deletes its saved cookie and cached avatar from this PC. If you think a cookie was exposed somewhere else, also log out on roblox.com ("Log out of all sessions") and add the account again with a fresh cookie.
- Login tickets are one-time secrets issued by `auth.roblox.com`. They only exist in memory and in the command line of the Roblox client the app starts; the launch URI carries the ticket, and the app never displays, logs, or stores either one. The cookie itself is never put on a command line.
- The app makes no network calls other than to `users.roblox.com`, `thumbnails.roblox.com`, and `auth.roblox.com` (plus the Roblox CDN URL returned for an avatar).

## Known limitations

- Launching opens the Roblox Home screen; joining a specific game or server is not built yet.
- Roblox must be closed before the first launch from the app; the app won't take over an already-running Roblox.
- One running instance per saved account.
- Microsoft Store installs of Roblox are not supported.

## Project layout

```
R4L.MultiInstance.slnx
src/
  R4L.MultiInstance.Core/        class library, no UI
    Errors.cs
    Models.cs
    Launch/
      LaunchUriBuilder.cs        builds the roblox-player: URI from a ticket
      PlayerLocator.cs           finds the Roblox client / bootstrapper via the registry and Versions folders
      RobloxLaunchService.cs     per-account launch pipeline and running-instance tracking
      RobloxProcess.cs           starts the client executable and wraps the process
      RobloxSharedFileLock.cs    optional; holds RobloxCookies.dat and appStorage.json while instances start or run
      RobloxSingletonLock.cs     blocks Roblox's single-instance event
    Roblox/
      CookieParser.cs            extracts and normalizes the cookie value
      IRobloxApi.cs
      RobloxApiClient.cs         authenticated user, avatar, and login ticket lookups
    Security/
      CookieProtector.cs         DPAPI CryptProtectData / CryptUnprotectData
    Services/
      AccountService.cs          add / refresh / update / remove accounts, mark used
    Storage/
      AccountStore.cs            accounts.json read/write with backup
  R4L.MultiInstance/             WPF app
    Assets/r4l-logo.png          R4L favicon: header logo and window icon
    Assets/r4l.ico               Windows exe icon (16-256 px, generated from the favicon)
    MainWindow.xaml(.cs)
    Themes/R4LTheme.xaml         pure black-and-white theme, icons, and control styles
    ViewModels/AccountRow.cs     row data and launch state
tests/
  R4L.MultiInstance.Tests/       console test runner
docs/
  PLAN.md                        roadmap and notes for the next phases
```

## Development helpers

- `R4L_MI_DATA_DIR` overrides the data folder, so experiments never touch your real vault:

  ```powershell
  $env:R4L_MI_DATA_DIR = "$env:TEMP\r4l-mi-demo"
  dotnet run --project src/R4L.MultiInstance -c Release
  ```

- Seed a demo vault with three accounts (real avatars, placeholder cookies):

  ```powershell
  dotnet run --project tests/R4L.MultiInstance.Tests -c Release -- --seed "$env:TEMP\r4l-mi-demo"
  ```

  The placeholder cookies are rejected by Roblox, so clicking **Launch** on a seeded account (with Roblox closed) exercises the "cookie rejected" error path without risking a real account.

## Roadmap

See [docs/PLAN.md](docs/PLAN.md). Next up is Phase 3: joining a specific game or server from the saved accounts.
