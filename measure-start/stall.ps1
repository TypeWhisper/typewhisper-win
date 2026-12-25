# A model download over a connection that goes silent, in the real app.
param([int]$Wait = 100)
$app = 'C:\before'; $env:PATH = 'C:\Windows\System32;C:\Windows;C:\Program Files\dotnet'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms
Add-Type 'using System; using System.Runtime.InteropServices; public static class W { [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h); [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int t, bool r); [DllImport("user32.dll")] public static extern bool SetProcessDPIAware(); }'
[W]::SetProcessDPIAware() | Out-Null; New-Item -ItemType Directory C:\shots -Force | Out-Null
$p = Start-Process "$app\current\TypeWhisper.exe" -PassThru; Start-Sleep 9; $p.Refresh()
$A = [System.Windows.Automation.AutomationElement]; $all = [System.Windows.Automation.Condition]::TrueCondition
"window: '$($p.MainWindowTitle)' $($p.MainWindowHandle)"
if ($p.MainWindowHandle -eq 0) { Start-Process "$app\current\TypeWhisper.exe"; Start-Sleep 4; $p.Refresh(); "after a second start: $($p.MainWindowHandle)" }
$h = $p.MainWindowHandle; [W]::MoveWindow($h, 0, 0, 1024, 728, $true) | Out-Null; [W]::SetForegroundWindow($h) | Out-Null; Start-Sleep 1
$root = $A::FromHandle($h)
function items { $root.FindAll('Descendants', $all) }
function press($name) {
  $e = items | Where-Object { $_.Current.Name -like $name -and $_.Current.IsEnabled } | Select-Object -First 1; if ($e) { "found $($e.Current.ControlType.ProgrammaticName)" }
  if (-not $e) { "no control '$name'"; return }
  # A text inside a button or a card: press what surrounds it.
  $walk = [System.Windows.Automation.TreeWalker]::ControlViewWalker; $o = $null
  for ($up = 0; $up -lt 6 -and $e; $up++) { if (@($e.GetSupportedPatterns() | Where-Object { $_.ProgrammaticName -match 'Invoke|SelectionItem|ExpandCollapse' }).Count) { break }; $e = $walk.GetParent($e) }
  foreach ($pattern in [System.Windows.Automation.InvokePattern]::Pattern, [System.Windows.Automation.SelectionItemPattern]::Pattern, [System.Windows.Automation.ExpandCollapsePattern]::Pattern) {
    if ($e.TryGetCurrentPattern($pattern, [ref]$o)) { if ($o.Invoke) { $o.Invoke() } elseif ($o.Select) { $o.Select() } else { $o.Expand() }; "pressed '$name'"; Start-Sleep 3; return }
  }
  "'$name' cannot be pressed"
}
function shot($file) {
  $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds; $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  $g = [System.Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen(0, 0, 0, 0, $bmp.Size); $bmp.Save("C:\shots\$file.png"); $g.Dispose(); $bmp.Dispose()
  "== $file"; items | ForEach-Object { $c = $_.Current; if ($c.Name) { "  $($c.ControlType.ProgrammaticName -replace 'ControlType.', '') | $($c.Name.Substring(0, [Math]::Min(230, $c.Name.Length)))" } } | Select-Object -Unique
}
function has($text) { @(items | Where-Object { $_.Current.Name -like $text }).Count }
function files { Get-ChildItem "$app\Data\PluginData" -Recurse -File | Where-Object Length -gt 1MB | ForEach-Object { "   $($_.Name) $($_.Length) bytes" } }
press 'Whisper (Local)*'
press 'Download model'
$sw = [Diagnostics.Stopwatch]::StartNew(); Start-Sleep 9; shot '01-downloading'; files
while ($sw.Elapsed.TotalSeconds -lt $Wait -and -not (has 'The download stopped*')) { Start-Sleep 1 }
"== after $([int]$sw.Elapsed.TotalSeconds) s: message shown $(has 'The download stopped*')"; shot '02-after-the-silence'; files
if (has 'The download stopped*') {
  Remove-Item C:\silent; "silent file there: $(Test-Path C:\silent)"; Start-Sleep 2; Get-Date -Format HH:mm:ss; press 'Download model'; $sw.Restart(); shot '03a-second-download-started'
  while ($sw.Elapsed.TotalSeconds -lt 25 -and -not (has 'Use model')) { Start-Sleep 1 }; if (-not (has 'Use model')) { press 'Download model'; Start-Sleep 15 }
  "== second download: model ready $(has 'Use model') after $([int]$sw.Elapsed.TotalSeconds) s"; shot '03-second-download'; files
} else { press 'Cancel*'; Start-Sleep 2; shot '03-canceled'; files }
"== trace"; Get-Content C:\trace.txt
Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; Get-Process TypeWhisper* -ErrorAction SilentlyContinue | Stop-Process -Force
