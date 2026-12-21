param(
  [string]$Configuration = 'Release',
  [ValidateSet('win-x64')][string]$Runtime = 'win-x64',
  [switch]$SelfContained,
  [switch]$SkipInstaller,
  [switch]$PreferIExpress
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

[xml]$project = Get-Content (Join-Path $root 'MusicWidget.csproj')
$version = $project.Project.PropertyGroup.Version | Select-Object -First 1
if ([string]::IsNullOrWhiteSpace($version)) { $version = '0.0.0' }

if ($env:GITHUB_REF_TYPE -eq 'tag' -and $env:GITHUB_REF_NAME) {
  $expectedTag = "v$version"
  if ($env:GITHUB_REF_NAME -ne $expectedTag) {
    throw "Tag/version mismatch: tag is '$($env:GITHUB_REF_NAME)' but MusicWidget.csproj version is '$version' (expected '$expectedTag')."
  }
}

$artifacts = Join-Path $root ("artifacts\build-" + [guid]::NewGuid().ToString('N'))
$publishDir = Join-Path $artifacts 'publish'
$distDir = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $publishDir, $distDir | Out-Null

Write-Host "Publishing Music Widget $version ($Runtime)..."
$publishArgs = @(
  'publish', (Join-Path $root 'MusicWidget.csproj'),
  '-c', $Configuration,
  '-r', $Runtime,
  '-o', $publishDir,
  '-p:PublishSingleFile=false', '-p:DebugType=None'
)
if ($SelfContained) { $publishArgs += '--self-contained'; $publishArgs += 'true' }
else { $publishArgs += '--self-contained'; $publishArgs += 'false' }
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

Copy-Item -Path (Join-Path $root 'LICENSE') -Destination (Join-Path $publishDir 'LICENSE') -Force
Copy-Item -Path (Join-Path $root 'README.md') -Destination (Join-Path $publishDir 'README.md') -Force

$zipPath = Join-Path $distDir "MusicWidget-portable-$version-$Runtime.zip"
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = Join-Path $artifacts 'payload.zip'
[System.IO.Compression.ZipFile]::CreateFromDirectory($publishDir, $archive)
if ($SkipInstaller) {
  Move-Item -LiteralPath $archive -Destination $zipPath -Force
  Write-Host "Portable ZIP: $zipPath"
  Remove-Item -LiteralPath $artifacts -Recurse -Force
  return
}

function Find-InnoSetup {
  $cmd = Get-Command iscc.exe -ErrorAction SilentlyContinue
  if ($cmd) { return $cmd.Source }
  $candidates = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
  )
  foreach ($candidate in $candidates) {
    if ($candidate -and (Test-Path $candidate)) { return $candidate }
  }
  return $null
}

function Build-InnoInstaller([string]$iscc) {
  Write-Host "Building Inno Setup installer..."
  $iss = Join-Path $root 'installer\MusicWidget.iss'
  & $iscc "/DMyAppVersion=$version" "/DSourceDir=$publishDir" "/DOutputDir=$artifacts" $iss
  if ($LASTEXITCODE -ne 0) { throw 'Inno Setup build failed' }
}

function Build-IExpressInstaller {
  $iexpress = Get-Command iexpress.exe -ErrorAction SilentlyContinue
  if (-not $iexpress) { throw 'Neither Inno Setup (iscc.exe) nor IExpress is available. Install Inno Setup 6 and retry.' }

  Write-Host "Building IExpress installer..."
  $stage = Join-Path $artifacts 'iexpress-staging'
  New-Item -ItemType Directory -Path $stage | Out-Null
  Copy-Item -LiteralPath $archive -Destination (Join-Path $stage 'payload.zip')
  Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination $stage
  Copy-Item -Path (Join-Path $root 'installer\Install-MusicWidget.ps1') -Destination $stage -Force
  Copy-Item -Path (Join-Path $root 'installer\Uninstall-MusicWidget.ps1') -Destination $stage -Force

  $sed = Join-Path $artifacts 'MusicWidgetSetup.sed'
  $files = Get-ChildItem -Path $stage -File | Sort-Object Name
  $fileList = for ($i = 0; $i -lt $files.Count; $i++) { "%FILE$i%=$($files[$i].Name)" }
  $sourceEntries = for ($i = 0; $i -lt $files.Count; $i++) { "FILE$i=`"$($files[$i].Name)`"" }

  $sedContent = @"
[Version]
Class=IEXPRESS
SEDVersion=3
[Options]
PackagePurpose=InstallApp
ShowInstallProgramWindow=0
HideExtractAnimation=1
UseLongFileName=1
InsideCompressed=0
CAB_FixedSize=0
CAB_ResvCodeSigning=0
RebootMode=N
InstallPrompt=
DisplayLicense=LICENSE
FinishMessage=
TargetName=$target
FriendlyName=Music Widget Setup
AppLaunched=powershell.exe -NoProfile -ExecutionPolicy Bypass -File Install-MusicWidget.ps1
PostInstallCmd=<None>
AdminQuietInstCmd=powershell.exe -NoProfile -ExecutionPolicy Bypass -File Install-MusicWidget.ps1
UserQuietInstCmd=powershell.exe -NoProfile -ExecutionPolicy Bypass -File Install-MusicWidget.ps1
SourceFiles=SourceFiles
[Strings]
$(($sourceEntries -join "`r`n"))
[SourceFiles]
SourceFiles0=$stage\
[SourceFiles0]
$(($fileList -join "`r`n"))
"@
  Set-Content -Path $sed -Value $sedContent -Encoding ASCII
  # IExpress treats quotes around the SED path as part of its filename.
  $proc = Start-Process -FilePath $iexpress.Source -ArgumentList @('/N', '/Q', $sed) -Wait -PassThru
  if ($proc.ExitCode -ne 0) { throw "IExpress build failed with exit code $($proc.ExitCode)" }
}

$installerName = "MusicWidgetSetup-$version-$Runtime.exe"
$target = Join-Path $artifacts $installerName
$iscc = Find-InnoSetup
if ($iscc -and -not $PreferIExpress) { Build-InnoInstaller $iscc }
else { Build-IExpressInstaller }

if (!(Test-Path -LiteralPath $target -PathType Leaf) -or (Get-Item -LiteralPath $target).Length -eq 0) {
  throw "Installer build did not produce $installerName"
}
Move-Item -LiteralPath $archive -Destination $zipPath -Force
Write-Host "Portable ZIP: $zipPath"
$installerPath = Join-Path $distDir $installerName
Move-Item -LiteralPath $target -Destination $installerPath -Force
$checksumPath = Join-Path $distDir "MusicWidget-$version-$Runtime-SHA256SUMS.txt"
Get-Item -LiteralPath $zipPath, $installerPath |
  Sort-Object Name |
  ForEach-Object {
    $hash = Get-FileHash -Algorithm SHA256 -Path $_.FullName
    "$($hash.Hash.ToLowerInvariant())  $($_.Name)"
  } | Set-Content -Path $checksumPath -Encoding ASCII
Write-Host "Checksums: $checksumPath"
Remove-Item -LiteralPath $artifacts -Recurse -Force

Write-Host "Artifacts written to: $distDir"
