# The buttons of all four model pages after a setting was changed and saved.
. $PSScriptRoot\common.ps1
window; Start-Sleep 6
function status { items | Where-Object { $_.Current.ControlType.ProgrammaticName -match 'Button|CheckBox' -and $_.Current.Name -notlike 'Settings *' -and $_.Current.Name -notmatch '^(About|Minimize|Maximize|Close)' } | ForEach-Object { $_.Current.Name + $(if (-not $_.Current.IsEnabled) { ' (off)' }) } | Select-Object -Unique }
# Picks another option in a picker of the page, saves and says what happened.
function change($picker) {
  $before = @(Get-Content C:\attach.log -ErrorAction SilentlyContinue).Count
  press "$picker*"
  $o = items | Where-Object { $_.Current.Name -like "$picker* option *" -and $_.Current.ItemStatus -ne 'Selected' } | Select-Object -First 1
  if (-not $o) { "   NO OPTION in $picker"; return }
  "   chose '$($o.Current.Name)'"; push $o; Start-Sleep 1
  $save = find 'Save settings'; if (-not $save) { "   SAVE NOT OFFERED"; status | ForEach-Object { "      $_" }; return }
  push $save; Start-Sleep 5
  "   saved. $(@(Get-Content C:\attach.log | Select-Object -Skip $before | Where-Object { $_ -match 'isLoaded=True' } | ForEach-Object { ($_ -split ' ')[2] }) -join ' ') $(if (find 'Save settings') { 'Save still offered' })"
}
"== Whisper"; press 'Settings integration Whisper*'; Start-Sleep 3; status | ForEach-Object { "   $_" }
press 'Download model'; "== Whisper: after the download, 'Use model' offered: $(until 'Use model' 60)"
$pickers = @(items | Where-Object { $_.Current.ControlType.ProgrammaticName -match 'ComboBox' } | ForEach-Object { $_.Current.Name }); "   pickers: $($pickers -join ' | ')"
change ($pickers | Where-Object { $_ -notlike 'Model*' } | Select-Object -Last 1)
shot 'whisper'; status | ForEach-Object { "   $_" }
press 'Use model'; Start-Sleep 5; press 'Download model'; Start-Sleep 2; "== Whisper: after saving, a second download runs: $((has 'Cancel*') -gt 0 -or (has 'Downloading*') -gt 0)"; Start-Sleep 15
"== Gemma"; press 'Settings integration Gemma*'; Start-Sleep 3
$load = @(items | Where-Object { $_.Current.Name -like 'Download and load *' } | ForEach-Object { $_.Current.Name })[0]; $model = $load -replace '^Download and load ', ''
press $load; "== Gemma: loaded after the download: $(until 'Unload model' 240)"
change 'CPU threads'; shot 'gemma'; status | ForEach-Object { "   $_" }
if (find 'Unload model') { press 'Unload model'; "== Gemma: after saving and 'Unload model', 'Load' offered: $(until "Load $model" 30)" }
press "Load $model"; "== Gemma: after saving and 'Load', 'Unload model' offered: $(until 'Unload model' 90)"
"== speech output"; press 'Settings integration Super*'; Start-Sleep 3
press 'Accept * model license'; Start-Sleep 2; press 'Download & Load'; "== speech: loaded after the download: $(until 'Unload model' 240)"
change 'Quality'; shot 'speech'; status | ForEach-Object { "   $_" }
if (find 'Unload model') { press 'Unload model'; "== speech: after saving and 'Unload model', 'Load model' offered: $(until 'Load model' 30)" }
press 'Load model'; "== speech: after saving and 'Load model', 'Unload model' offered: $(until 'Unload model' 60)"
"== speaker detection"; press 'Settings integration *Nemotron*'; Start-Sleep 3
press 'Download model'; "== speaker detection: downloaded: $(until 'Remove model' 240)"
change 'Context'; shot 'speakers'; status | ForEach-Object { "   $_" }
press 'Remove model'; "== speaker detection: after saving and 'Remove model', 'Download model' offered: $(until 'Download model' 30)"
press 'Download model'; "== speaker detection: after that a second download, 'Remove model' offered: $(until 'Remove model' 240)"
"== at the end: $(audit)"
"== views that reported Unloaded while loaded: $(@(Get-Content C:\attach.log | Where-Object { $_ -match 'isLoaded=True' } | ForEach-Object { ($_ -split ' ')[2] }) -join ' ')"
stop; Copy-Item C:\attach.log C:\shots
