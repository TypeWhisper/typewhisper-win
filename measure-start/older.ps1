# Can an older runtime, loaded first from the app's folder, break a plugin that brings a newer one?
$found = Get-ChildItem 'C:\Program Files', 'C:\Program Files (x86)', 'C:\hostedtoolcache', 'C:\Strawberry', 'C:\tools', 'C:\ProgramData\chocolatey' -Recurse -Filter msvcp140.dll -ErrorAction SilentlyContinue |
  Where-Object { $_.FullName -notmatch 'arm64|\\x86\\|onecore|debug' -and (Test-Path (Join-Path $_.DirectoryName 'vcruntime140.dll')) } |
  ForEach-Object { $b = [IO.File]::ReadAllBytes($_.FullName); $pe = [BitConverter]::ToInt32($b, 60); [pscustomobject]@{ Version = [version]($_.VersionInfo.FileVersion -replace '[^0-9.].*$'); Dir = $_.DirectoryName; X64 = [BitConverter]::ToUInt16($b, $pe + 4) -eq 0x8664 } } | Where-Object X64 | Sort-Object Version
$found | ForEach-Object { "found $($_.Version) $($_.Dir)" }
$old = $found | Select-Object -First 1
New-Item -ItemType Directory C:\oldrt -Force | Out-Null; Copy-Item "$($old.Dir)\msvcp140.dll", "$($old.Dir)\vcruntime140.dll" C:\oldrt; if (Test-Path "$($old.Dir)\vcruntime140_1.dll") { Copy-Item "$($old.Dir)\vcruntime140_1.dll" C:\oldrt }
"older runtime: $($old.Version)"
$env:DOTNET_STARTUP_HOOKS = (Get-ChildItem measure-hook\bin\Release -Recurse -Filter hook.dll | Select-Object -First 1).FullName; $env:VCRT_PRELOAD = 'C:\oldrt'
