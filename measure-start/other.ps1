# Puts another version of the Visual C++ runtime into System32, or takes it out again and restores the machine's own.
param([ValidateSet('put', 'back')][string]$Do, [string]$From)
if ($Do -eq 'put') {
  & ./measure-start/runtime.ps1 hide | Out-Null
  Copy-Item "$From\*.dll" C:\Windows\System32
} else {
  Get-ChildItem C:\Windows\System32\*.dll.hidden | ForEach-Object { Remove-Item ($_.FullName -replace '\.hidden$', '') -Force -ErrorAction SilentlyContinue }
  & ./measure-start/runtime.ps1 show | Out-Null
}
"System32 has msvcp140 $((Get-Item C:\Windows\System32\msvcp140.dll -ErrorAction SilentlyContinue).VersionInfo.FileVersion)"
