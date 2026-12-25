# Collects the 14.29 runtime of Visual Studio 2019 in C:\oldrt.
$redist = Get-ChildItem 'C:\Program Files\Microsoft Visual Studio\*\*\VC\Redist\MSVC\14.2*\x64' -Directory | Select-Object -First 1
New-Item -ItemType Directory C:\oldrt -Force | Out-Null
Get-ChildItem $redist.FullName -Recurse -Filter *.dll | Where-Object { $_.DirectoryName -match '\.(CRT|OpenMP)$' -and $_.DirectoryName -notmatch 'debug' } | Copy-Item -Destination C:\oldrt -Force
"older runtime: $((Get-Item C:\oldrt\msvcp140.dll).VersionInfo.FileVersion): $((Get-ChildItem C:\oldrt).Name -join ', ')"
