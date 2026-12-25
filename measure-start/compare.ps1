# Starts both builds in turn on copies of one profile. The first start of each build is reported apart.
param([string]$Label, [int]$Rounds = 10)
$ErrorActionPreference = 'Stop'; $all = @()
for ($i = 0; $i -le $Rounds; $i++) {
  foreach ($build in $(if ($i % 2) { 'before', 'after' } else { 'after', 'before' })) {
    $app = "C:\$build"; $log = "$app\Data\diagnostics.jsonl"; $api = "$app\Data\api-discovery.json"
    Remove-Item $log, $api -ErrorAction SilentlyContinue
    $p = Start-Process "$app\current\TypeWhisper.exe" -PassThru; $began = $p.StartTime.ToUniversalTime()
    for ($w = 0; $w -lt 240; $w++) {
      Start-Sleep -Milliseconds 250
      if ($p.HasExited) { Write-Output "$build exited $($p.ExitCode)"; break }
      $text = Get-Content $log -Raw -ErrorAction SilentlyContinue
      if ($text -match 'shortcut.key-hook.recovered' -and $text -match 'startup.dictation-ready' -and $text -match 'startup.model-loaded') { break }
    }
    Start-Sleep -Milliseconds 500
    $rows = @(Get-Content $log -ErrorAction SilentlyContinue | ForEach-Object { $_ | ConvertFrom-Json })
    $list = @($rows | Where-Object { $_.event -match '^startup\.|key-hook.recovered' } | ForEach-Object { [pscustomobject]@{ Build = $build; Event = $_.event; At = ([datetimeoffset]$_.time).UtcDateTime.Subtract($began).TotalMilliseconds } })
    if (Test-Path $api) { $list += [pscustomobject]@{ Build = $build; Event = 'HTTP interface answers'; At = (Get-Item $api).LastWriteTimeUtc.Subtract($began).TotalMilliseconds } }
    $workers = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($p.Id)"); $p.Refresh()
    $list += [pscustomobject]@{ Build = $build; Event = 'memory of the app in MB'; At = $p.PrivateMemorySize64 / 1MB }
    $list += [pscustomobject]@{ Build = $build; Event = 'memory of its worker in MB'; At = ($workers | Measure-Object -Property PrivatePageCount -Sum).Sum / 1MB }
    Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; $p.WaitForExit(); Start-Sleep -Milliseconds 500
    if ($i -eq 0) { Write-Output "== $Label, first start of $build"; $list | ForEach-Object { "{0,8:N0} {1}" -f $_.At, $_.Event } } else { $all += $list }
  }
}
function Median($v) { $s = @($v | Sort-Object); $s[[int][math]::Floor(($s.Count - 1) / 2)] }
foreach ($build in 'before', 'after') {
  Write-Output "== $Label, $build, median of $Rounds starts, ms since process start (n, min to max)"
  $all | Where-Object Build -eq $build | Group-Object Event | ForEach-Object { $m = $_.Group.At | Measure-Object -Minimum -Maximum; [pscustomobject]@{ N = $_.Name; M = Median $_.Group.At; C = $_.Count; Lo = $m.Minimum; Hi = $m.Maximum } } |
    Sort-Object M | ForEach-Object { "{0,8:N0}  {1,-32} {2,3} {3,8:N0} to {4:N0}" -f $_.M, $_.N, $_.C, $_.Lo, $_.Hi }
}
