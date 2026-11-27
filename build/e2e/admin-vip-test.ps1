# HotHA VIP 提权实测脚本（由普通会话以 -Verb RunAs 启动本脚本）
# 验证：netsh 绑定 VIP → IsHeld → 免费ARP → 解绑 → 确认清空
# 结果写入 %TEMP%\hotha-admin-test\result.txt
# 【不能作为 VIP 实现的证据】本脚本不调用任何产品代码（VipManager），而是直接敲 netsh：
#   - 写死的 add address name="WLAN" IP/前缀 与现行实现不一致（VipManager 用 address=IP/前缀
#     skipassource=true，且先设 dadtransmits=0）；
#   - 没有断言、没有退出码，结果只写进上面的 result.txt 供人读。
# 只作手工排查用：提权运行会在 WLAN 网卡上真实添加再删除 192.168.1.244。默认拒绝运行，须显式 -Force。
# 用法：powershell -ExecutionPolicy Bypass -File build\e2e\admin-vip-test.ps1 -Force
param([switch]$Force)
if (-not $Force) {
    Write-Host '[拒绝] 本脚本会在真实网卡上添加/删除 IP，且不调用产品代码、没有断言（不能作为 VIP 实现的证据）。要做手工排查请加 -Force。' -f Red
    exit 2
}
$ErrorActionPreference = 'Continue'
$result = "$env:TEMP\hotha-admin-test\result.txt"
New-Item -ItemType Directory -Force -Path (Split-Path $result) | Out-Null
"=== HotHA VIP elevated test $(Get-Date -Format 'HH:mm:ss') ===" | Out-File $result -Encoding utf8

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
"IsAdmin: $isAdmin" | Out-File $result -Append -Encoding utf8

# 选本网段一个未占用的 IP 作 VIP（不要与本机地址相同）
$vip = '192.168.1.244'
$prefix = 24

# 1) 绑定前确认未占用
$before = netsh interface ipv4 show addresses | Select-String $vip
"Pre-bind check: $(if($before){'OCCUPIED'}else{'free'})" | Out-File $result -Append -Encoding utf8

# 2) 绑定（与 VipManager 相同的 netsh 语法）
netsh interface ipv4 add address name="WLAN" $vip/$prefix store=active 2>&1 | Out-File $result -Append -Encoding utf8
Start-Sleep 2

# 3) 验证
$after = netsh interface ipv4 show addresses | Select-String $vip
"Post-bind: $(if($after){'BOUND'}else{'NOT-BOUND'})" | Out-File $result -Append -Encoding utf8

# 4) ping 自测（本机应通）
$ping = Test-Connection $vip -Count 1 -Quiet -ErrorAction SilentlyContinue
"Ping VIP: $ping" | Out-File $result -Append -Encoding utf8

# 5) 解绑
netsh interface ipv4 delete address "WLAN" $vip 2>&1 | Out-File $result -Append -Encoding utf8
Start-Sleep 1
$cleaned = netsh interface ipv4 show addresses | Select-String $vip
"Post-unbind: $(if($cleaned){'STILL-BOUND'}else{'CLEANED'})" | Out-File $result -Append -Encoding utf8

"=== done ===" | Out-File $result -Append -Encoding utf8
