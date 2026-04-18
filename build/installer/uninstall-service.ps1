# otak-kvm サービス解除スクリプト
# 管理者権限で実行すること。

param(
    [string]$ServiceName = "otak-kvm"
)

if (-not ([Security.Principal.WindowsPrincipal] `
        [Security.Principal.WindowsIdentity]::GetCurrent() `
    ).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "このスクリプトは管理者権限で実行してください。"
}

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "Stopping and removing service $ServiceName..."
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    sc.exe delete $ServiceName | Out-Null
}

Write-Host "Removing firewall rules..."
Get-NetFirewallRule -DisplayName "otak-kvm*" -ErrorAction SilentlyContinue `
    | Remove-NetFirewallRule

Write-Host "Done."
