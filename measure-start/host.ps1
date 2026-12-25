# One round: every plugin in one process of the app's plugin host.
param([string]$Label, [string[]]$Ids, [string]$Preload = '')
$exe = (Get-ChildItem measure-start\bin\Release -Recurse -Filter prepare.exe | Select-Object -First 1).FullName
$path = $env:PATH; $env:PATH = 'C:\Windows\System32;C:\Windows;C:\Program Files\dotnet'; $env:RUN_LABEL = $Label
if ($Preload) { $env:DOTNET_STARTUP_HOOKS = (Get-ChildItem measure-hook\bin\Release -Recurse -Filter hook.dll | Select-Object -First 1).FullName; $env:VCRT_PRELOAD = $Preload }
& $exe --run C:\profile @Ids
"== $Label | exit $LASTEXITCODE"
$env:PATH = $path; Remove-Item Env:DOTNET_STARTUP_HOOKS, Env:VCRT_PRELOAD -ErrorAction SilentlyContinue
