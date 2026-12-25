# The buttons of the three other model pages after a download and after saving.
. $PSScriptRoot\common.ps1
window; Start-Sleep 6
function texts($file) { shot $file; items | ForEach-Object { $c = $_.Current; if ($c.Name -and $c.Name -notlike 'Settings *') { "     $($c.ControlType.ProgrammaticName -replace 'ControlType.', '') | $($c.Name.Substring(0, [Math]::Min(150, $c.Name.Length)))$(if (-not $c.IsEnabled) { ' (off)' })" } } | Select-Object -Unique }
"== local language models"
press 'Settings integration Gemma*'; Start-Sleep 3; texts 'gemma-1'
$load = @(items | Where-Object { $_.Current.Name -like 'Download and load *' } | ForEach-Object { $_.Current.Name })[0]; $model = $load -replace '^Download and load ', ''
press $load; "== Gemma: $model downloaded and loaded: $(until 'Unload model' 240)"; texts 'gemma-2'
press 'Unload model'; "== Gemma: after 'Unload model', 'Load' offered: $(until "Load $model" 30)"
press "Load $model"; "== Gemma: after 'Load', 'Unload model' offered: $(until 'Unload model' 90)"
press 'Save settings'; Start-Sleep 4; "== Gemma: after 'Save settings', 'Unload model' offered: $(until 'Unload model' 20)"
press 'Unload model'; "== Gemma: after saving and 'Unload model', 'Load' offered: $(until "Load $model" 30)"; texts 'gemma-3'
"== speech output"
press 'Settings integration Super*'; Start-Sleep 3; texts 'speech-1'
press 'Accept * model license'; Start-Sleep 2; press 'Download & Load'
"== speech: downloaded and loaded: $(until 'Unload model' 240)"; texts 'speech-2'
press 'Unload model'; "== speech: after 'Unload model', 'Load model' offered: $(until 'Load model' 30)"
press 'Save settings'; Start-Sleep 4
press 'Load model'; "== speech: after saving and 'Load model', 'Unload model' offered: $(until 'Unload model' 60)"; texts 'speech-3'
"== speaker detection"
press 'Settings integration *Nemotron*'; Start-Sleep 3; texts 'speaker-1'
press 'Download model'; "== speaker detection: downloaded: $(until 'Remove model' 240)"; texts 'speaker-2'
press 'Save settings'; Start-Sleep 4
press 'Remove model'; Start-Sleep 1; texts 'speaker-2b'; "== speaker detection: after 'Remove model', 'Download model' offered: $(until 'Download model' 30)"
press 'Download model'; "== speaker detection: second download, 'Remove model' offered: $(until 'Remove model' 240)"; texts 'speaker-3'
"== at the end: $(audit)"
stop; Copy-Item C:\attach.log C:\shots
