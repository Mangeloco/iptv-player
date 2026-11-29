# IPTV Player — Claude Code project notes

**Personal project for Loco. NOT tied to either business** (not Loco's Shisha Cafe, not Zezo/YAZ Group).
A lightweight native Windows IPTV player for Loco's MegaOTT (Xtream Codes) line, built because every
off-the-shelf player was expensive, buggy or laggy.

## At a glance
- GitHub: `git@github.com:Mangeloco/iptv-player.git` (private, branch `main`). Nested `.git` inside the OpenClaw workspace.
- Distribution: GitHub Releases (Setup .exe + portable zip + `SHA256SUMS.txt`). No web deploy / no Vercel.
- Current version: `<Version>` in `IptvPlayer.csproj` (2.1.0, tag `v2.1.0` at time of writing).
- Loco runs it on HIS OWN PC — the gateway host (where the workspace lives) is not his desktop.

## Stack
- .NET 8 WPF (`net8.0-windows`), C#
- LibVLCSharp + LibVLCSharp.WPF 3.9.1, VideoLAN.LibVLC.Windows 3.0.21 (playback, hardware-accelerated)
- Newtonsoft.Json; System.Security.Cryptography.ProtectedData (DPAPI)
- Xtream Codes `player_api.php` (categories/streams) and `xmltv.php` (one bulk guide fetch per session, NOT per-channel `get_short_epg` polling)

## Key files
- `MainWindow.xaml/.cs` — login, 3-pane browse, player, stats panel, fullscreen
- `App.xaml` — dark theme resources
- `Services/XtreamClient.cs`, `EpgService.cs`, `ProfileStore.cs`, `SettingsStore.cs`, `KeyboardHook.cs`
- `Models/Models.cs`, `Converters/Converters.cs`, `Views/SeriesEpisodesWindow`
- `installer/IptvPlayer.iss` (Inno Setup 6), `installer/make_icon.ps1` -> `app.ico`
- `.github/workflows/release.yml` — release pipeline (windows-latest)
- `scripts/release.ps1` (bump version, commit, tag, push), `scripts/watch_release.py` (poll Actions run + list assets),
  `scripts/deploy.py` / `api.py` / `verify_repo.py` (GitHub API toolkit copied from the zezo deploy toolkit)
- `test/mock_xtream.py` (fake Xtream panel + looping `test/test.ts`), `test/drive_ui.ps1` (UI Automation smoke test)

## Cut resilience (v2.2, 2026-11-29)
- Live MPEG-TS plays through `Services/StreamRelay.cs` (local 127.0.0.1 TcpListener relay). Pieces: `RelaySession`
  (provider connection, stall/drop/slow detection, reconnect + backup-server rotation, one upstream at a time),
  `TsAligner` (188-byte packet framing), `TsRetimer` (keyframe gate + PCR/PTS/DTS offset so reconnects are seamless,
  PCR-vs-wallclock lag = slow-delivery detector). Design + measured results: README "How provider cuts are handled".
- `MainWindow.LiveWatchdog` (1 s, from StatsTick): asks the relay for a fresh connection when the picture freezes 4 s
  or VLC starves, restarts the player at 12 s frozen. Guards that matter (each was a real false-positive bug):
  `_hasPlayed` = first frame actually rendered (VLC's Playing event fires before its cache fills), `settling` window
  of buffer+5 s after any (re)start, relay refuses forced reconnects on a connection younger than 10 s.
- Error/end come from each `Media.StateChanged` with an identity check, not player-level events (late "ended" of the
  previous channel must not reconnect the new one).
- Settings: `BufferMs` (default 5000, Buffer button cycles 2/5/8/12/20 s), `UseRelay` (default true). Profiles:
  `BackupServers`. Log: `%AppData%\IptvPlayer\logs\` via `Services/Log.cs` — use `Log.SafeUrl`, never log raw URLs (creds in path).
- Not yet exercised against the real MegaOTT line, HLS fallback path, VOD resume and backup rotation are untested
  (mock has no VOD/HLS/second server).

## User data / secrets
- Saved lines: `%AppData%\IptvPlayer\profiles.json` (password DPAPI-encrypted, CurrentUser scope). Settings: `%AppData%\IptvPlayer\settings.json`.
- Never commit profiles/settings json, test media, screenshots, `publish/`, or `*.zip` (Loco keeps a ~90 MB `publish.zip` in the folder). `.gitignore` already covers these.
- `scripts/_deploy.local.json` is local deploy config — do not commit or print it. GitHub token comes from env (`GITHUB_PAT`).

## Build / run / test
```powershell
dotnet run                                                     # from repo root
dotnet publish -c Release -r win-x64 --self-contained false -o publish   # -> publish\IptvPlayer.exe
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DAppVersion=X.Y.Z installer\IptvPlayer.iss   # -> installer\Output\
python test\mock_xtream.py ; powershell -File test\drive_ui.ps1   # test without a real line
python test\mock_xtream.py 8089 --chaos drop,stall,slow --seed 7 ; powershell -File test\soak.ps1 -Seconds 180   # cut-resilience soak
# Claude Code runs in session 0 (CloudCLI service): UIA can't see windows there -> run test scripts via an
# interactive scheduled task (LogonType Interactive, user Administrator), output redirected to a file.
```
- .NET 8 SDK on the gateway host is user-local at `%LOCALAPPDATA%\Microsoft\dotnet`.
- Desktop shortcut `C:\Users\Public\Desktop\IPTV Player.lnk` -> `publish\IptvPlayer.exe`.

## Release flow
- Standing rule (Loco, 2026-10-04): every change gets committed and pushed to GitHub in the same session.
- User-visible feature/fix batches also get a release:
  `powershell -File scripts\release.ps1 -Version X.Y.Z -Message "..."` -> tag -> Actions builds installer + portable zip +
  SHA256SUMS, smoke-tests silent install/launch/uninstall, publishes the GitHub Release. Verify with
  `python scripts\watch_release.py vX.Y.Z`.
- `workflow_dispatch` runs upload artifacts only (no Release).

## Gotchas / lessons
- Egress proxy: on the gateway host HTTP_PROXY/HTTPS_PROXY may be set and do not allowlist api.nuget.org -> NU1301 on restore.
  Clear `HTTP_PROXY`/`HTTPS_PROXY` (and lowercase variants) before dotnet/nuget commands and before launching the app for tests
  (otherwise its HttpClient "can't reach server"). `watch_release.py` by contrast needed the proxy present.
- Git push over SSH used `GIT_SSH_COMMAND` with key `id_ed25519_github`. In PowerShell 5.1 push prints red stderr / exit 1 even
  on success — read for the `main -> main` line.
- LibVLCSharp.WPF renders VideoView content in a separate layered transparent window: fully transparent pixels are click-through
  and keys go to the video HWND. Hence overlay Background `#01000000`, the WH_KEYBOARD_LL hook in `Services/KeyboardHook.cs`
  (acts only when our process is foreground), and cursor visibility driven by polling GetCursorPos (150 ms) instead of MouseMove.
- UI Automation: WPF `Border` has no automation peer — probe Buttons/TextBlocks + `IsOffscreen`.
- Inno Setup: .NET Desktop Runtime detection must read HKLM32 (`WOW6432Node\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App`); HKLM64 is empty.
  Silent test: `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=`; uninstall `unins000.exe /VERYSILENT`.
- Screenshots via PrintWindow crop at 125% DPI and miss the VLC surface/overlay.
- Historical OpenClaw issue (not applicable to Claude Code): OpenClaw's write tool redacted credential-looking code to `***`;
  if you see `***` in source, it is corruption from that era — fix it.

## Open items / not built yet
- Catch-up/timeshift (`tv_archive` flag is read but unused), favorites, system tray / start-on-boot,
  in-app profile manager / switching while connected, in-app update check, code signing (SmartScreen warns).
