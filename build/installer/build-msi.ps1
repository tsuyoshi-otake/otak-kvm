# otak-kvm MSI ビルドスクリプト (WiX v5)
#
# Service と App を Release / win-x64 / framework-dependent で publish し、
# Product.wxs から build/installer/output/otak-kvm-<version>.msi を作る。
#
# 使い方 (リポジトリのどこからでも):
#   pwsh -NoProfile -ExecutionPolicy Bypass -File build/installer/build-msi.ps1 [-Version 0.1.0]
#
# 署名 (任意、#39): -CertificateThumbprint と -TimestampUrl を両方渡すと、
# otak-kvm 自身の exe / dll と MSI を Authenticode (SHA-256) で署名する。
# 証明書は CurrentUser\My か LocalMachine\My に入れておくこと (このスクリプトは
# 証明書ストアを読むだけで、取り込みも変更もしない)。signtool は PATH か
# Windows SDK (Windows Kits\10\bin\<版>\x64) から探す。どちらも見つからなければ
# publish の前に止まる。
#
# 必要なもの: .NET SDK (global.json), WiX Toolset v5 (wix.exe) と
# WixToolset.Firewall.wixext / WixToolset.NetFx.wixext /
# WixToolset.Util.wixext 5.0.2 のグローバルキャッシュ
# (7.x が同居していると v5 はそちらを掴んで失敗するので版を固定している)。

param(
    [string]$Version = "0.1.0",
    [string]$Wix = "C:\Program Files\WiX Toolset v5.0\bin\wix.exe",
    [string]$CertificateThumbprint,
    [string]$TimestampUrl
)

$ErrorActionPreference = "Stop"
$sw = [Diagnostics.Stopwatch]::StartNew()

function Find-SignTool {
    $onPath = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }
    $kits = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
    if (Test-Path -LiteralPath $kits) {
        $found = [System.IO.Directory]::GetDirectories($kits) |
            Where-Object { (Split-Path $_ -Leaf) -as [version] } |
            Sort-Object { [version](Split-Path $_ -Leaf) } -Descending |
            ForEach-Object { Join-Path $_ "x64\signtool.exe" } |
            Where-Object { Test-Path -LiteralPath $_ } |
            Select-Object -First 1
        if ($found) { return $found }
    }
    throw "signtool.exe not found (PATH or Windows Kits\10\bin\<version>\x64)"
}

# Check everything signing needs before the slow publish, so a typo in the
# thumbprint fails in a second instead of after the build.
$signArgs = $null
if ($CertificateThumbprint -or $TimestampUrl) {
    if (-not ($CertificateThumbprint -and $TimestampUrl)) {
        throw "-CertificateThumbprint and -TimestampUrl go together"
    }
    # Copied from the certificate dialog, a thumbprint often carries spaces
    # and an invisible left-to-right mark; keep only the hex digits.
    $thumbprint = ($CertificateThumbprint -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()
    if (Test-Path -LiteralPath "Cert:\CurrentUser\My\$thumbprint") {
        $signArgs = @("sign", "/sha1", $thumbprint)
    } elseif (Test-Path -LiteralPath "Cert:\LocalMachine\My\$thumbprint") {
        $signArgs = @("sign", "/sm", "/sha1", $thumbprint)
    } else {
        throw "certificate $thumbprint not found in CurrentUser\My or LocalMachine\My"
    }
    $signArgs += @("/fd", "SHA256", "/td", "SHA256", "/tr", $TimestampUrl)
    $signTool = Find-SignTool
}

function Invoke-Sign([string[]]$files) {
    if (-not $signArgs -or $files.Count -eq 0) { return }
    & $signTool @signArgs @files
    if ($LASTEXITCODE -ne 0) { throw "signtool failed" }
}

$root = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$output = Join-Path $PSScriptRoot "output"
$payload = Join-Path $output "payload"

if (Test-Path -LiteralPath $payload) {
    [System.IO.Directory]::Delete($payload, $true)
}

function Publish-Project([string]$project, [string]$dest) {
    & dotnet publish (Join-Path $root $project) -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=false -p:Version=$Version -p:RestoreLockedMode=true `
        -o $dest --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "publish failed: $project" }
}

Publish-Project "src\OtakKvm.Service\OtakKvm.Service.csproj" (Join-Path $payload "service")
Publish-Project "src\OtakKvm.App\OtakKvm.App.csproj" (Join-Path $payload "app")

# Developer-only settings may hold a security code; they never ship.
$devSettings = Join-Path $payload "service\appsettings.Development.json"
if (Test-Path -LiteralPath $devSettings) {
    [System.IO.File]::Delete($devSettings)
}

# Sign only otak-kvm's own binaries; third-party assemblies keep their
# publishers' signatures (or none).
Invoke-Sign @(
    foreach ($dir in @("service", "app")) {
        [System.IO.Directory]::GetFiles((Join-Path $payload $dir)) |
            Where-Object { (Split-Path $_ -Leaf) -match '^(OtakKvm\..+|otak-kvm)\.(exe|dll)$' }
    }
)

$msi = Join-Path $output "otak-kvm-$Version.msi"
& $Wix build (Join-Path $PSScriptRoot "Product.wxs") `
    -arch x64 `
    -ext WixToolset.Firewall.wixext/5.0.2 `
    -ext WixToolset.NetFx.wixext/5.0.2 `
    -ext WixToolset.Util.wixext/5.0.2 `
    -d "ProductVersion=$Version" `
    -d "PayloadDir=$payload" `
    -d "AppIcon=$(Join-Path $root 'src\OtakKvm.App\Assets\app.ico')" `
    -o $msi
if ($LASTEXITCODE -ne 0) { throw "wix build failed" }
Invoke-Sign @($msi)

# The payload is only an intermediate; the .wixpdb is not needed to install.
[System.IO.Directory]::Delete($payload, $true)
$pdb = [System.IO.Path]::ChangeExtension($msi, ".wixpdb")
if (Test-Path -LiteralPath $pdb) { [System.IO.File]::Delete($pdb) }

$size = (New-Object System.IO.FileInfo $msi).Length / 1MB
Write-Host ("{0} ({1:N1} MB) in {2:N1} s" -f $msi, $size, $sw.Elapsed.TotalSeconds)
