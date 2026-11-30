# Cut-resilience soak test: plays channel 1 from the mock panel (run it with --chaos) and samples the
# "frames shown" counter every second. Reports how many seconds the picture was frozen.
#   python test\mock_xtream.py 8089 --chaos drop,stall,slow --seed 7
#   powershell -File test\soak.ps1 -Seconds 180 -Relay 1
param(
  [int]$Seconds = 120,
  [int]$Relay = 1,
  [int]$BufferMs = 5000,
  [string]$CategoryId = "1",
  [string]$StreamId = "1",
  [int]$AutoFeeds = 1,
  [string]$ProfileKey = "test@http://127.0.0.1:8089",   # saved line to use (default: the mock)
  [string]$Exe = "C:\Users\Loco\.openclaw\workspace\iptv-player\bin\Release\net8.0-windows\IptvPlayer.exe"
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Security

$appData = Join-Path $env:APPDATA "IptvPlayer"; New-Item -ItemType Directory -Force $appData | Out-Null
$enc = [Convert]::ToBase64String([System.Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes("test"), $null, 'CurrentUser'))
# add/refresh the mock line without touching other saved lines (python: PS 5.1 mangles JSON arrays)
$env:SOAK_ENC = $enc
python -I -c "import json,os;p=os.path.join(os.environ['APPDATA'],'IptvPlayer','profiles.json');d=json.load(open(p,encoding='utf-8-sig')) if os.path.exists(p) else [];d=[x for x in d if '127.0.0.1' not in x['ServerUrl']]+[dict(Name='test@http://127.0.0.1:8089',ServerUrl='http://127.0.0.1:8089',Username='test',PasswordEncrypted=os.environ['SOAK_ENC'],BackupServers='')];json.dump(d,open(p,'w',encoding='utf-8'),indent=2)"
$set = [pscustomobject]@{ Volume=0; InfoPanelVisible=$true; LastTab="Live"; LastCategoryId=$CategoryId; LastStreamId=$StreamId; LastProfileKey=$ProfileKey; BufferMs=$BufferMs; UseRelay=[bool]$Relay; AutoSwitchFeeds=[bool]$AutoFeeds; AutoCheckUpdates=$false } | ConvertTo-Json
[IO.File]::WriteAllText("$appData\settings.json", $set)

Get-Process IptvPlayer -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
$logFile = Join-Path $appData ("logs\" + (Get-Date -Format yyyy-MM-dd) + ".log")
$logStart = if (Test-Path $logFile) { (Get-Content $logFile).Count } else { 0 }

$proc = Start-Process $Exe -PassThru
$root = [System.Windows.Automation.AutomationElement]::RootElement
$cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $proc.Id)
$win = $null; for ($i=0; $i -lt 30 -and -not $win; $i++) { Start-Sleep -Milliseconds 500; $win = $root.FindFirst('Children', $cond) }
if (-not $win) { throw "window not found" }
function Find($id) { $c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id); $win.FindFirst('Descendants', $c) }
function Txt($id) { $e = Find $id; if ($e) { $e.Current.Name } else { "" } }
(Find "ConnectBtn").GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()

# wait for first frames
$t0 = Get-Date
do { Start-Sleep 1; $f = Txt "StatFrames" } while ((-not $f -or $f -notmatch '^\d' -or $f.StartsWith("0 ")) -and ((Get-Date) - $t0).TotalSeconds -lt 40)
"first picture after $([int]((Get-Date) - $t0).TotalSeconds) s   (relay=$Relay buffer=${BufferMs}ms)"

$frozen = 0; $longest = 0; $run = 0; $prev = -1
for ($s = 0; $s -lt $Seconds; $s++) {
  Start-Sleep 1
  $txt = Txt "StatFrames"
  $shown = 0; [void][int]::TryParse((($txt -split '/')[0] -replace '[^\d]', ''), [ref]$shown)
  if ($prev -ge 0 -and $shown -le $prev -and $shown -ge 0) { $frozen++; $run++; if ($run -gt $longest) { $longest = $run } } else { $run = 0 }
  # a restart resets the counter to 0: treat a drop as "not frozen" only if it moves again next second
  $prev = $shown
  if ($s % 15 -eq 14) { "[{0,3}s] health='{1}' link='{2}' cuts='{3}' frames={4} feed='{5}'" -f ($s+1), (Txt "HealthText"), (Txt "StatLink"), (Txt "StatRecoveries"), $txt, $(if ($fb = Find "FeedBtn") { $fb.Current.Name } else { "" }), (Txt "StatResolution"), (Txt "StatVideo") }
}
""
"RESULT relay=$Relay buffer=${BufferMs}ms: frozen $frozen of $Seconds s, longest freeze $longest s"
"cuts survived: $(Txt 'StatRecoveries')"
"--- app log ---"
if (Test-Path $logFile) { Get-Content $logFile | Select-Object -Skip $logStart }
$proc | Stop-Process -Force
