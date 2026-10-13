# otak-kvm サービス登録スクリプト
# 管理者権限で実行すること。
#
# デフォルトでは LocalSystem で動く。Windows Service として登録すると UAC
# プロンプト越しの入力注入 (secure desktop) も扱えるようになる。
#
# アンインストール: uninstall-service.ps1
#
# 使い方:
#   pwsh -ExecutionPolicy Bypass -File install-service.ps1 -BinaryPath "C:\Program Files\otak-kvm\OtakKvm.Service.exe"

param(
    [Parameter(Mandatory = $true)]
    [string]$BinaryPath,

    [string]$ServiceName = "otak-kvm",
    [string]$DisplayName = "otak-kvm KVM",
    [string]$Description = "Modern software KVM with Mouse Without Borders interop."
)

if (-not ([Security.Principal.WindowsPrincipal] `
        [Security.Principal.WindowsIdentity]::GetCurrent() `
    ).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "このスクリプトは管理者権限で実行してください。"
}

if (-not (Test-Path -LiteralPath $BinaryPath)) {
    throw "Binary が見つかりません: $BinaryPath"
}

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "Stopping existing service $ServiceName..."
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 2
}

Write-Host "Registering service $ServiceName..."
sc.exe create $ServiceName binPath= "`"$BinaryPath`"" start= auto obj= LocalSystem | Out-Null
sc.exe description $ServiceName "$Description" | Out-Null
sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/restart/10000 | Out-Null
# Count a stop with a non-zero exit code as a failure too (#39), as the MSI does.
sc.exe failureflag $ServiceName 1 | Out-Null

# Domain and private networks only, never public ones (#33), as the MSI does.
Write-Host "Adding firewall rules (TCP 15100/15101, UDP 15201/5353; domain and private profiles)..."
New-NetFirewallRule `
    -DisplayName "otak-kvm TCP (legacy MWB)" `
    -Direction Inbound `
    -Protocol TCP `
    -LocalPort 15100,15101 `
    -Profile Domain,Private `
    -Action Allow | Out-Null
New-NetFirewallRule `
    -DisplayName "otak-kvm UDP (native QUIC)" `
    -Direction Inbound `
    -Protocol UDP `
    -LocalPort 15201 `
    -Profile Domain,Private `
    -Action Allow | Out-Null
New-NetFirewallRule `
    -DisplayName "otak-kvm UDP (mDNS)" `
    -Direction Inbound `
    -Protocol UDP `
    -LocalPort 5353 `
    -Profile Domain,Private `
    -Action Allow | Out-Null

Write-Host "Starting service..."
Start-Service -Name $ServiceName

Get-Service -Name $ServiceName | Format-Table Name, Status, StartType -AutoSize
