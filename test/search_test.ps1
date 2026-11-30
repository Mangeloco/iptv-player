# Category + channel search through the real UI. Browses only (nothing plays), so it's safe on a 1-connection line.
#   powershell -File test\search_test.ps1 -ServerMatch <part of your server URL>
param(
  [string]$Exe = "C:\Users\Loco\.openclaw\workspace\iptv-player\bin\Release\net8.0-windows\IptvPlayer.exe",
  [string]$ServerMatch = ""
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type @"
using System; using System.Runtime.InteropServices;
public class FG6 { [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l); }
"@
$A = [System.Windows.Automation.AutomationElement]
$appData = Join-Path $env:APPDATA "IptvPlayer"
$prof = (Get-Content "$appData\profiles.json" -Raw | ConvertFrom-Json) | ForEach-Object { $_ } | Where-Object { $_.ServerUrl -like "*$ServerMatch*" } | Select-Object -First 1
[IO.File]::WriteAllText("$appData\settings.json", (@{ Volume=0; LastTab="Live"; LastCategoryId=""; LastStreamId=""; LastProfileKey="$($prof.Username)@$($prof.ServerUrl)"; AutoCheckUpdates=$false } | ConvertTo-Json))
Get-Process IptvPlayer -ErrorAction SilentlyContinue | Stop-Process -Force
$proc = Start-Process $Exe -PassThru
$cond = New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $proc.Id)
$win = $null; for ($i = 0; $i -lt 40 -and -not $win; $i++) { Start-Sleep -Milliseconds 500; $win = $A::RootElement.FindFirst('Children', $cond) }
function Find($id) { $c = New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty, $id); $win.FindFirst('Descendants', $c) }
function Txt($id) { $e = Find $id; if ($e) { $e.Current.Name } else { "" } }
function Set-Text($id, $text) { (Find $id).GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($text); Start-Sleep -Milliseconds 700 }
# row names: ListBoxItem names are the bound object's ToString, so read the TextBlocks inside each row
function Rows($id, $max = 8) {
  $l = Find $id; if (-not $l) { return @() }
  @($l.FindAll('Children', [System.Windows.Automation.Condition]::TrueCondition) | Select-Object -First $max | ForEach-Object {
    $tb = $_.FindFirst('Descendants', (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text))); if ($tb) { $tb.Current.Name } })
}
function Count($id) { $l = Find $id; if (-not $l) { 0 } else { @($l.FindAll('Children', [System.Windows.Automation.Condition]::TrueCondition)).Count } }
function Show($label) { "{0,-34} header '{1}'  -> {2}" -f $label, (Txt CategoryHeader), ((Rows CategoryList) -join ' | ') }

(Find "ConnectBtn").GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
$t = Get-Date; while ((Txt "StatusText") -notmatch 'categories|guide' -and ((Get-Date) - $t).TotalSeconds -lt 60) { Start-Sleep 1 }
Start-Sleep 2
"connected; first category loaded: '$(Txt ListHint)'"
Set-Text "CategorySearchBox" "bein";          Show "categories 'bein'"
Set-Text "CategorySearchBox" "bein 4k";       Show "categories 'bein 4k' (two words)"
Set-Text "CategorySearchBox" "ARAB sport";    Show "categories 'ARAB sport' (case)"
$before = Txt ListHint
Set-Text "CategorySearchBox" "zzzz";          Show "categories 'zzzz' (no match)"
"   channel list untouched while filtering: $((Txt ListHint) -eq $before)"
Set-Text "CategorySearchBox" "arab sport"
(Find "CategorySearchBox").SetFocus(); $h = [IntPtr]$win.Current.NativeWindowHandle; [FG6]::PostMessage($h, 0x100, [IntPtr]0x0D, [IntPtr]1) | Out-Null; [FG6]::PostMessage($h, 0x101, [IntPtr]0x0D, [IntPtr]0xC0000001) | Out-Null
Start-Sleep 4
"Enter opens first match: list now '$(Txt ListHint)'"
Set-Text "SearchBox" "alkass 4k";             "channels 'alkass 4k' (two words): list says '$(Txt ListHint)'"
Set-Text "SearchBox" "";                      "channels search cleared: list says '$(Txt ListHint)'"
Set-Text "CategorySearchBox" "";              Show "categories search cleared"
(Find "TabMovies").GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep 4
"movies tab: category search box = '$(Txt CategorySearchBox)' (cleared on tab switch), header '$(Txt CategoryHeader)'"
Set-Text "CategorySearchBox" "theatre";       Show "movies 'theatre' (accents)"
Set-Text "CategorySearchBox" "4k";            Show "movies '4k'"
$proc | Stop-Process -Force
