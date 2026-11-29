# Channel-switch + relay re-attach smoke test (run against the mock panel, no chaos needed).
param([string]$Exe = "C:\Users\Loco\.openclaw\workspace\iptv-player\bin\Release\net8.0-windows\IptvPlayer.exe")
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
Add-Type @"
using System; using System.Runtime.InteropServices;
public class FG2 { [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h); [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l); }
"@
Get-Process IptvPlayer -ErrorAction SilentlyContinue | Stop-Process -Force
$logFile = Join-Path $env:APPDATA ("IptvPlayer\logs\" + (Get-Date -Format yyyy-MM-dd) + ".log")
$logStart = if (Test-Path $logFile) { (Get-Content $logFile).Count } else { 0 }
$proc = Start-Process $Exe -PassThru
$root = [System.Windows.Automation.AutomationElement]::RootElement
$cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $proc.Id)
$win = $null; for ($i=0; $i -lt 30 -and -not $win; $i++) { Start-Sleep -Milliseconds 500; $win = $root.FindFirst('Children', $cond) }
function Find($id) { $c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id); $win.FindFirst('Descendants', $c) }
function Txt($id) { $e = Find $id; if ($e) { $e.Current.Name } else { "" } }
# PostMessage works even when the desktop is locked (SendKeys does not)
function Enter { $h=[IntPtr]$win.Current.NativeWindowHandle; [FG2]::PostMessage($h,0x100,[IntPtr]0x0D,[IntPtr]0x001C0001) | Out-Null; [FG2]::PostMessage($h,0x101,[IntPtr]0x0D,[IntPtr]0xC01C0001) | Out-Null }
function Click($id) { (Find $id).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
Click "ConnectBtn"; Start-Sleep 10
"1) playing: '$(Txt NowPlayingChannel)' frames=$(Txt StatFrames) link='$(Txt StatLink)'"
Click "BufferBtn"; Start-Sleep 9
"2) after buffer change to '$((Find 'BufferBtn').Current.Name)': frames=$(Txt StatFrames) health='$(Txt HealthText)'"
$list = Find "ChannelList"
$items = $list.FindAll('Children', [System.Windows.Automation.Condition]::TrueCondition)
$items[1].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
[FG2]::SetForegroundWindow([IntPtr]$win.Current.NativeWindowHandle) | Out-Null; Start-Sleep -Milliseconds 300
$items[1].SetFocus(); Enter; Start-Sleep 9
"3) zapped to: '$(Txt NowPlayingChannel)' frames=$(Txt StatFrames) health='$(Txt HealthText)' link='$(Txt StatLink)'"
$items[0].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); $items[0].SetFocus(); Enter; Start-Sleep 9
"4) zapped back: '$(Txt NowPlayingChannel)' frames=$(Txt StatFrames) health='$(Txt HealthText)'"
Click "StopBtn"; Start-Sleep 2
"5) stopped: '$(Txt NowPlayingChannel)'"
"--- log ---"; Get-Content $logFile | Select-Object -Skip $logStart
$proc | Stop-Process -Force
