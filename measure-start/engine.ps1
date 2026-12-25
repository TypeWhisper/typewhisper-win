# The real app asks one engine for a text: first without the Visual C++ runtime in System32, then with it.
param([string]$Engine, [string]$Model, [string[]]$States = @('hide', 'show'), [string]$App = 'C:\before', [string]$Label = '', [switch]$Delete, [switch]$Same)
$data = "$app\Data"; $path = $env:PATH; $env:PATH = "C:\Windows\System32;C:\Windows;C:\Program Files\dotnet"
Add-Type -AssemblyName System.Speech
$voice = New-Object System.Speech.Synthesis.SpeechSynthesizer
$voice.SetOutputToWaveFile('C:\speech.wav', (New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(16000, 'Sixteen', 'Mono')))
$voice.Speak('The quick brown fox jumps over the lazy dog.'); $voice.Dispose()
foreach ($state in $States) {
  & ./measure-start/runtime.ps1 $state
  Remove-Item "$data\diagnostics.jsonl", "$data\api-discovery.json" -ErrorAction SilentlyContinue
  $p = Start-Process "$app\current\TypeWhisper.exe" -PassThru
  for ($i = 0; $i -lt 600 -and -not (Test-Path "$data\api-discovery.json") -and -not $p.HasExited; $i++) { Start-Sleep -Milliseconds 100 }
  if ($p.HasExited) { "$state : app exited $($p.ExitCode)"; continue }
  Start-Sleep -Milliseconds 300; $base = (Get-Content "$data\api-discovery.json" -Raw | ConvertFrom-Json).base_url
  try { $r = (Invoke-RestMethod "$base/v1/models/load" -Method Post -ContentType 'application/json' -Body (@{ engine = $Engine; model = $Model } | ConvertTo-Json) -TimeoutSec 300 | ConvertTo-Json -Compress) } catch { $r = "refused: $($_.ErrorDetails.Message)" }
  "== $Label $Engine, runtime ${state}: load says $r"
  if ($Delete) { try { $r = (Invoke-RestMethod "$base/v1/models?engine=$Engine&model=$Model" -Method Delete -TimeoutSec 120 | ConvertTo-Json -Compress) } catch { $r = "refused: $($_.ErrorDetails.Message)" }; "== $Label $Engine, runtime ${state}: delete says $r" }
  foreach ($try in 1, 2) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    try { $r = (Invoke-RestMethod "$base/v1/transcribe?engine=$Engine&model=$Model$(if (-not $Same) { '&await_download=1' })" -Method Post -InFile C:\speech.wav -ContentType 'audio/wav' -TimeoutSec 900).text } catch { $r = "refused: $($_.Exception.Message) $($_.ErrorDetails.Message)" }
    "== $Label $Engine, runtime $state, request $try, $([int]$sw.Elapsed.TotalSeconds) s: $r"
  }
  try { $r = (Invoke-RestMethod "$base/v1/models/load" -Method Post -ContentType 'application/json' -Body (@{ engine = $Engine; model = $Model } | ConvertTo-Json) -TimeoutSec 300 | ConvertTo-Json -Compress) } catch { $r = "refused: $($_.ErrorDetails.Message)" }
  "== $Label $Engine, runtime ${state}: load after the download says $r"
  $modules = Get-Process TypeWhisper* | ForEach-Object { $_.Modules } | Where-Object { $_.ModuleName -match '^(msvcp|vcruntime|vcomp|ggml|whisper|transcribe|onnx)' } | ForEach-Object FileName | Sort-Object -Unique
  "   loaded: $(($modules | ForEach-Object { $_ -replace '^.*\\packages\\[^\\]+\\', '' -replace '^.*PluginData\\', '' }) -join ', ')"
  Get-Content "$data\diagnostics.jsonl" | Select-String -Pattern 'startup' -NotMatch | Select-Object -Last 14 | ForEach-Object { "   " + $_.Line.Substring(0, [Math]::Min(700, $_.Line.Length)) }
  Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; Get-Process TypeWhisper* -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 1
}
$env:PATH = $path
