# End-to-end test of the in-app updater against the mock panel's fake GitHub feed.
#   python test\mock_xtream.py 8089 --update-dir <dir with new Setup/zip/SHA256SUMS> --update-tag v2.3.0
#   powershell -File test\update_test.ps1 -Mode installed -OldSetup <old setup.exe>
#   powershell -File test\update_test.ps1 -Mode portable  -OldZip   <old portable.zip>
# Installs/unpacks the OLD build, clicks "Check for updates" -> "Install" on the login screen, then verifies the
# NEW version is on disk, was relaunched by itself (--after-update) and reconnected to the saved line.
param(
  [ValidateSet("installed", "portable")][string]$Mode = "installed",
  [string]$OldSetup, [string]$OldZip,
  [string]$PortableDir = "C:\Users\Administrator\iptv-portable-test",
  [string]$Feed = "http://127.0.0.1:8089/gh/latest",
  [string]$Expect = "2.3.0"
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$A = [System.Windows.Automation.AutomationElement]
$appData = Join-Path $env:APPDATA "IptvPlayer"
[IO.File]::WriteAllText("$appData\settings.json", (@{ Volume=0; InfoPanelVisible=$true; LastTab="Live"; LastCategoryId="1"; LastStreamId="1"; LastProfileKey="test@http://127.0.0.1:8089"; AutoCheckUpdates=$false } | ConvertTo-Json))
$logFile = Join-Path $appData ("logs\" + (Get-Date -Format yyyy-MM-dd) + ".log")
$logStart = if (Test-Path $logFile) { (Get-Content $logFile).Count } else { 0 }
Get-Process IptvPlayer -ErrorAction SilentlyContinue | Stop-Process -Force

if ($Mode -eq "installed") {
  $p = Start-Process $OldSetup -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait -PassThru
  $exe = @("C:\Program Files\Loco's IPTV Player\IptvPlayer.exe", "C:\Program Files\IPTV Player\IptvPlayer.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
  "old setup exit $($p.ExitCode); installed version: $((Get-Item $exe).VersionInfo.ProductVersion)"
} else {
  Remove-Item $PortableDir -Recurse -Force -ErrorAction SilentlyContinue
  Expand-Archive $OldZip $PortableDir
  $exe = Join-Path $PortableDir "IptvPlayer.exe"
  "portable old version: $((Get-Item $exe).VersionInfo.ProductVersion) in $PortableDir"
}

$env:IPTVPLAYER_UPDATE_URL = $Feed
$proc = Start-Process $exe -PassThru
$cond = New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $proc.Id)
$win = $null; for ($i = 0; $i -lt 40 -and -not $win; $i++) { Start-Sleep -Milliseconds 500; $win = $A::RootElement.FindFirst('Children', $cond) }
function Find($w, $id) { $c = New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty, $id); $w.FindFirst('Descendants', $c) }
function Txt($w, $id) { $e = Find $w $id; if ($e) { $e.Current.Name } else { "" } }
function Click($w, $id) { (Find $w $id).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }

"login screen shows: '$(Txt $win VersionText)'"
Click $win "LoginCheckUpdatesBtn"
$t = Get-Date; do { Start-Sleep 1; $u = Txt $win "LoginUpdateText" } while ($u -notmatch 'available|Up to date|failed|No public|reach' -and ((Get-Date) - $t).TotalSeconds -lt 30)
"check result: '$u'"
if ($u -notmatch 'available') { throw "no update offered" }
Click $win "LoginUpdateInstallBtn"
$t = Get-Date; $last = ""
while (-not $proc.HasExited -and ((Get-Date) - $t).TotalSeconds -lt 120) { Start-Sleep -Milliseconds 700; try { $x = Txt $win "LoginUpdateText"; if ($x -ne $last) { "   $x"; $last = $x } } catch { } }
"old app exited: $($proc.HasExited) after $([int]((Get-Date) - $t).TotalSeconds) s"

# the setup (or the swap script) should start the new version with --after-update
$new = $null; $t = Get-Date
while (-not $new -and ((Get-Date) - $t).TotalSeconds -lt 150) { Start-Sleep 2; $new = Get-CimInstance Win32_Process -Filter "Name='IptvPlayer.exe'" | Select-Object -First 1 }
if (-not $new) { throw "new version was not relaunched" }
"relaunched: pid $($new.ProcessId) cmd: $($new.CommandLine)"
"version on disk now: $((Get-Item $exe).VersionInfo.ProductVersion)"
Start-Sleep 15
$c2 = New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, [int]$new.ProcessId)
$w2 = $A::RootElement.FindFirst('Children', $c2)
if ($w2) { "after update: status='$(Txt $w2 StatusText)' playing='$(Txt $w2 NowPlayingChannel)' health='$(Txt $w2 HealthText)'" } else { "relaunched window not found" }
$ok = ((Get-Item $exe).VersionInfo.ProductVersion -like "$Expect*")
"RESULT $Mode update to ${Expect}: $(if ($ok) { 'PASS' } else { 'FAIL' })"
"--- app log ---"; Get-Content $logFile -Encoding UTF8 | Select-Object -Skip $logStart
Get-Process IptvPlayer -ErrorAction SilentlyContinue | Stop-Process -Force
