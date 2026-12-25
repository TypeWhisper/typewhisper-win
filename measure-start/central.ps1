# Would the runtime in the app's folder be enough for the published packages?
$ErrorActionPreference = 'Continue'
$redist = (Get-ChildItem 'C:\Program Files\Microsoft Visual Studio\*\*\VC\Redist\MSVC\*\x64\Microsoft.VC*.CRT' | Sort-Object FullName | Select-Object -Last 1).FullName
"new runtime: $redist"
$hook = (Get-ChildItem measure-hook\bin\Release -Recurse -Filter hook.dll | Select-Object -First 1).FullName
$probe = Split-Path (Get-ChildItem measure-start\bin\Release -Recurse -Filter prepare.exe | Select-Object -First 1).FullName
$names = 'vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll', 'msvcp140_1.dll', 'vcomp140.dll'
$path = $env:PATH; $env:PATH = 'C:\Windows\System32;C:\Windows'
$files = @(Get-ChildItem C:\profile\PluginPackages -Recurse -Include 'llama.dll', 'ggml-base.dll', 'onnxruntime.dll' | Where-Object { $_.FullName -match 'win-x64' })
function Probe($label) { foreach ($f in $files) { $short = $f.FullName -replace '^.*\\packages\\[^\\]+\\', ''; "dll | $label | $short | " + (& "$probe\prepare.exe" --dll $f.FullName 2>&1 | Out-String).Trim() } }
./measure-start/runtime.ps1 hide
Probe 'nothing'
foreach ($n in $names) { Copy-Item (Get-Item "$redist\$n", "$($redist -replace 'CRT$', 'OpenMP')\$n" -ErrorAction SilentlyContinue)[0] $probe }
Probe 'beside the exe'
$env:DOTNET_STARTUP_HOOKS = $hook; $env:VCRT_PRELOAD = $probe
Probe 'beside the exe, loaded first'
$env:DOTNET_STARTUP_HOOKS = ''; $env:VCRT_PRELOAD = ''
New-Item -ItemType Directory C:\appdir -Force | Out-Null; foreach ($n in $names) { Copy-Item "$probe\$n" C:\appdir }
Add-Type 'using System.Runtime.InteropServices; public static class K { [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool SetDllDirectory(string p); }'
$exe = (Get-ChildItem C:\profile -Recurse -Filter copilot-runtime.exe | Select-Object -First 1).FullName
function Run($label) {
  $i = New-Object Diagnostics.ProcessStartInfo $exe, '--version'; $i.UseShellExecute = $false; $i.WorkingDirectory = 'C:\'
  $p = [Diagnostics.Process]::Start($i); if (-not $p.WaitForExit(20000)) { $p.Kill(); "copilot | $label | runs" } else { "copilot | $label | exit code 0x{0:X8}" -f $p.ExitCode }
}
Run 'nothing'
[K]::SetDllDirectory('C:\appdir') | Out-Null; Run 'folder set with SetDllDirectory in the parent'; [K]::SetDllDirectory($null) | Out-Null
$env:PATH = 'C:\appdir;C:\Windows\System32;C:\Windows'; Run 'folder on PATH'
$env:PATH = $path; ./measure-start/runtime.ps1 show
