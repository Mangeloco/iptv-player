# Scrub bar test through the real UI: plays a movie (and optionally a series episode), then jumps with the
# scrub bar, pauses/resumes, uses the arrow keys, and checks where playback really is after each step.
#   powershell -File test\seek_test.ps1 -ServerMatch 127.0.0.1           (mock: 2-minute test movie)
#   powershell -File test\seek_test.ps1 -ServerMatch <part of your server URL> -Series
param(
  [string]$Exe = "C:\Users\Loco\.openclaw\workspace\iptv-player\bin\Release\net8.0-windows\IptvPlayer.exe",
  [string]$ServerMatch = "",
  [int]$MovieIndex = 0,
  [switch]$Series,
  [string]$LiveCategoryId = "", [string]$LiveStreamId = ""   # start on this live channel: the scrub bar must stay hidden
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type @"
using System; using System.Runtime.InteropServices;
public class FG4 { [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l); }
"@
$A = [System.Windows.Automation.AutomationElement]
$appData = Join-Path $env:APPDATA "IptvPlayer"
$prof = (Get-Content "$appData\profiles.json" -Raw | ConvertFrom-Json) | ForEach-Object { $_ } | Where-Object { $_.ServerUrl -like "*$ServerMatch*" } | Select-Object -First 1
[IO.File]::WriteAllText("$appData\settings.json", (@{ Volume=0; InfoPanelVisible=$true; LastTab="Live"; LastCategoryId=$LiveCategoryId; LastStreamId=$LiveStreamId; LastProfileKey="$($prof.Username)@$($prof.ServerUrl)"; BufferMs=5000; AutoCheckUpdates=$false } | ConvertTo-Json))
Get-Process IptvPlayer -ErrorAction SilentlyContinue | Stop-Process -Force
$logFile = Join-Path $appData ("logs\" + (Get-Date -Format yyyy-MM-dd) + ".log")
$logStart = if (Test-Path $logFile) { (Get-Content $logFile).Count } else { 0 }
$proc = Start-Process $Exe -PassThru
$cond = New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $proc.Id)
$win = $null; for ($i = 0; $i -lt 40 -and -not $win; $i++) { Start-Sleep -Milliseconds 500; $win = $A::RootElement.FindFirst('Children', $cond) }
function Find($id, $w = $win) { $c = New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty, $id); $w.FindFirst('Descendants', $c) }
function Txt($id) { $e = Find $id; if ($e) { $e.Current.Name } else { "" } }
function Click($id) { (Find $id).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Key($vk) { $h = [IntPtr]$win.Current.NativeWindowHandle; [FG4]::PostMessage($h, 0x100, [IntPtr]$vk, [IntPtr]1) | Out-Null; [FG4]::PostMessage($h, 0x101, [IntPtr]$vk, [IntPtr]0xC0000001) | Out-Null }
function Items($id) { $l = Find $id; if (-not $l) { return @() }; @($l.FindAll('Children', [System.Windows.Automation.Condition]::TrueCondition)) }
function WaitItems($id) { $t = Get-Date; do { Start-Sleep 1; $it = Items $id } while ($it.Count -eq 0 -and ((Get-Date) - $t).TotalSeconds -lt 60); $it }
function Slider { (Find "SeekSlider").GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern) }
function Pos { [math]::Round((Slider).Current.Value, 1) }
# WPF Grid has no UI Automation peer; the play/pause button is in the tree only while the bar is shown
function BarShown { $b = Find "PlayPauseBtn"; [bool]($b -and -not $b.Current.IsOffscreen) }
function Frames { $d = (((Txt StatFrames) -split '/')[0] -replace '[^\d]', ''); $n = 0; [void][int]::TryParse($d, [ref]$n); $n }
function Check($label, $expect, $tol = 6) {
  $p = Pos; $ok = [math]::Abs($p - $expect) -le $tol
  "{0,-28} position {1,7:0.0} s (expected ~{2:0}) {3}  shown '{4} / {5}'  health '{6}'" -f $label, $p, $expect, $(if ($ok) { "OK" } else { "MISMATCH" }), (Txt TimeText), (Txt DurationText), (Txt HealthText)
}
function Exercise($what) {
  Start-Sleep 15
  "$what started: scrub bar visible = $(BarShown)  length '$(Txt DurationText)'"
  $len = (Slider).Current.Maximum
  if ($len -le 1) { "no length known - cannot seek"; return }
  $mid = [math]::Round($len / 2)
  (Slider).SetValue($mid); $f0 = Frames; Start-Sleep 8
  Check "jump to middle (+8 s)" ($mid + 8); "   picture moving after jump: $((Frames) -gt $f0)"
  Click "PlayPauseBtn"; Start-Sleep 1; $p1 = Pos; Start-Sleep 4
  "pause: position held = $([math]::Abs((Pos) - $p1) -le 1)  health '$(Txt HealthText)'"
  Click "PlayPauseBtn"; Start-Sleep 5
  Check "resume (+5 s)" ($p1 + 5) 3
  $p2 = Pos; Key 0x27; Key 0x27; Key 0x27; Start-Sleep 4
  Check "3 x Right (+30 s, +4 s)" ($p2 + 34)
  $p3 = Pos; Key 0x25; Start-Sleep 3
  Check "1 x Left (-10 s, +3 s)" ($p3 - 7)
  $near = [math]::Round($len * 0.9); (Slider).SetValue($near); Start-Sleep 8
  Check "jump to 90 % (+8 s)" ($near + 8)
  (Slider).SetValue(30); Start-Sleep 8
  Check "jump back to 0:30 (+8 s)" 38
}

Click "ConnectBtn"
$t = Get-Date; while ((Txt "StatusText") -notmatch 'categories|guide' -and ((Get-Date) - $t).TotalSeconds -lt 60) { Start-Sleep 1 }
if ($LiveStreamId) { Start-Sleep 12; "live channel '$(Txt NowPlayingChannel)' health '$(Txt HealthText)': scrub bar visible = $(BarShown)" }
(Find "TabMovies").GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
$it = WaitItems "ChannelList"
$it[$MovieIndex].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); $it[$MovieIndex].SetFocus(); Key 0x0D
Exercise "movie '$(Txt NowPlayingChannel)'"

if ($Series) {
  (Find "TabSeries").GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep 2
  $it = WaitItems "ChannelList"
  $it[0].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); $it[0].SetFocus(); Key 0x0D
  $dlg = $null; $t = Get-Date
  while (-not $dlg -and ((Get-Date) - $t).TotalSeconds -lt 30) { Start-Sleep 1; $nc = New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, "Select Episode"); $dlg = $A::RootElement.FindFirst('Descendants', (New-Object System.Windows.Automation.AndCondition($cond, $nc))) }
  $bc = New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, "Play episode")
  $dlg.FindFirst('Descendants', $bc).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
  Exercise "episode '$(Txt NowPlayingChannel)'"
}
"--- app log ---"; Get-Content $logFile -Encoding UTF8 | Select-Object -Skip $logStart | Select-String -NotMatch 'update check|live list|libvlc'
$proc | Stop-Process -Force
