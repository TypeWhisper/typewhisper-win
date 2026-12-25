# Uses the real app while its local model still loads. Each situation gets a fresh start.
$ErrorActionPreference = 'Stop'; $app = 'C:\after'; $data = "$app\Data"; $log = "$data\diagnostics.jsonl"; $failed = 0
$settings = "$data\PluginData\com.typewhisper.sherpa-onnx\settings.json"; $policy = 'HKLM:\SOFTWARE\Policies\TypeWhisper'
Add-Type -AssemblyName System.Speech
$voice = New-Object System.Speech.Synthesis.SpeechSynthesizer
$voice.SetOutputToWaveFile('C:\speech.wav', (New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(16000, 'Sixteen', 'Mono')))
$voice.Speak('The quick brown fox jumps over the lazy dog.'); $voice.Dispose()
function Start-App {
  Remove-Item $log, "$data\api-discovery.json" -ErrorAction SilentlyContinue
  $script:p = Start-Process "$app\current\TypeWhisper.exe" -PassThru
  while (-not (Test-Path "$data\api-discovery.json")) { if ($p.HasExited) { throw 'app exited' }; Start-Sleep -Milliseconds 20 }
  Start-Sleep -Milliseconds 50
  $script:base = (Get-Content "$data\api-discovery.json" -Raw | ConvertFrom-Json).base_url
}
function Stop-App { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; $p.WaitForExit(); Start-Sleep -Milliseconds 700 }
function Loaded { (Get-Content $log -Raw) -match 'startup.model-loaded' }
function Models { Invoke-RestMethod "$base/v1/models" }
function Local { (Models).models | Where-Object full_id -eq 'local:parakeet-tdt-0.6b' }
function Transcribe($query = '') { $sw = [Diagnostics.Stopwatch]::StartNew(); $r = Invoke-RestMethod "$base/v1/transcribe$query" -Method Post -InFile C:\speech.wav -ContentType 'audio/wav' -TimeoutSec 60; $script:took = $sw.ElapsedMilliseconds; $r.text }
function Check($name, $ok, $detail) { if (-not $ok) { $script:failed++ }; Write-Output ("{0} {1}: {2}" -f $(if ($ok) { 'ok  ' } else { 'FAIL' }), $name, $detail) }
function Wait-Loaded { for ($i = 0; $i -lt 200 -and -not (Loaded); $i++) { Start-Sleep -Milliseconds 100 } }
function Wait-Until($condition) { for ($i = 0; $i -lt 200; $i++) { if (& $condition) { return $true }; Start-Sleep -Milliseconds 100 }; return $false }
$fox = 'quick brown fox'

# The first start on a fresh machine reads everything from disk; it only warms up.
Start-App; Wait-Loaded; Stop-App
foreach ($round in 1..3) {
  Start-App
  $begin = -not (Loaded); $text = Transcribe; $still = -not (Loaded); $during = $took
  Wait-Loaded; Transcribe | Out-Null
  Check "cloud text while the local model loads, start $round" ($text -match 'cloud text' -and $begin -and $still) "'$text' after $during ms, model loading before and after it: $begin, $still; the same once it is loaded: $took ms"
  if ($round -lt 3) { Stop-App }
}
$text = Transcribe '?engine=sherpa-onnx&model=parakeet-tdt-0.6b'
$m = Models
Check 'one request with the local model waits for it' ($text -match $fox) "'$text' after $took ms"
Check 'the cloud provider stays selected, the model stays loaded' ($m.engine -match 'openai' -and (Local).loaded) "engine $($m.engine), loaded $((Local).loaded)"
Stop-App

Start-App
$still = -not (Loaded)
$r = Invoke-RestMethod "$base/v1/models/load" -Method Post -ContentType 'application/json' -Body '{"engine":"sherpa-onnx","model":"parakeet-tdt-0.6b"}' -TimeoutSec 60
$text = Transcribe
Check 'switch to the local model while it loads' ($still -and $r.status -eq 'ready' -and $text -match $fox) "'$text', switched while loading: $still"
$r = Invoke-RestMethod "$base/v1/models/load" -Method Post -ContentType 'application/json' -Body '{"engine":"com.typewhisper.openai-compatible","model":"test-asr"}' -TimeoutSec 60
$text = Transcribe
Check 'and back to the cloud' ($text -match 'cloud text') "'$text'"
Stop-App

