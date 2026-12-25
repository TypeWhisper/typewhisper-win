# Opens each page of the app, lists its controls and takes a picture. -Click presses named controls one after the other first.
param([string[]]$Pages = @(''), [string[]]$Click = @())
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
  $e = items | Where-Object { $_.Current.Name -like $name -and $_.Current.IsEnabled } | Select-Object -First 1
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
foreach ($c in $Click) { press $c }
$n = 0
foreach ($page in $Pages) { if ($page) { press $page }; $n++; shot ("{0:00}-{1}" -f $n, ($page -replace '\W', '')) }
Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; Get-Process TypeWhisper* -ErrorAction SilentlyContinue | Stop-Process -Force
