# IPTV Player (MegaOTT / Xtream Codes)

A lightweight, fast Windows IPTV player built for a dedicated Xtream Codes line (MegaOTT or any compatible panel).

## Run it

- Double-click **`IPTV Player`** on the desktop (Public Desktop shortcut), or
- Run directly: `C:\Users\Loco\.openclaw\workspace\iptv-player\publish\IptvPlayer.exe`

On first run, enter:
- **Server URL** - e.g. `http://line.megaott.net:8080` (host:port your provider gave you, no path)
- **Username** / **Password** - your line credentials

Check "Remember this line" to save it (password encrypted with Windows DPAPI, tied to your Windows account - never stored in plain text). Next launch, pick it from the dropdown.

## Features

- Live TV, Movies, Series tabs with categories, channel logos, instant search
- Full program guide (EPG): downloads the provider's XMLTV guide once per session and shows now/next + progress bar per channel in the list, plus a "Now/Next" bar above the player
- True fullscreen: video only. Move the mouse for a control bar (channel/programme, prev/next, mute, volume, live stats, **Exit fullscreen**); it and the cursor hide after 3 s idle. Double-click video, F11 or F toggles; Esc exits. Keys are captured with a low-level keyboard hook so they work even when the video surface has focus. Mouse wheel over the video = volume.
- Stream info panel (I key / info button): resolution + HD/FHD/4K tag, video codec + fps, audio codec/channels/rate, live stream bitrate, PC-wide download rate, data used this session, stream health, frames shown/dropped, demux errors, server TCP latency, average bitrate, watch time
- Auto-reconnect when a live stream drops (up to 6 attempts, backing off)
- Remembers volume, info-panel state, last tab/category/channel and resumes it on next launch
- Series: season/episode picker
- Keyboard: Up/Down or PgUp/PgDn = zap (fullscreen), Enter = play selected, M = mute, I = info, F/F11 = fullscreen, Esc = exit fullscreen

## Requirements

- Windows 10/11 or Server 2022 with the **.NET 8 Desktop Runtime** (x64). If it is missing, Windows shows "You must install .NET to run this application" — install it from https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe and relaunch.

## Testing without a real line

`test/mock_xtream.py` is a tiny fake Xtream panel (categories, 3 channels, XMLTV guide, a looping test stream from `test/test.ts`). `test/drive_ui.ps1` seeds a saved line for it, launches the app, connects through UI Automation, reads the stats panel and verifies fullscreen covers the screen.

## Tech

- .NET 8 WPF (native Windows app, no Electron/browser overhead)
- LibVLC (via LibVLCSharp) for playback - the same decode engine VLC/Kodi use, hardware-accelerated
- Xtream Codes `player_api.php` for categories/streams, `xmltv.php` for the guide (single bulk request, not per-channel polling)

## Rebuild after code changes

```powershell
cd C:\Users\Loco\.openclaw\workspace\iptv-player
dotnet publish -c Release -r win-x64 --self-contained false -o publish
```

Requires .NET 8 SDK (installed at `%LOCALAPPDATA%\Microsoft\dotnet` on this machine).

## Known limitations / not yet built

- No catch-up/timeshift playback (provider's `tv_archive` flag is read but not used yet)
- No favorites list
- No system tray / start-on-boot
- Single line profile active at a time (multiple saved profiles are supported for quick switching via the login dropdown, but no in-app profile manager yet)
