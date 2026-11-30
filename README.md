# Loco's IPTV Player (MegaOTT / Xtream Codes)

A lightweight, fast Windows IPTV player built for a dedicated Xtream Codes line (MegaOTT or any compatible panel).

## Install (Windows 10/11, x64)

1. Open the **[Releases](https://github.com/Mangeloco/iptv-player/releases)** page (sign in to GitHub - the repo is private).
2. Download **`IptvPlayer-Setup-X.Y.Z.exe`** and run it. The installer checks for the .NET 8 Desktop Runtime and downloads it (~56 MB) only if the PC doesn't have it.
3. Launch **Loco's IPTV Player** from the Start menu or desktop.

Prefer no installer? Grab `IptvPlayer-X.Y.Z-portable-win-x64.zip`, unzip anywhere, run `IptvPlayer.exe` (needs the .NET 8 Desktop Runtime: <https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe>). `SHA256SUMS.txt` lists the hashes of both.

Windows SmartScreen may warn on first run because the installer isn't code-signed: **More info -> Run anyway**.

Upgrading: just run the newer Setup; it replaces the files in place and keeps your saved lines/settings (`%AppData%\IptvPlayer`).

## Run from source

- `dotnet run` in the repo, or `publish\IptvPlayer.exe` after a publish (below)

On first run, enter:
- **Server URL** - e.g. `http://line.megaott.net:8080` (host:port your provider gave you, no path)
- **Username** / **Password** - your line credentials

Check "Remember this line" to save it (password encrypted with Windows DPAPI, tied to your Windows account - never stored in plain text). Next launch, pick it from the dropdown.

## Features

- Live TV, Movies, Series tabs with categories, channel logos, instant search
- **Search in categories and in the list (v2.5)**: several words in any order, case and accents ignored (`bein 4k`, `theatre` finds "THÉÂTRE"); the category header shows "12 of 179" while filtering, the list "10 of 171 channels"; Enter in the category search opens the first match; the category filter clears when you switch Live / Movies / Series
- Full program guide (EPG): downloads the provider's XMLTV guide once per session and shows now/next + progress bar per channel in the list, plus a "Now/Next" bar above the player
- True fullscreen: video only. Move the mouse for a control bar (channel/programme, prev/next, mute, volume, live stats, **Exit fullscreen**); it and the cursor hide after 3 s idle. Double-click video, F11 or F toggles; Esc exits. Keys are captured with a low-level keyboard hook so they work even when the video surface has focus. Mouse wheel over the video = volume.
- Stream info panel (I key / info button): resolution + HD/FHD/4K tag, video codec + fps, audio codec/channels/rate, live stream bitrate, PC-wide download rate, data used this session, stream health, frames shown/dropped, demux errors, server TCP latency, average bitrate, watch time
- **Cut-proof live TV (v2.2)** — see "How provider cuts are handled" below
- **Backup feeds (v2.3)** — channels with `[BK]` / `[BK1]` copies switch between them by themselves (see below)
- **In-app updates (v2.3)** — check / download / verify / install from inside the app (see "Updates")
- Movies / series: a refused or dropped request is reopened and resumed instead of showing "Ended"; titles the provider won't serve and a busy line get a clear message
- Remembers volume, info-panel state, last tab/category/channel and resumes it on next launch
- Series: season/episode picker
- **Scrub bar for movies and episodes (v2.4)**: elapsed / total time, click or drag anywhere to jump, play/pause button; also in the fullscreen control bar (stays up while paused). Hidden for live TV. Seeking uses HTTP range requests, which MegaOTT supports (tested on a 1 h 47 min movie and a 52 min episode)
- Keyboard: Up/Down or PgUp/PgDn = zap (fullscreen), Enter = play selected, M = mute, I = info, F/F11 = fullscreen, Esc = exit fullscreen; movies/episodes: Space = pause/play, Left/Right = 10 s back/forward

## How provider cuts are handled

When an IPTV provider is overloaded (big match, Friday night) its streams stall, trickle or drop the connection.
Players that hand the URL straight to VLC then freeze or go black and restart from scratch. This player puts a small
**local relay** (`Services/StreamRelay.cs`) between VLC and the provider for live MPEG-TS channels:

- VLC plays `http://127.0.0.1:<port>/...` and never sees the provider directly, so it never sees an error.
- The relay detects trouble itself: no bytes for 3 s (**stall**), connection closed (**drop**), or the stream's own
  clock (PCR) arriving slower than real time (**slow delivery**: ~2 s behind = reconnect *before* the picture freezes).
- It reconnects immediately (first retry is instant, then backs off), always to the original URL so the provider's
  load balancer can pick a less busy edge; after repeated failures it rotates to the **backup servers** of the line.
- **No repeats after a reconnect (v2.3.1).** MegaOTT restarts a new connection at the beginning of a 10-second chunk,
  18-26 s *behind* what the previous connection had already delivered, then sends ~3x faster to catch up. On the same
  stream (same source clock) the relay drops everything VLC already has, per audio/video track by timestamp, and
  continues at the exact next frame: no repeat, no skip, no decoder reset. (v2.2/2.3 joined the resent part on as if
  it were new: the picture jumped back a few seconds after each invisible reconnect.)
- **Backup feed / other clock:** the new feed's own catch-up burst is also content already watched, so the relay
  drops it until the feed reaches its live edge (delivery back to real-time speed, typically 5-6 s), then joins at the
  next keyframe and shifts PCR/PTS/DTS so VLC's timeline continues. If the provider *skipped ahead* during a stall,
  it stitches at the next keyframe so VLC doesn't freeze on the gap.
- **Detection judged by the reserve.** The relay estimates how much video VLC holds (content forwarded minus time
  elapsed, ~25-30 s on MegaOTT thanks to its catch-up burst; shown in the info panel). A quiet connection is only
  given up when "reserve - 10 s" has passed (3-30 s), and "slow delivery" means the reserve is below 8 s *and* draining.
  MegaOTT delivers in chunks with pauses at the live edge; the old fixed 3 s / 2 s-lag rules reconnected every ~20 s
  for nothing, and every needless reconnect costs a 20 s resend.
- A watchdog restarts the player if the picture is frozen 12 s while the provider is fine, and never gives up on a
  live channel (retries forever with backoff, so the TV comes back by itself once the provider does).
- Only one provider connection exists at a time (old socket closed before the new one opens) — lines with
  `max_connections = 1` don't get "max connections reached".
- Non-TS channels (HLS playlists) are detected and handed to VLC directly.

**Buffer button** (bottom bar): 2 / 5 / 8 / 12 / 20 s of video kept in reserve. Default 5 s. Bigger rides out longer
outages but makes channel changes slower. Changing it on a live channel doesn't reconnect to the provider.

**Backup servers** (login screen, optional): other URLs/DNS the provider gave for the same line, comma separated. Used
at login if the main server doesn't answer, and by live playback after repeated cuts.

**Info panel** (I): *Provider link* shows the relay state and host, *Cuts survived* counts seamless recoveries on the
current channel with the time and reason of the last one.

**Log**: `%AppData%\IptvPlayer\logs\yyyy-MM-dd.log` (kept 14 days) records every cut, its reason and how long recovery
took — useful to show the provider when their service is bad. Credentials are never written to it.

To bypass the relay (diagnostics), set `"UseRelay": false` in `%AppData%\IptvPlayer\settings.json`.

Measured with the chaos mock (a drop / 6 s stall / 40 %-speed slowdown every 8-20 s, i.e. 13-15 cuts in 3 minutes):

| | frozen seconds (of 180) | dropped frames | full restarts |
|---|---|---|---|
| v2.1 (VLC direct) | 57 | yes | 3 black-screen reconnects |
| v2.2 (relay) | 6 | 0 | 0 — every cut absorbed |

v2.3.1 on the real line (Bein 01, 3 min, a forced reconnect every 40 s on top of the provider's own cuts): 0.0 s
replayed (95 s of resends dropped), 1 automatic feed switch (31.5 s of BK's resend skipped), frozen 4 s in total.
Natural 150 s run: 1 reconnect (a real provider drop), frozen 1 s. Note the soak's "frozen seconds" counts frames
only; it can't see a replay (v2.3 looked smooth there while repeating ~18 s per cut). `IPTVPLAYER_NO_DEDUPE=1`
restores the old behaviour for A/B tests; `IPTVPLAYER_TEST_RECONNECT_EVERY=N` forces a reconnect every N seconds.
Trade-off: a provider that does *not* resend on reconnect (mock with `--burst 2`) can't refill time lost in a stall
any more (v2.3 refilled it by replaying), so it needs a bigger Buffer setting.

## Backup feeds ([BK], [BK1] ...)

MegaOTT carries several copies of the big channels, e.g. `AR| BEIN SPORTS 01 HD`, `AR| BEIN SPORTS 01 HD [BK]`,
`AR| BEIN SPORTS 01 HD [BK1]` (110 channels on the line have backups). When you play one, the app finds its copies
(same name once the `[BK..]` tag is removed, `Services/FeedMatcher.cs`) and hands all of them to the relay.

- **Auto backup** (tick box, bottom bar, on by default): the relay leaves a feed that is down (3 failed connects),
  keeps failing for a while, or was cut 3 times in 2 minutes, and moves to the next copy. It stays there (no
  ping-pong back to Main); 45 s cool-down between automatic switches.
- **Feed button** (`Feed: Main (1/3)`, only shown when the channel has copies): switch by hand.
- Switching is seamless: the relay stitches the new feed onto the old one exactly like a reconnect, so VLC keeps
  playing (tested on the real line between Bein 01 Main/BK/BK1, which differ in frame rate and audio sample rate:
  no player restart, no lost frames, new feed streaming 0.3-0.4 s after the switch).
- A toast on the video says which feed is on and why; the info panel shows the feed, the log records every switch.

## Updates

The app checks GitHub Releases at startup (at most every 12 h; never installs by itself) and offers
**Update vX.Y.Z available → Install** in the top bar or on the login screen; the ⟳ button in the top bar and
"Check for updates" on the login screen check on demand. Install = download → verify against `SHA256SUMS.txt`
(mismatch = refused) → run the setup silently (`/RELAUNCH=1`) → the new version starts by itself and reconnects to the
last line/channel. Portable copies (no `unins000.exe` next to the exe) download the zip instead and swap their folder
after the app exits. **Requires the GitHub repo to be public** (anonymous clients can't see private releases).
`IPTVPLAYER_UPDATE_URL` overrides the feed (used by the tests).

## Requirements

- Windows 10/11 or Server 2022 with the **.NET 8 Desktop Runtime** (x64). If it is missing, Windows shows "You must install .NET to run this application" — install it from https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe and relaunch.

## Testing without a real line

`test/mock_xtream.py` is a tiny fake Xtream panel (categories, 3 channels, XMLTV guide). Live streams come from one real-time ffmpeg encoder broadcast to all clients (new connections join at the live point with a 2 s burst, like a real panel); without ffmpeg it loops `test/test.ts`. `--chaos drop,stall,slow [--seed N]` emulates an overloaded provider.

- `test/drive_ui.ps1` — seeds a saved line, connects via UI Automation, reads the stats panel, checks fullscreen.
- `test/soak.ps1 -Seconds 180 -Relay 1 -BufferMs 5000` — plays a channel and samples the frame counter every second; reports frozen seconds + the app log. Run the mock with `--chaos` first; `-Relay 0` gives the old direct-VLC behaviour for comparison.
- `test/zap_test.ps1` — channel switching, buffer change re-attach, stop.
- `test/vod_test.ps1 [-ServerMatch <part of your server URL>] [-LiveCategoryId 51 -LiveStreamId 7866]` — plays the first movie and the first series episode through the picker (optionally after a live channel); `-MovieIndex 1` on the mock = the always-403 title.
- `test/feed_test.ps1 -CategoryId 3 -StreamId 11 -Switches 3` — presses the Feed button and checks the picture never restarts. Mock: `--bad-stream 11 --chaos drop,stall` + `soak.ps1 -CategoryId 3 -StreamId 11` tests the automatic switch.
- `test/seek_test.ps1 [-Series] [-LiveCategoryId 51 -LiveStreamId 7866]` — jumps to the middle / 90 % / start, pause/resume, arrow keys; checks the real playback position after each step and that the bar is hidden on live TV.
- `test/search_test.ps1 -ServerMatch <server>` — category + channel search (browse only, safe on a 1-connection line).
- `test/update_test.ps1 -Mode installed|portable` — installs/unpacks an old build, updates it through the UI from the mock's fake GitHub feed (`--update-dir`, `--update-tag`), verifies the new version relaunched and reconnected.

The mock also serves movies (`--vod-406-first N` refuses the first N requests like an overloaded panel), a series with two seasons, and channels with `[BK]`/`[BK1]` copies. Run with care on a real 1-connection line: anything you play there kicks off whoever is watching.

UI Automation needs a real desktop session: from a service/session 0 shell, launch the scripts through an interactive scheduled task (`New-ScheduledTaskPrincipal -LogonType Interactive`). On a locked desktop SendKeys is denied; `zap_test.ps1` posts WM_KEYDOWN instead.

## Tech

- .NET 8 WPF (native Windows app, no Electron/browser overhead)
- LibVLC (via LibVLCSharp) for playback - the same decode engine VLC/Kodi use, hardware-accelerated
- Xtream Codes `player_api.php` for categories/streams, `xmltv.php` for the guide (single bulk request, not per-channel polling)

## Rebuild after code changes

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -o publish
```

Requires .NET 8 SDK. Local installer build (needs Inno Setup 6): `ISCC.exe /DAppVersion=X.Y.Z installer\IptvPlayer.iss` -> `installer\Output\`.

## Releasing

```powershell
powershell -File scripts\release.ps1 -Version 2.2.0 -Message "what changed"
```

Bumps `<Version>`, commits, tags `v2.2.0`, pushes. The **Release** workflow (`.github/workflows/release.yml`, windows-latest runner) publishes the app, builds the Inno Setup installer and a portable zip, smoke-tests the installer (silent install -> launch -> uninstall), and attaches everything plus `SHA256SUMS.txt` to a GitHub Release with auto-generated notes. Manual runs (`workflow_dispatch`) upload the same files as a build artifact instead.

## Known limitations / not yet built

- No catch-up/timeshift playback (provider's `tv_archive` flag is read but not used yet)
- No favorites list
- No system tray / start-on-boot
- Single line profile active at a time (multiple saved profiles are supported for quick switching via the login dropdown, but no in-app profile manager yet)
