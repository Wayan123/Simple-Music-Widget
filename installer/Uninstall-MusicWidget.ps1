$ErrorActionPreference = 'SilentlyContinue'

$appDir = Join-Path $env:LOCALAPPDATA 'Programs\MusicWidget'
$startMenuShortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Music Widget.lnk'
$startupShortcut = Join-Path ([Environment]::GetFolderPath('Startup')) 'Music Widget.lnk'
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\MusicWidget'

$target = Join-Path $appDir 'MusicWidget.exe'
Get-Process MusicWidget -ErrorAction SilentlyContinue |
  Where-Object { $_.Path -eq $target } | ForEach-Object {
    $_.Kill()
    if (!$_.WaitForExit(10000)) { throw 'Music Widget is still running.' }
  }
$ws = New-Object -ComObject WScript.Shell
foreach ($shortcut in @($startMenuShortcut, $startupShortcut)) {
  if ((Test-Path -LiteralPath $shortcut) -and $ws.CreateShortcut($shortcut).TargetPath -eq $target) {
    Remove-Item -LiteralPath $shortcut -Force
  }
}
Remove-Item -Recurse -Force $uninstallKey

# Delete the install directory after this script exits so PowerShell is not executing
# from the folder it is trying to remove.
$deleteCmd = "timeout /t 1 /nobreak >nul & rmdir /s /q `"$appDir`""
Start-Process -WindowStyle Hidden -FilePath cmd.exe -ArgumentList "/c $deleteCmd"
