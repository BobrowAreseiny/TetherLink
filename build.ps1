# build.ps1 - Build and package the release files.
# Does not install anything, does not touch adb, and does not stop ProxyBridge.Windows,
# so the hotspot and internet through the phone stay alive.

$ErrorActionPreference = 'Stop'
Set-Location 'C:\dev\ProxyBridge'

$release = 'artifacts\release'
$buildRoot = 'artifacts\build'
$winStage = Join-Path $buildRoot 'TetherLink'
$apkSource = 'ProxyBridge.Android\bin\Release\net10.0-android\com.example.proxybridge-Signed.apk'

function Find-Iscc {
    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $candidates = @(
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe',
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
    )
    foreach ($path in $candidates) {
        if (Test-Path $path) { return $path }
    }
    return $null
}

$iscc = Find-Iscc
if (-not $iscc) {
    throw 'Inno Setup 6 not found (ISCC.exe). Install it: winget install --id JRSoftware.InnoSetup -e'
}

Write-Host '== 1. Preparing output folders ==' -ForegroundColor Cyan
Remove-Item -Recurse -Force $release, $buildRoot -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $winStage, $release | Out-Null

Write-Host '== 2. Windows Release -> artifacts\build\TetherLink ==' -ForegroundColor Cyan
dotnet publish ProxyBridge.Windows -c Release -r win-x64 --self-contained -p:PublishReadyToRun=false -o $winStage
if ($LASTEXITCODE -ne 0) { throw "Windows build failed (exit $LASTEXITCODE)" }

Write-Host '== 3. Packaging TetherLink-Windows-x64.zip ==' -ForegroundColor Cyan
$windowsZip = Join-Path $release 'TetherLink-Windows-x64.zip'
Compress-Archive -Path $winStage -DestinationPath $windowsZip -Force

Write-Host '== 4. Building TetherLink-Setup.exe (Inno Setup) ==' -ForegroundColor Cyan
& $iscc 'installer.iss'
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed (exit $LASTEXITCODE)" }

Write-Host '== 5. Android Release APK (full rebuild) ==' -ForegroundColor Cyan
# Clean obj\bin, otherwise incremental build hits
# error XAGNM7009: missing native code generation state for architecture 'Arm64'
Remove-Item -Recurse -Force 'ProxyBridge.Android\obj', 'ProxyBridge.Android\bin' -ErrorAction SilentlyContinue
dotnet build ProxyBridge.Android -c Release -f net10.0-android
if ($LASTEXITCODE -ne 0) { throw "Android build failed (exit $LASTEXITCODE)" }

Write-Host '== 6. Copying Android APK ==' -ForegroundColor Cyan
Copy-Item $apkSource (Join-Path $release 'TetherLink-Android.apk') -Force

Write-Host '== 7. Writing SHA256SUMS.txt ==' -ForegroundColor Cyan
$checksumLines = foreach ($name in @('TetherLink-Android.apk', 'TetherLink-Setup.exe', 'TetherLink-Windows-x64.zip')) {
    $hash = (Get-FileHash (Join-Path $release $name) -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $name"
}
Set-Content -Path (Join-Path $release 'SHA256SUMS.txt') -Value $checksumLines -Encoding ascii

Remove-Item -Recurse -Force $buildRoot -ErrorAction SilentlyContinue

Write-Host ''
Write-Host 'DONE. Nothing installed - upload these files to GitHub Releases.' -ForegroundColor Green
Get-ChildItem $release -File | ForEach-Object {
    Write-Host ("  {0}  {1} MB" -f $_.FullName, [math]::Round($_.Length / 1MB, 1))
}
