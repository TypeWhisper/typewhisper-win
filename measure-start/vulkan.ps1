# Moves the Vulkan loader of the graphics driver out of the way, or back.
param([ValidateSet('hide', 'show')][string]$Do)
$file = 'C:\Windows\System32\vulkan-1.dll'
if ($Do -eq 'hide' -and (Test-Path $file)) { takeown /f $file /a | Out-Null; icacls $file /grant '*S-1-5-32-544:F' | Out-Null; Rename-Item $file 'vulkan-1.dll.hidden' -ErrorAction Stop }
elseif ($Do -eq 'show' -and (Test-Path "$file.hidden")) { Rename-Item "$file.hidden" 'vulkan-1.dll' }
Write-Output "vulkan-1.dll in System32: $(Test-Path $file); elsewhere on the path: $(($env:PATH -split ';' | Where-Object { $_ -and $_ -notmatch 'System32$' -and (Test-Path (Join-Path $_ 'vulkan-1.dll')) }) -join ', ')"
