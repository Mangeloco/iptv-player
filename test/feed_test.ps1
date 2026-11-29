# Backup-feed switching through the real UI: tune a channel (auto-restore), then press the Feed button N times
# and check after each switch that the picture keeps going without a player restart (the frame counter keeps
# growing instead of resetting) and what VLC reports for the new feed.
#   powershell -File test\feed_test.ps1 -ServerMatch <part of your server URL> -CategoryId 51 -StreamId 7866 -Switches 2
param(
  [string]$Exe = "C:\Users\Loco\.openclaw\workspace\iptv-player\bin\Release\net8.0-windows\IptvPlayer.exe",
  [string]$ServerMatch = "",
  [string]$CategoryId,
  [string]$StreamId,
  [int]$Switches = 2,
  [int]$SettleSeconds = 20
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$A = [System.Windows.Automation.AutomationElement]
$appData = Join-Path $env:APPDATA "IptvPlayer"
$prof = (Get-Content "$appData\profiles.json" -Raw | ConvertFrom-Json) | ForEach-Object { $_ } | Where-Object { $_.ServerUrl -like "*$ServerMatch*" } | Select-Object -First 1
[IO.File]::WriteAllText("$appData\settings.json", (@{ Volume=0; InfoPanelVisible=$true; LastTab="Live"; LastCategoryId=$CategoryId; LastStreamId=$StreamId; LastProfileKey="$($prof.Username)@$($prof.ServerUrl)"; BufferMs=5000; UseRelay=$true; AutoSwitchFeeds=$false; AutoCheckUpdates=$false } | ConvertTo-Json))
Get-Process IptvPlayer -ErrorAction SilentlyContinue | Stop-Process -Force
$logFile = Join-Path $appData ("logs\" + (Get-Date -Format yyyy-MM-dd) + ".log")
$logStart = if (Test-Path $logFile) { (Get-Content $logFile).Count } else { 0 }
$proc = Start-Process $Exe -PassThru
$cond = New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $proc.Id)
$win = $null; for ($i=0; $i -lt 40 -and -not $win; $i++) { Start-Sleep -Milliseconds 500; $win = $A::RootElement.FindFirst('Children', $cond) }
function Find($id) { $c = New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty, $id); $win.FindFirst('Descendants', $c) }
function Txt($id) { $e = Find $id; if ($e) { $e.Current.Name } else { "" } }
function Click($id) { (Find $id).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Frames { $n = 0; $digits = (((Txt StatFrames) -split '/')[0] -replace '[^\d]', ''); [void][int]::TryParse($digits, [ref]$n); $n }
function Stats($label) {
  "{0}: feed='{1}' health='{2}' res={3} video='{4}' audio='{5}' bitrate={6} frames={7} link='{8}' cuts='{9}'" -f $label, (Find FeedBtn).Current.Name, (Txt HealthText), (Txt StatResolution), (Txt StatVideo), (Txt StatAudio), (Txt StatBitrate), (Txt StatFrames), (Txt StatLink), (Txt StatRecoveries)
}
Click "ConnectBtn"
Start-Sleep $SettleSeconds
Stats "start"
for ($i = 1; $i -le $Switches; $i++) {
  $before = Frames
  Click "FeedBtn"
  $samples = @(); for ($s = 0; $s -lt $SettleSeconds; $s++) { Start-Sleep 1; $samples += Frames }
  $reset = @($samples | Where-Object { $_ -lt $before }).Count -gt 0
  $stuck = 0; for ($k = 1; $k -lt $samples.Count; $k++) { if ($samples[$k] -le $samples[$k-1]) { $stuck++ } }
  Stats "switch $i"
  "   frames before switch $before -> after $($samples[-1]); player restarted: $reset; seconds without new frames: $stuck"
}
"--- app log ---"; Get-Content $logFile -Encoding UTF8 | Select-Object -Skip $logStart
$proc | Stop-Process -Force
