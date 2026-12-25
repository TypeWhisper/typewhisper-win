# A plugin download over a connection that goes silent, on the plugin's page in Discover.
. $PSScriptRoot\common.ps1
window; Start-Sleep 4
function names { items | ForEach-Object { $_.Current.Name } | Where-Object { $_ } | Select-Object -Unique }
function pick($name) {
  $e = items | Where-Object { $_.Current.Name -like $name } | Select-Object -First 1; if (-not $e) { "   no '$name'"; return }
  $walk = [System.Windows.Automation.TreeWalker]::ControlViewWalker; $o = $null
  for ($up = 0; $up -lt 6 -and $e; $up++) {
    if ($e.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$o)) { $o.Invoke(); "   invoked '$name'"; Start-Sleep 2; return }
    if ($e.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$o)) { $o.Select(); Start-Sleep -Milliseconds 400; try { $e.SetFocus() } catch { }; [System.Windows.Forms.SendKeys]::SendWait('{ENTER}'); "   selected '$name' and pressed Enter"; Start-Sleep 2; return }
    $e = $walk.GetParent($e)
  }
  "   '$name' cannot be opened"
}
function status { (names | Where-Object { $_ -match 'Installation failed|Available$|Installing|Downloading|download|Installed|cancel' }) -join ' | ' }
pick '*Discover*'; Start-Sleep 5; shot '00-discover'; "== first names: $((names | Select-Object -First 60) -join ' | ')"
pick 'Whisper (Local)*'; shot '01-page'; "== page: $(status)"
pick 'Marketplace primary action*'; $sw = [Diagnostics.Stopwatch]::StartNew(); Start-Sleep 12; shot '02-downloading'; "== after 12 s: $(status)"
$button = { $e = items | Where-Object { $_.Current.Name -like 'Marketplace primary action*' } | Select-Object -First 1; $e -and $e.Current.IsEnabled }
while ($sw.Elapsed.TotalSeconds -lt 130 -and -not (& $button)) { Start-Sleep 1 }
"== download over after $([int]$sw.Elapsed.TotalSeconds) s: $(status)"; shot '03-after-the-silence'
Remove-Item C:\silent; pick 'Marketplace primary action*'; $sw.Restart()
while ($sw.Elapsed.TotalSeconds -lt 60 -and -not (Test-Path "$app\Data\PluginData\com.typewhisper.whisper-cpp\settings.json")) { Start-Sleep 1 }
Start-Sleep 3; "== second try, after $([int]$sw.Elapsed.TotalSeconds) s: $((names | Select-Object -First 80) -join ' | ')"; shot '04-second-try'
stop
