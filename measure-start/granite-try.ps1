# The plugin's Python and server without the app, with the runtime of the machine hidden or shown.
param([string]$App = 'C:\fix', [string[]]$States = @('hide', 'show'))
$data = "$App\Data\PluginData\com.typewhisper.granite-speech\managed-runtime"
$python = (Get-ChildItem $data -Recurse -Filter python.exe | Select-Object -First 1).FullName
$scripts = (Get-ChildItem "$App\Data\PluginPackages" -Recurse -Filter granite_speech_server.py | Select-Object -First 1).DirectoryName
foreach ($state in $States) {
  & ./measure-start/runtime.ps1 $state
  "== direct, runtime ${state}: $python"
  & $python (Resolve-Path ./measure-start/granite_try.py).Path $scripts $data C:\speech.wav 2>&1 | ForEach-Object { "$_" }
  "== direct, runtime ${state}: exit $LASTEXITCODE ($('0x{0:X8}' -f $LASTEXITCODE))"
}
