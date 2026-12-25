# Six requests to Voxtral right after each other: which answers does the app give?
param([string]$App)
$data = "$App\Data"; & ./measure-start/runtime.ps1 show | Out-Null
Add-Type -AssemblyName System.Speech
$voice = New-Object System.Speech.Synthesis.SpeechSynthesizer
$voice.SetOutputToWaveFile('C:\speech.wav', (New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(16000, 'Sixteen', 'Mono'))); $voice.Speak('The quick brown fox.'); $voice.Dispose()
$p = Start-Process "$App\current\TypeWhisper.exe" -PassThru
for ($i = 0; $i -lt 600 -and -not (Test-Path "$data\api-discovery.json"); $i++) { Start-Sleep -Milliseconds 100 }
Start-Sleep -Milliseconds 300; $base = (Get-Content "$data\api-discovery.json" -Raw | ConvertFrom-Json).base_url
foreach ($try in 1..6) {
  $sw = [Diagnostics.Stopwatch]::StartNew()
  try { $r = (Invoke-RestMethod "$base/v1/transcribe?engine=voxtral-local&model=voxtral-mini-4b-realtime-q4&await_download=1" -Method Post -InFile C:\speech.wav -ContentType 'audio/wav' -TimeoutSec 200).text } catch { $r = "refused: $($_.ErrorDetails.Message)" }
  "== $App request $try, $($sw.ElapsedMilliseconds) ms: $r"
}
Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; Get-Process TypeWhisper* -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 1
