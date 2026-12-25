# Moves the Vulkan loader of the graphics driver out of the way, or back.
param([ValidateSet('hide', 'show')][string]$Do)
$file = 'C:\Windows\System32\vulkan-1.dll'
if ($Do -eq 'hide' -and (Test-Path $file)) { takeown /f $file /a | Out-Null; icacls $file /grant '*S-1-5-32-544:F' | Out-Null; Rename-Item $file 'vulkan-1.dll.hidden' -ErrorAction Stop }
elseif ($Do -eq 'show' -and (Test-Path "$file.hidden")) { Rename-Item "$file.hidden" 'vulkan-1.dll' }
Write-Output "vulkan-1.dll in System32: $(Test-Path $file); on the path: $((where.exe vulkan-1.dll 2>$null) -join ', ')"
