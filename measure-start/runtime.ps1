# Moves the Visual C++ runtime of the machine out of the way, or back.
param([ValidateSet('hide', 'show')][string]$Do)
foreach ($dir in 'C:\Windows\System32', 'C:\Windows\SysWOW64') {
  foreach ($name in 'msvcp140.dll', 'msvcp140_1.dll', 'msvcp140_2.dll', 'msvcp140_atomic_wait.dll', 'msvcp140_codecvt_ids.dll', 'vcruntime140.dll', 'vcruntime140_1.dll', 'vcruntime140_threads.dll', 'vcomp140.dll', 'concrt140.dll') {
    $file = Join-Path $dir $name
    if ($Do -eq 'hide' -and (Test-Path $file)) {
      takeown /f $file /a | Out-Null; icacls $file /grant '*S-1-5-32-544:F' | Out-Null
      Rename-Item $file "$name.hidden" -ErrorAction Stop
    } elseif ($Do -eq 'show' -and (Test-Path "$file.hidden")) { Rename-Item "$file.hidden" $name }
  }
}
Write-Output "System32 now has: $((Get-ChildItem C:\Windows\System32\* -Include 'msvcp140*.dll', 'vcruntime140*.dll', 'vcomp140.dll').Name -join ', ')"
