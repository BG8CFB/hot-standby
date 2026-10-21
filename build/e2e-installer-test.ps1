# HotHA 安装包验收：静默安装 → 服务 Running → 静默卸载 → 配置保留断言
# 用法：powershell -ExecutionPolicy Bypass -File build\e2e-installer-test.ps1
$ErrorActionPreference = 'Continue'
$root = Split-Path $PSScriptRoot -Parent
$setup = Get-ChildItem "$root\dist\HotHA-Setup-*.exe" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $setup) { Write-Host '[FAIL] 未找到安装包' -f Red; exit 1 }
$testDir = 'D:\hotha-insttest'
$fail = 0
function Check($n,$ok,$d=''){ if($ok){Write-Host "[PASS] $n" -f Green}else{Write-Host "[FAIL] $n $d" -f Red;$script:fail++} }

Write-Host "=== 安装包: $($setup.Name)（$([math]::Round($setup.Length/1MB,1))MB）===" -f Cyan

# 清场
Get-Service HotHA -ErrorAction SilentlyContinue | Stop-Service -Force -ErrorAction SilentlyContinue
& "$root\dist\cli\Ha.Cli.exe" uninstall 2>$null | Out-Null
Remove-Item $testDir -Recurse -Force -ErrorAction SilentlyContinue

# 1) 静默安装（含服务+快捷方式全默认）
Write-Host "`n=== 1) 静默安装 /VERYSILENT ===" -f Cyan
$p = Start-Process -FilePath $setup.FullName -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/DIR=$testDir" -Wait -PassThru
Check "安装退出码 0" ($p.ExitCode -eq 0) "exit=$($p.ExitCode)"
Check '安装目录存在' (Test-Path "$testDir\Ha.Agent.exe") 
Check 'GUI 主程序存在' (Test-Path "$testDir\HotHA.Gui.exe")
Check 'CLI 存在' (Test-Path "$testDir\Ha.Cli.exe")

# 2) 服务
Start-Sleep 3
$svc = Get-Service HotHA -ErrorAction SilentlyContinue
Check 'HotHA 服务已安装' ($null -ne $svc)
Check '服务 Running（安装后自启）' ($svc.Status -eq 'Running') "status=$($svc.Status)"

# 3) 看门狗与防火墙（安装期应已配置）
$qf = & sc.exe qfailure HotHA 2>&1 | Out-String
# 断言用 locale 无关证据：重置周期 86400 + 三段重启延迟数字。
# 不能匹配动作名——中文系统 sc.exe 输出「重启动」而非 "RESTART"（2026-10-14 实测假阴性）。
Check '看门狗 sc failure 已配置（reset 86400 + 重启延迟 5s/10s/60s）' ($qf -match '86400' -and $qf -match '5000' -and $qf -match '10000' -and $qf -match '60000')
$fw = & netsh advfirewall firewall show rule name=all 2>&1 | Out-String
Check '防火墙规则 HotHA-Heartbeat/Transfer 已放行' ($fw -match 'HotHA-Heartbeat' -and $fw -match 'HotHA-Transfer')

# 4) 升级保护预演：写入配置 → 重装（覆盖升级）→ 配置保留
$cfgDir = "$env:ProgramData\HotHA"
New-Item -ItemType Directory -Force -Path $cfgDir | Out-Null
Set-Content "$cfgDir\cluster.json" -Value '{"version":1,"name":"upgrade-test","marker":"KEEP-ME"}' -Encoding UTF8
$p2 = Start-Process -FilePath $setup.FullName -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/DIR=$testDir" -Wait -PassThru
Check '覆盖升级退出码 0' ($p2.ExitCode -eq 0) "exit=$($p2.ExitCode)"
Start-Sleep 3
$svc2 = Get-Service HotHA -ErrorAction SilentlyContinue
Check '升级后服务 Running（C20：新二进制已重启）' ($svc2 -and $svc2.Status -eq 'Running') "status=$($svc2.Status)"
$cfgAfter = Get-Content "$cfgDir\cluster.json" -Raw -ErrorAction SilentlyContinue
Check '升级后配置保留（marker 存在）' ($cfgAfter -match 'KEEP-ME')
Check '升级备份已生成（.bak-prev）' (Test-Path "$cfgDir\cluster.json.bak-prev")

# 5) 静默卸载（数据默认保留）
$uninst = Get-ChildItem "$testDir" -Filter 'unins*.exe' | Select-Object -First 1
if ($uninst) {
    $p3 = Start-Process -FilePath $uninst.FullName -ArgumentList '/VERYSILENT','/NORESTART' -Wait -PassThru
    Check '静默卸载退出码 0' ($p3.ExitCode -eq 0)
    Start-Sleep 2
    Check '服务已卸载' ($null -eq (Get-Service HotHA -ErrorAction SilentlyContinue))
    Check '配置数据保留（卸载不清数据）' ((Test-Path "$cfgDir\cluster.json"))
} else {
    Check '卸载程序存在' $false
}

# 清场
Remove-Item $cfgDir -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item $testDir -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ""
if ($fail -eq 0) { Write-Host '========== 安装包验收：全部通过 ==========' -f Green; exit 0 }
else { Write-Host "========== 失败 $fail 项 ==========" -f Red; exit 1 }
