# build.ps1 - Build and package the release files.
# Does not install anything, does not touch adb, and does not stop ProxyBridge.Windows,
# so the hotspot and internet through the phone stay alive.

$ErrorActionPreference = 'Stop'
Set-Location 'C:\dev\ProxyBridge'

$release = 'artifacts\release'
$winStage = Join-Path $release 'TetherLink'
$apkSource = 'ProxyBridge.Android\bin\Release\net10.0-android\com.example.proxybridge-Signed.apk'

Write-Host '== 1. Preparing output folder ==' -ForegroundColor Cyan
Remove-Item -Recurse -Force $release -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $winStage | Out-Null

Write-Host '== 2. Windows Release -> artifacts\release\TetherLink ==' -ForegroundColor Cyan
dotnet publish ProxyBridge.Windows -c Release -r win-x64 --self-contained -p:PublishReadyToRun=false -o $winStage
if ($LASTEXITCODE -ne 0) { throw "Windows build failed (exit $LASTEXITCODE)" }

Write-Host '== 3. Packaging TetherLink-Windows-x64.zip ==' -ForegroundColor Cyan
$windowsZip = Join-Path $release 'TetherLink-Windows-x64.zip'
Compress-Archive -Path $winStage -DestinationPath $windowsZip -Force
Remove-Item -Recurse -Force $winStage

Write-Host '== 4. Android Release APK (full rebuild) ==' -ForegroundColor Cyan
# Clean obj\bin, otherwise incremental build hits
# error XAGNM7009: missing native code generation state for architecture 'Arm64'
Remove-Item -Recurse -Force 'ProxyBridge.Android\obj', 'ProxyBridge.Android\bin' -ErrorAction SilentlyContinue
dotnet build ProxyBridge.Android -c Release -f net10.0-android
if ($LASTEXITCODE -ne 0) { throw "Android build failed (exit $LASTEXITCODE)" }

Write-Host '== 5. Copying Android APK ==' -ForegroundColor Cyan
Copy-Item $apkSource (Join-Path $release 'TetherLink-Android.apk') -Force

Write-Host '== 6. Writing SHA256SUMS.txt ==' -ForegroundColor Cyan
$checksumLines = foreach ($name in @('TetherLink-Android.apk', 'TetherLink-Windows-x64.zip')) {
    $hash = (Get-FileHash (Join-Path $release $name) -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $name"
}
Set-Content -Path (Join-Path $release 'SHA256SUMS.txt') -Value $checksumLines -Encoding ascii

Write-Host ''
Write-Host 'DONE. Nothing installed - upload these files to GitHub Releases.' -ForegroundColor Green
Get-ChildItem $release -File | ForEach-Object {
    Write-Host ("  {0}  {1} MB" -f $_.FullName, [math]::Round($_.Length / 1MB, 1))
}
