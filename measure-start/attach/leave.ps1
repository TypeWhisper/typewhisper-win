# Do views give up what they attached when they really leave? Pages, plugin pages and the window.
. $PSScriptRoot\common.ps1
window; Start-Sleep 6
$names = @(items | ForEach-Object { $_.Current.Name } | Where-Object { $_ -like 'Settings category *' -or $_ -like 'Settings integration *' } | Select-Object -Unique)
"== $($names.Count) pages"
foreach ($n in $names) { $e = find $n; if ($e) { push $e; Start-Sleep -Milliseconds 900; "== {0,-50} {1}" -f $n, (audit) } else { "== $n not found" } }
shot 'last-page'
function swap($a, $b) {
  $x = find $a; $y = find $b; $seen = @()
  for ($i = 0; $i -lt 20; $i++) { push $x; Start-Sleep -Milliseconds 700; push $y; Start-Sleep -Milliseconds 700; $seen += ((audit) -replace 'attached=(\d+) gone=(\d+).*', '$1/$2') }
  "== 20 times '$a' and '$b', attached/gone after each: $($seen -join ' ')"
}
swap 'Settings category General' 'Settings category Dictation'
swap 'Settings category General' 'Settings integration Whisper*'
swap 'Settings integration Gemma*' 'Settings integration Whisper*'
swap 'Settings category Premium' 'Settings category Sync & backup'
$seen = @()
for ($i = 0; $i -lt 6; $i++) {
  push (find 'Settings integration Whisper*'); Start-Sleep 1; $open = audit
  push (find 'Close settings'); Start-Sleep 2; $closed = audit
  $seen += "open $($open -replace 'attached=(\d+) gone=(\d+).*', '$1/$2') closed $($closed -replace 'attached=(\d+) gone=(\d+).*', '$1/$2');"
  Start-Process "$app\current\TypeWhisper.exe"; Start-Sleep 2; window; Start-Sleep 1
}
"== window closed and opened 6 times, attached/gone: $($seen -join ' ')"
push (find 'Close settings'); Start-Sleep 2; "== window closed at the end: $(audit)"
stop
# The log: every view gives up exactly once for each time it attached.
$on = @{}; $wrong = 0; $kept = 0; $attached = 0; $detached = 0; $twice = 0
foreach ($line in Get-Content C:\attach.log) {
  if ($line -match ' attach (\S+)') { $attached++; if ($on[$matches[1]]) { $wrong++ }; $on[$matches[1]] = $true }
  elseif ($line -match ' detach (\S+) (\S+)') { $detached++; if ($matches[2] -ne 'once') { $twice++ }; $on[$matches[1]] = $false }
  elseif ($line -match ' unloaded (\S+) isLoaded=True') { $kept++ }
}
"== $attached times attached, $detached times detached, $twice detached twice, $wrong attached twice, $kept times Unloaded while loaded, still attached at the end: $(@($on.GetEnumerator() | Where-Object Value | ForEach-Object Key) -join ' ')"
"== views that reported Unloaded while loaded: $(@(Get-Content C:\attach.log | Where-Object { $_ -match 'isLoaded=True' } | ForEach-Object { ($_ -split ' ')[2] -replace '#.*', '' } | Group-Object | ForEach-Object { "$($_.Name) $($_.Count)" }) -join ', ')"
Copy-Item C:\attach.log C:\shots
