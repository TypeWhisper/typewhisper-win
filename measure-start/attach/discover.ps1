# What the app says when a plugin download goes silent, when the server never answers, and when the user cancels.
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
# Waits for an enabled button and says what the page shows then.
function enabled($name) { @(items | Where-Object { $_.Current.Name -like $name -and $_.Current.IsEnabled }).Count }
function wait($title, $name, $seconds) {
  $sw = [Diagnostics.Stopwatch]::StartNew(); while ($sw.Elapsed.TotalSeconds -lt $seconds -and -not (enabled $name)) { Start-Sleep -Milliseconds 500 }
  "== ${title}: $(if (enabled $name) { "over after $([int]$sw.Elapsed.TotalSeconds) s" } else { "STILL WAITING after $seconds s" }): $(new)"
}
function new { (names | Where-Object { $_ -notin $script:base }) -join ' | ' }
$go = 'Marketplace primary action*'
pick '*Discover*'; Start-Sleep 5; $script:base = names
$box = items | Where-Object { $_.Current.Name -eq 'Search integrations' } | Select-Object -First 1
$box.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('Whisper (Local)'); Start-Sleep 2; shot '00-discover'
pick 'Whisper (Local)*'; "== page: $(new)"; shot '01-page'
pick $go; Start-Sleep 8; "== after 8 s: $(new)"; shot '02-downloading'
wait 'Discover, silent' $go 110; shot '03-discover-silent'
pick $go; Start-Sleep 6; pick 'Cancel installation'; Start-Sleep 2; "== Discover, cancelled: $(new)"; shot '04-discover-cancelled'
New-Item -ItemType File C:\mute -Force | Out-Null
pick $go; wait 'Discover, no answer' $go 80; shot '05-discover-no-answer'; if (-not (enabled $go)) { pick 'Cancel installation' }
Remove-Item C:\mute, C:\silent; pick $go
$sw = [Diagnostics.Stopwatch]::StartNew(); while ($sw.Elapsed.TotalSeconds -lt 60 -and -not (Test-Path "$app\Data\PluginData\com.typewhisper.whisper-cpp")) { Start-Sleep 1 }
Start-Sleep 3; "== Discover, next try without the fault, after $([int]$sw.Elapsed.TotalSeconds) s: $(new)"; shot '06-discover-next-try'
# The first setup, at the step that installs Parakeet.
New-Item -ItemType File C:\silent -Force | Out-Null
pick 'Settings category General'; [IO.File]::WriteAllText("$app\Data\setup.json", '{"Step":3,"Completed":false}'); press 'Open setup wizard'; Start-Sleep 2; $script:base = names
"== setup: $($script:base -join ' | ')"; shot '10-setup'
press 'Install NVIDIA Parakeet'; Start-Sleep 5; shot '11-setup-downloading'
wait 'setup, silent' 'Retry installation' 110; shot '12-setup-silent'
press 'Retry installation'; Start-Sleep 5; press 'Cancel installation'; wait 'setup, cancelled' 'Retry installation' 10; shot '13-setup-cancelled'
New-Item -ItemType File C:\mute -Force | Out-Null
press 'Retry installation'; wait 'setup, no answer' 'Retry installation' 80; shot '14-setup-no-answer'
stop
