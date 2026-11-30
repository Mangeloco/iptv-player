# Loco's IPTV Player (repo: iptv-player) — Claude Code project notes

Renamed from "IPTV Player" in v2.3.2 (display name only). Unchanged on purpose: exe `IptvPlayer.exe`, assembly/namespace,
`%AppData%\IptvPlayer` (saved lines/settings/logs), release asset names `IptvPlayer-Setup-X.exe` / `IptvPlayer-X-portable-win-x64.zip`
(the updater matches them), installer AppId. Fresh installs go to `C:\Program Files\Loco's IPTV Player`; upgrades keep
their old `C:\Program Files\IPTV Player` folder; the installer deletes the old-name shortcuts / Start menu group.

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

## v2.3 (2026-11-29): backup feeds, in-app updates, VOD fix
- Real line facts (MegaOTT): **max_connections = 1** — every stream test kicks the cafe TV;
  check `active_cons` (player_api user_info) first. 3121 live channels, 110 with backups named `NAME [BK]`, `NAME [BK1]`
  in the same category (Bein: category 51 "AR | BEIN SPORTS", Bein 01 HD = 7866 / [BK] 4011 / [BK1] 2100). Feeds share
  PIDs (0x100 H.264, 0x101 AAC, PMT 4096) but differ in fps (25/50) and audio rate (44.1/48k) — stitching still seamless.
  VOD: `/movie/` 302-redirects to a token URL (reusable, survives seeking); no User-Agent = connection reset; some
  titles 403 permanently; occasional transient 406.
- "Movies/series start loading then Ended" = VLC reports **Ended** (not Error) when the provider refuses the open
  (406/403/busy). Old code took Ended with unknown length as a real end. Now `OnStreamDropped` → `DiagnoseAndReopenVodAsync`
  (StreamProbe + `GetConnectionsAsync` to explain, reopen+resume, give up after 3 for a broken title / 6 otherwise).
  Live→VOD waits for the relay's upstream to close (1-connection lines). StreamProbe runs only after a failure.
- Feeds: `FeedMatcher` (name minus `[BK..]` tag) + `RelayFeed` list per `RelaySession`; auto-switch policy and manual
  `SwitchFeed` live in the relay (see README "Backup feeds"). Full live list cached per session (`_allLive`).
- Updates: `Services/Updater.cs` (GitHub releases/latest → Setup or portable zip → SHA256SUMS check → `/SILENT ...
  /RELAUNCH=1`; installer `[Run]` relaunches with `--after-update` only when `/RELAUNCH=1`, so CI's silent smoke test is
  unaffected). `--after-update` auto-connects the last line. **Repo must be public** for anonymous release access.
- LibVLC is created on a background thread at launch (`StartLibVlcWarmup`): AV scanning after install made it take ~20 s.
- Real-line test credentials live only in the app's DPAPI profile on this host; probe helpers in
  `C:\Users\Administrator\iptv-probe\line.py` read them from there (never put them in files/commits).

## v2.3.1 (2026-11-30): no replay after reconnects
- Loco saw the picture "go back ~5 s" during a game. Cause: MegaOTT restarts a reconnect at a 10-s chunk boundary
  18-26 s behind the previous connection (same source PCR clock), bursting ~3x; the v2.2 stitch appended that resend.
  `TsRetimer` now has phases Deciding → (same clock: per-PID PTS dedupe, same offset) / (same clock ahead: Gating →
  Anchoring) / (new clock: CatchingUp = drop the new feed's burst until live edge, 3-s trend, keep ≥ 12 s reserve →
  Gating → Anchoring). Diagnostics in the log: "rejoin on <feed>: ..." and "so far: X s of repeats dropped, Y s replayed".
- Detectors are reserve-based (`RelaySession.BufferEstimate`): stall = clamp(est - 10, 3, 30) s, slow = est < 8 s and
  drained > 2 s over 10 s. The old fixed rules fired every ~20 s on MegaOTT (chunky delivery at the live edge).
- Mock: `--burst 20` reproduces the resend. The frame-count soak can't see replays; read the rejoin log lines.

## v2.4 (2026-11-30): scrub bar
- `SeekPanel` (bottom bar) + `FsSeekPanel` (fullscreen) shown only for VOD/series (`IsVodPlaying`), refreshed by
  `UpdateSeekUi` from StatsTick (1 s). Seek = `_mediaPlayer.Time = ms` (VLC issues Range requests; MegaOTT token URLs
  allow it). A jump also moves `_lastVodTimeMs`/`_vodProgressAnchorMs` so a cut right after resumes at the new spot.
  Keys Space / Left / Right only while a movie/episode plays. WPF Grid has no UIA peer: tests probe `PlayPauseBtn`.

## v2.5.1 (2026-11-30): multi-monitor + overlay + letterbox fixes
- LibVLCSharp.WPF's overlay ForegroundWindow (holds `Overlay`) is NOT hidden when BrowseRoot collapses: after Disconnect it
  sat over the login card and ate clicks. `SetVideoOverlayActive(false/true)` hides/shows it (+ click-through fallback).
  Diagnose with WindowFromPoint on the Connect button centre (test: iptv-soak fix3.ps1 pattern, see git history).
- Fullscreen pointer polling (GetCursorPos) is desktop-wide: `IsCursorOverWindow` gates ShowFsControls.
  Not verifiable on this host (locked desktop: SetCursorPos/SendInput refused).
- `VideoArea` (black Grid) letterboxes `VideoViewHost` to the video's DAR (`ApplyVideoFit`) and sets
  `MediaPlayer.AspectRatio` to the surface's exact W:H: VLC never paints bars (some drivers left garbage squares there).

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
