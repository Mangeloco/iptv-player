# Drives the IPTV Player UI through UI Automation against the mock server and takes screenshots.
param([string]$Exe = "C:\Users\Loco\.openclaw\workspace\iptv-player\bin\Release\net8.0-windows\IptvPlayer.exe")
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms, System.Security
Add-Type @"
using System; using System.Runtime.InteropServices;
public class Shot2 {
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L,T,R,B; }
}
"@
function Snap($hwnd, $path) {
  $r = New-Object Shot2+RECT; [Shot2]::GetWindowRect($hwnd, [ref]$r) | Out-Null
  $w = $r.R - $r.L; $h = $r.B - $r.T
  $bmp = New-Object System.Drawing.Bitmap $w, $h
  $g = [System.Drawing.Graphics]::FromImage($bmp); $hdc = $g.GetHdc()
  [Shot2]::PrintWindow($hwnd, $hdc, 2) | Out-Null
  $g.ReleaseHdc($hdc); $g.Dispose(); $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
  "snap $path (${w}x${h})"
}

# Seed saved line + settings so the app auto-restores and plays channel 1 on connect
$appData = Join-Path $env:APPDATA "IptvPlayer"; New-Item -ItemType Directory -Force $appData | Out-Null
$enc = [Convert]::ToBase64String([System.Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes("test"), $null, 'CurrentUser'))
$profJson = ConvertTo-Json @([pscustomobject]@{ Name="test@http://127.0.0.1:8089"; ServerUrl="http://127.0.0.1:8089"; Username="test"; PasswordEncrypted=$enc })
if (-not $profJson.TrimStart().StartsWith('[')) { $profJson = "[$profJson]" }
Set-Content "$appData\profiles.json" $profJson
[pscustomobject]@{ Volume=60; InfoPanelVisible=$true; LastTab="Live"; LastCategoryId="1"; LastStreamId="1"; LastProfileKey="test@http://127.0.0.1:8089" } | ConvertTo-Json | Set-Content "$appData\settings.json"

Get-Process IptvPlayer -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
foreach ($v in 'HTTP_PROXY','HTTPS_PROXY','http_proxy','https_proxy','ALL_PROXY') { Remove-Item "Env:$v" -ErrorAction SilentlyContinue }
$env:NO_PROXY = "127.0.0.1,localhost"
$proc = Start-Process $Exe -PassThru
Start-Sleep 4
$root = [System.Windows.Automation.AutomationElement]::RootElement
$cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $proc.Id)
$win = $null; for ($i=0; $i -lt 20 -and -not $win; $i++) { $win = $root.FindFirst('Children', $cond); if (-not $win) { Start-Sleep -Milliseconds 500 } }
if (-not $win) { throw "window not found" }
"window: '$($win.Current.Name)'"
$hwnd = [IntPtr]$win.Current.NativeWindowHandle

function Find($id) { $c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id); $win.FindFirst('Descendants', $c) }
function Click($id) { $el = Find $id; if (-not $el) { throw "no element $id" }; $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }

$pw = Find "PasswordBox"; "password prefilled: $([bool]($pw -and $pw.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value.Length -gt 0))"
Click "ConnectBtn"
Start-Sleep 3
$ls = Find "LoginStatus"; if ($ls) { "login status: '$($ls.Current.Name)'" }
Start-Sleep 6
Snap $hwnd "C:\Users\Loco\.openclaw\workspace\iptv-player\test\shot-browse.png"
$st = Find "StatusText"; "status: $($st.Current.Name)"
foreach ($id in "NowPlayingChannel","NowPlayingProgram","HealthText","StatResolution","StatVideo","StatAudio","StatBitrate","StatNetwork","StatData","StatFrames","StatPing","StatElapsed") { $e = Find $id; "$id = $($e.Current.Name)" }

Click "FullscreenBtn"
Start-Sleep 3
$r = New-Object Shot2+RECT; [Shot2]::GetWindowRect($hwnd, [ref]$r) | Out-Null
"fullscreen window rect: $($r.L),$($r.T) $($r.R-$r.L)x$($r.B-$r.T)  screen: $([System.Windows.Forms.Screen]::PrimaryScreen.Bounds)"
foreach ($id in "TopBar","ControlsBar","NowPlayingHeader","InfoPanel") { $e = Find $id; "$id visible in fullscreen: $([bool]$e)" }
Snap $hwnd "C:\Users\Loco\.openclaw\workspace\iptv-player\test\shot-fullscreen.png"
Start-Sleep 2
"done; app still running: $(-not $proc.HasExited)"
$proc | Stop-Process -Force
