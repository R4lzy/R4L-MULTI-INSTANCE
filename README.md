# R4L Multi Instance

Free, local Roblox multi-instance manager for Windows. Save your Roblox accounts once; launching several instances from this app is the next milestone.

No server, no telemetry, no account data leaving your PC. The only network calls the app makes are to Roblox's own public API endpoints, to verify cookies and fetch avatars.

## Status

Phase 1 is done: the local account vault.

- [x] Save accounts by pasting a `.ROBLOSECURITY` cookie
- [x] Verify cookies against Roblox and pull username, display name, and headshot
- [x] Encrypt cookies at rest with Windows DPAPI (CurrentUser scope)
- [x] Refresh an existing account by adding its cookie again (no duplicates)
- [x] Update an account's cookie after checking it belongs to the same Roblox user
- [x] Remove an account and its cached avatar
- [x] Search accounts by display name, username, note, or user ID
- [ ] Launch multiple Roblox instances at once (next; see [docs/PLAN.md](docs/PLAN.md))
- [ ] Join a specific game or server from the app

## Requirements

- Windows 10 or 11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download) to build from source

## Build, run, test

```powershell
# build everything
dotnet build R4L.MultiInstance.slnx -c Release

# run the app
dotnet run --project src/R4L.MultiInstance -c Release
```

The built app is at `src\R4L.MultiInstance\bin\Release\net10.0-windows\R4L.MultiInstance.exe`.

```powershell
# run the test suite (22 tests, no NuGet packages)
dotnet run --project tests/R4L.MultiInstance.Tests -c Release
```

## Adding an account

1. Log in at [roblox.com](https://www.roblox.com) in your browser.
2. Press F12, open the **Application** tab, expand **Cookies** -> `https://www.roblox.com`, and copy the **Value** of `.ROBLOSECURITY`.
3. In R4L Multi Instance, click **Add account**, paste the value, optionally add a note, then click **Verify and add**.

The app checks the cookie with `https://users.roblox.com/v1/users/authenticated`, fetches the account's headshot, and saves the account. A full `Cookie: .ROBLOSECURITY=...` header copied from another tool also works; the app extracts the value.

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
- The app makes no network calls other than to `users.roblox.com` and `thumbnails.roblox.com` (and the Roblox CDN URL returned for an avatar).

## Project layout

```
R4L.MultiInstance.slnx
src/
  R4L.MultiInstance.Core/        class library, no UI
    Errors.cs
    Models.cs
    Roblox/
      CookieParser.cs            extracts and normalizes the cookie value
      IRobloxApi.cs
      RobloxApiClient.cs         authenticated user and avatar lookups
    Security/
      CookieProtector.cs         DPAPI CryptProtectData / CryptUnprotectData
    Services/
      AccountService.cs          add / refresh / update / remove accounts
    Storage/
      AccountStore.cs            accounts.json read/write with backup
  R4L.MultiInstance/             WPF app
    MainWindow.xaml(.cs)
    Themes/R4LTheme.xaml         dark monochrome theme
    ViewModels/AccountRow.cs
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

- Seed a demo vault with three accounts (real avatars, placeholder cookies that Roblox would reject if launched):

  ```powershell
  dotnet run --project tests/R4L.MultiInstance.Tests -c Release -- --seed "$env:TEMP\r4l-mi-demo"
  ```

## Roadmap

See [docs/PLAN.md](docs/PLAN.md). Next up is Phase 2: launching multiple Roblox instances from the saved accounts.
