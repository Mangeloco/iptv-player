# Movies + Series smoke test through the real UI (UI Automation). Uses whatever saved line is first in
# %AppData%\IptvPlayer\profiles.json (works with the mock panel too). Plays the first movie of the first
# category, then the first episode of the first series, and reports what the player shows.
param(
  [string]$Exe = "C:\Users\Loco\.openclaw\workspace\iptv-player\bin\Release\net8.0-windows\IptvPlayer.exe",
  [int]$WatchSeconds = 25,
  [string]$ServerMatch = "",       # pick the saved line whose ServerUrl contains this (default: first)
  [int]$MovieIndex = 0,
  [int]$SeriesIndex = 0,
  [string]$LiveCategoryId = "",   # with -LiveStreamId: start this live channel first (auto-restore), then go to Movies
  [string]$LiveStreamId = ""
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type @"
using System; using System.Runtime.InteropServices;
public class FG3 { [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l); }
"@
$A = [System.Windows.Automation.AutomationElement]
$appData = Join-Path $env:APPDATA "IptvPlayer"
$prof = (Get-Content "$appData\profiles.json" -Raw | ConvertFrom-Json) | ForEach-Object { $_ } | Where-Object { $_.ServerUrl -like "*$ServerMatch*" } | Select-Object -First 1
[IO.File]::WriteAllText("$appData\settings.json", (@{ Volume=0; InfoPanelVisible=$true; LastTab="Live"; LastCategoryId=$LiveCategoryId; LastStreamId=$LiveStreamId; LastProfileKey="$($prof.Username)@$($prof.ServerUrl)"; BufferMs=5000; UseRelay=$true } | ConvertTo-Json))

Get-Process IptvPlayer -ErrorAction SilentlyContinue | Stop-Process -Force
$logFile = Join-Path $appData ("logs\" + (Get-Date -Format yyyy-MM-dd) + ".log")
$logStart = if (Test-Path $logFile) { (Get-Content $logFile).Count } else { 0 }
$proc = Start-Process $Exe -PassThru
$root = $A::RootElement
$cond = New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $proc.Id)
$win = $null; for ($i=0; $i -lt 40 -and -not $win; $i++) { Start-Sleep -Milliseconds 500; $win = $root.FindFirst('Children', $cond) }
if (-not $win) { throw "window not found" }
function Find($id, $w = $win) { $c = New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty, $id); $w.FindFirst('Descendants', $c) }
function Txt($id) { $e = Find $id; if ($e) { $e.Current.Name } else { "" } }
function Click($id) { (Find $id).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Enter { $h=[IntPtr]$win.Current.NativeWindowHandle; [FG3]::PostMessage($h,0x100,[IntPtr]0x0D,[IntPtr]0x001C0001) | Out-Null; [FG3]::PostMessage($h,0x101,[IntPtr]0x0D,[IntPtr]0xC01C0001) | Out-Null }
function Items($listId) { $l = Find $listId; if (-not $l) { return @() }; @($l.FindAll('Children', [System.Windows.Automation.Condition]::TrueCondition)) }
function WaitItems($listId, $sec = 60) { $t = Get-Date; do { Start-Sleep 1; $it = Items $listId } while ($it.Count -eq 0 -and ((Get-Date)-$t).TotalSeconds -lt $sec); $it }
function Stats($label) {
  "{0}: '{1}' | {2} | health='{3}' res={4} video='{5}' audio='{6}' bitrate={7} frames={8} link='{9}'" -f $label, (Txt NowPlayingChannel), (Txt NowPlayingProgram), (Txt HealthText), (Txt StatResolution), (Txt StatVideo), (Txt StatAudio), (Txt StatBitrate), (Txt StatFrames), (Txt StatLink)
}
function Tab($id) { (Find $id).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select() }

Click "ConnectBtn"
$t = Get-Date; while ((Txt "StatusText") -notmatch 'categories|guide' -and ((Get-Date)-$t).TotalSeconds -lt 60) { Start-Sleep 1 }
"connected: $(Txt StatusText)"
if ($LiveStreamId) { Start-Sleep 15; Stats "live" }

# ---- Movies ----
Tab "TabMovies"
$it = WaitItems "ChannelList"
"movies tab: categories=$((Items 'CategoryList').Count) list='$(Txt ListHint)' first='$(if ($it.Count) { $it[$MovieIndex].Current.Name })'"
if ($it.Count) {
  $it[$MovieIndex].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); $it[$MovieIndex].SetFocus(); Enter
  Start-Sleep $WatchSeconds
  Stats "movie"
}

# ---- Series ----
Tab "TabSeries"
Start-Sleep 2
$it = WaitItems "ChannelList"
"series tab: categories=$((Items 'CategoryList').Count) list='$(Txt ListHint)' first='$(if ($it.Count) { $it[$SeriesIndex].Current.Name })'"
if ($it.Count) {
  $it[$SeriesIndex].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); $it[$SeriesIndex].SetFocus(); Enter
  $dlg = $null; $t = Get-Date
  while (-not $dlg -and ((Get-Date)-$t).TotalSeconds -lt 30) {
    Start-Sleep 1
    $nc = New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, "Select Episode")
    $dlg = $root.FindFirst('Descendants', (New-Object System.Windows.Automation.AndCondition($cond, $nc)))
  }
  if (-not $dlg) { "episode picker did not open; status='$(Txt StatusText)' hint='$(Txt ListHint)'" }
  else {
    $seasons = @((Find "SeasonList" $dlg).FindAll('Children', [System.Windows.Automation.Condition]::TrueCondition))
    $eps = @((Find "EpisodeList" $dlg).FindAll('Children', [System.Windows.Automation.Condition]::TrueCondition))
    "episode picker: $($seasons.Count) season(s), $($eps.Count) episode(s) in first; first='$(if ($eps.Count) { $eps[0].Current.Name })'"
    $bc = New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, "Play episode")
    $dlg.FindFirst('Descendants', $bc).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep $WatchSeconds
    Stats "episode"
  }
}
Click "StopBtn"; Start-Sleep 2
"--- app log ---"; if (Test-Path $logFile) { Get-Content $logFile -Encoding UTF8 | Select-Object -Skip $logStart }
$proc | Stop-Process -Force
