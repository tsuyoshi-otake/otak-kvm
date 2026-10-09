# otak-kvm MSI ビルドスクリプト (WiX v5)
#
# Service と App を Release / win-x64 / framework-dependent で publish し、
# Product.wxs から build/installer/output/otak-kvm-<version>.msi を作る。
#
# 使い方 (リポジトリのどこからでも):
#   pwsh -NoProfile -ExecutionPolicy Bypass -File build/installer/build-msi.ps1 [-Version 0.1.0]
#
# 必要なもの: .NET SDK (global.json), WiX Toolset v5 (wix.exe) と
# WixToolset.Firewall.wixext / WixToolset.Util.wixext 5.0.2 のグローバルキャッシュ
# (7.x が同居していると v5 はそちらを掴んで失敗するので版を固定している)。

param(
    [string]$Version = "0.1.0",
    [string]$Wix = "C:\Program Files\WiX Toolset v5.0\bin\wix.exe"
)

$ErrorActionPreference = "Stop"
$sw = [Diagnostics.Stopwatch]::StartNew()

$root = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$output = Join-Path $PSScriptRoot "output"
$payload = Join-Path $output "payload"

if (Test-Path -LiteralPath $payload) {
    [System.IO.Directory]::Delete($payload, $true)
}

function Publish-Project([string]$project, [string]$dest) {
    & dotnet publish (Join-Path $root $project) -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=false -p:Version=$Version -o $dest --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "publish failed: $project" }
}

Publish-Project "src\OtakKvm.Service\OtakKvm.Service.csproj" (Join-Path $payload "service")
Publish-Project "src\OtakKvm.App\OtakKvm.App.csproj" (Join-Path $payload "app")

# Developer-only settings may hold a security code; they never ship.
$devSettings = Join-Path $payload "service\appsettings.Development.json"
if (Test-Path -LiteralPath $devSettings) {
    [System.IO.File]::Delete($devSettings)
}

$msi = Join-Path $output "otak-kvm-$Version.msi"
& $Wix build (Join-Path $PSScriptRoot "Product.wxs") `
    -arch x64 `
    -ext WixToolset.Firewall.wixext/5.0.2 `
    -ext WixToolset.Util.wixext/5.0.2 `
    -d "ProductVersion=$Version" `
    -d "PayloadDir=$payload" `
    -d "AppIcon=$(Join-Path $root 'src\OtakKvm.App\Assets\app.ico')" `
    -o $msi
if ($LASTEXITCODE -ne 0) { throw "wix build failed" }

# The payload is only an intermediate; the .wixpdb is not needed to install.
[System.IO.Directory]::Delete($payload, $true)
$pdb = [System.IO.Path]::ChangeExtension($msi, ".wixpdb")
if (Test-Path -LiteralPath $pdb) { [System.IO.File]::Delete($pdb) }

$size = (New-Object System.IO.FileInfo $msi).Length / 1MB
Write-Host ("{0} ({1:N1} MB) in {2:N1} s" -f $msi, $size, $sw.Elapsed.TotalSeconds)
