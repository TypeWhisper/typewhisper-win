# Starts the app and gives the functions both checks use.
$app = 'C:\before'; $env:PATH = 'C:\Windows\System32;C:\Windows;C:\Program Files\dotnet'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms
Add-Type 'using System; using System.Runtime.InteropServices; public static class W { [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h); [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int t, bool r); [DllImport("user32.dll")] public static extern bool SetProcessDPIAware(); }'
[W]::SetProcessDPIAware() | Out-Null; New-Item -ItemType Directory C:\shots -Force | Out-Null
$A = [System.Windows.Automation.AutomationElement]; $all = [System.Windows.Automation.Condition]::TrueCondition
$p = Start-Process "$app\current\TypeWhisper.exe" -PassThru
function window {
  # The settings window of the app, opened by a second start when none is there.
  $c = New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $p.Id)
  for ($i = 0; $i -lt 60; $i++) {
    foreach ($w in $A::RootElement.FindAll('Children', $c)) { if (@($w.FindAll('Descendants', (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, 'Settings category General')))).Count) {
      $h = [IntPtr]$w.Current.NativeWindowHandle; [W]::MoveWindow($h, 0, 0, 1024, 728, $true) | Out-Null; [W]::SetForegroundWindow($h) | Out-Null; $script:root = $w; return } }
    if ($i -eq 24) { "second start"; Start-Process "$app\current\TypeWhisper.exe" }
    Start-Sleep -Milliseconds 500
  }
  'NO WINDOW'
}
function items { $script:root.FindAll('Descendants', $all) }
function find($name) { items | Where-Object { $_.Current.Name -like $name -and $_.Current.IsEnabled -and @($_.GetSupportedPatterns() | Where-Object { $_.ProgrammaticName -match 'Invoke|Toggle' }).Count } | Select-Object -First 1 }
function push($e) {
  $o = $null
  if ($e.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$o)) { $o.Invoke() } elseif ($e.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$o)) { $o.Toggle() }
}
function press($name) { $e = find $name; if (-not $e) { "   no control '$name'"; return }; push $e; "   pressed '$($e.Current.Name)'"; Start-Sleep -Milliseconds 1200 }
function has($text) { @(items | Where-Object { $_.Current.Name -like $text }).Count }
function until($name, $seconds) { $sw = [Diagnostics.Stopwatch]::StartNew(); while ($sw.Elapsed.TotalSeconds -lt $seconds) { if (find $name) { return "yes, after $([int]$sw.Elapsed.TotalSeconds) s" }; Start-Sleep -Milliseconds 500 }; "NO, not within $seconds s" }
function shot($file) {
  $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds; $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  $g = [System.Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen(0, 0, 0, 0, $bmp.Size); $bmp.Save("C:\shots\$file.png"); $g.Dispose(); $bmp.Dispose()
}
function audit { Start-Sleep -Milliseconds 700; (Get-Content C:\attach.log | Where-Object { $_ -match ' audit ' } | Select-Object -Last 1) -replace '^\S+ audit ', '' }
function stop { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; Get-Process TypeWhisper* -ErrorAction SilentlyContinue | Stop-Process -Force }