Start-App
$still = -not (Loaded)
New-Item $policy -Force | Out-Null
Set-ItemProperty $policy TranscriptionModelId 'parakeet-tdt-0.6b'; Set-ItemProperty $policy TranscriptionProviderId 'com.typewhisper.sherpa-onnx'
$moved = Wait-Until { (Models).engine -eq 'sherpa-onnx' }
$early = (Local).loaded; $ready = Wait-Until { (Models).status -eq 'ready' }
$text = Transcribe
Check 'policy requires the local model while it loads' ($still -and $moved -and $ready -and $text -match $fox) "'$text', policy set while loading: $still, loaded when it applied: $early"
Remove-Item $policy -Recurse
$back = Wait-Until { (Models).engine -match 'openai' }
Check 'the own choice returns without the policy' $back "engine $((Models).engine)"
Stop-App

Start-App
$still = -not (Loaded)
New-Item "$policy\AllowedPlugins" -Force | Out-Null
Set-ItemProperty "$policy\AllowedPlugins" 1 'com.typewhisper.openai-compatible'
Set-ItemProperty $policy AllowedPluginsConfigured 1 -Type DWord
$sw = [Diagnostics.Stopwatch]::StartNew()
$gone = Wait-Until { @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($p.Id)").Count -eq 0 }
$goneAfter = $sw.ElapsedMilliseconds; Start-Sleep 6
$workers = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($p.Id)").Count
$text = Transcribe
Check 'policy forbids the local engine while it loads' ($still -and $gone -and $workers -eq 0 -and $text -match 'cloud text') "'$text', worker gone after $goneAfter ms, workers 6 s later: $workers, local: $((Local).status), was loading: $still"
Stop-App; Remove-Item $policy -Recurse

Start-App
$still = -not (Loaded)
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type @'
using System; using System.Text; using System.Collections.Generic; using System.Runtime.InteropServices;
public static class Tray {
  delegate bool Each(IntPtr w, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(Each e, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w, out uint p);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr w, StringBuilder s, int n);
  [DllImport("user32.dll")] static extern bool PostMessage(IntPtr w, uint m, IntPtr a, IntPtr b);
  public static List<string> Open(uint process) {
    var seen = new List<string>();
    EnumWindows((w, l) => { uint p; GetWindowThreadProcessId(w, out p); if (p != process) return true;
      var s = new StringBuilder(200); GetClassName(w, s, 200); seen.Add(s.ToString());
      if (s.ToString().IndexOf("NotifyIcon", StringComparison.OrdinalIgnoreCase) >= 0) { PostMessage(w, 0x400, IntPtr.Zero, (IntPtr)0x204); PostMessage(w, 0x400, IntPtr.Zero, (IntPtr)0x205); }
      return true; }, IntPtr.Zero);
    return seen; } }
'@
$classes = [Tray]::Open($p.Id); $exit = $null
for ($i = 0; $i -lt 50 -and -not $exit; $i++) {
  $mine = New-Object System.Windows.Automation.AndCondition((New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $p.Id)), (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Exit')))
  $exit = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $mine); Start-Sleep -Milliseconds 50
}
if ($exit) {
  $still = -not (Loaded); $sw = [Diagnostics.Stopwatch]::StartNew()
  $exit.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
  $closed = $p.WaitForExit(30000); $workers = @(Get-CimInstance Win32_Process -Filter "Name like 'TypeWhisper%'").Count
  Check 'exit from the tray while the model loads' ($still -and $closed -and $workers -eq 0) "closed after $($sw.ElapsedMilliseconds) ms, was loading: $still, processes left: $workers"
  Get-Content $log | Select-String 'shutdown|failed' | ForEach-Object { "     $_" }
} else { Write-Output "skip exit from the tray: menu not found ($($classes -join ', '))" }
Stop-App

$model = "$data\PluginData\com.typewhisper.sherpa-onnx\Models\parakeet-tdt-0.6b\encoder.int8.onnx"
$stream = [IO.File]::OpenWrite($model); $stream.Write((New-Object byte[] 4096), 0, 4096); $stream.Dispose()
Start-App
$text = Transcribe
Wait-Loaded; $after = Transcribe
$local = try { Transcribe '?engine=sherpa-onnx&model=parakeet-tdt-0.6b' } catch { "refused: $($_.ErrorDetails.Message)" }
$last = Transcribe
Check 'a damaged local model leaves the cloud alone' ($text -match 'cloud text' -and $after -match 'cloud text' -and $last -match 'cloud text' -and $local -match 'refused' -and -not (Local).loaded) "'$after', local request $local"
Stop-App
Write-Output "$failed failed"; exit $failed
