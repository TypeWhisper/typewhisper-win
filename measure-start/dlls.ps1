# Which native files of the published packages load with and without the Visual C++ runtime in System32?
$exe = (Get-ChildItem measure-start\bin\Release -Recurse -Filter prepare.exe | Select-Object -First 1).FullName
$path = $env:PATH; $env:PATH = "C:\Windows\System32;C:\Windows"
$files = @(Get-ChildItem C:\profile\PluginPackages, C:\native -Recurse -Include *.dll -ErrorAction SilentlyContinue | Where-Object { $_.FullName -match '\\(runtimes|native|Dependencies)' -and $_.FullName -notmatch 'arm64|win-x86' -and $_.Name -notmatch '^(msvcp|vcruntime|vcomp)' })
function Probe { $files | ForEach-Object -ThrottleLimit 4 -Parallel { [pscustomobject]@{ File = $_.FullName; Result = (& $using:exe --dll $_.FullName 2>&1 | Out-String).Trim() } } }
./measure-start/runtime.ps1 show; $with = Probe
./measure-start/runtime.ps1 hide; $without = Probe
./measure-start/runtime.ps1 show; $env:PATH = $path
foreach ($file in $files) {
  $a = ($with | Where-Object File -eq $file.FullName).Result; $b = ($without | Where-Object File -eq $file.FullName).Result
  $short = $file.FullName -replace '^.*\\packages\\[^\\]+\\', '' -replace '^C:\\', ''
  $package = if ($file.FullName -match '\\packages\\([^\\]+)\\') { (Get-Content "C:\profile\PluginPackages\packages\$($matches[1])\manifest.json" -Raw | ConvertFrom-Json).id } else { 'download' }
  "{0} | {1} | with: {2} | without: {3}" -f $package, $short, $a, $b
}
