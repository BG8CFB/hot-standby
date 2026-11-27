# HotHA PostgreSQL Provider 真实链路测试（依赖 dbtest-setup-pg.ps1）
# 验证：pg_basebackup 种子 B→流复制→写入传播→LSN 追平→pg_promote(B升主)→pg_rewind(A降级)
# 用法：powershell -ExecutionPolicy Bypass -File build\dbtest\dbtest-verify-pg.ps1

$ErrorActionPreference = 'Continue'
$root = 'D:\hotstandby-dbtest'
$pgRoot = Join-Path $root 'pgsql'
$bin = Join-Path $pgRoot 'bin'
$pass = 'hotha-test-2026'
$env:PGPASSWORD = $pass
$psql = Join-Path $bin 'psql.exe'

$failCount = 0
function Check($name, $ok, $detail='') {
    if ($ok) { Write-Host "[PASS] $name" -ForegroundColor Green }
    else { Write-Host "[FAIL] $name $detail" -ForegroundColor Red; $script:failCount++ }
}
function PgA($sql) { & $psql -h 127.0.0.1 -p 5432 -U postgres -d postgres -t -A -c $sql 2>$null }
function PgB($sql) { & $psql -h 127.0.0.1 -p 5433 -U postgres -d postgres -t -A -c $sql 2>$null }

Write-Host "=== HotHA PostgreSQL 流复制链路真实验证 $(Get-Date -Format HH:mm:ss) ===" -ForegroundColor Cyan

# 1) 双实例在线
Check '实例 A(5432) 在线' ((PgA 'SELECT 1') -eq '1')
Check '实例 B(5433) 在线' ((PgB 'SELECT 1') -eq '1')
Check 'A wal_level=replica' ((PgA 'SHOW wal_level') -match 'replica')
$ver = PgA 'SHOW server_version'
Write-Host "A 版本: $ver"

# 2) 种子：pg_basebackup A→B（-R 写 standby.signal + primary_conninfo；--slot 绑槽）
Write-Host "`n--- 步骤2：pg_basebackup 种子（A→B）---"
# 停 B（若在跑）后清 data 重建
& (Join-Path $bin 'pg_ctl.exe') -D "$root\pg-b" -m fast stop 2>$null
Start-Sleep 2
if (Test-Path "$root\pg-b-bak") { Remove-Item "$root\pg-b-bak" -Recurse -Force }
if (Test-Path "$root\pg-b") { Rename-Item "$root\pg-b" 'pg-b-bak' }
& (Join-Path $bin 'pg_basebackup.exe') -h 127.0.0.1 -p 5432 -U postgres -D "$root\pg-b" -Fp -Xs -P -R --slot=hotha_slot 2>&1 | Select-Object -Last 2
$seedOk = (Test-Path "$root\pg-b\PG_VERSION") -and (Test-Path "$root\pg-b\standby.signal")
Check 'pg_basebackup 生成 standby 数据目录' $seedOk

# 起备机前覆盖 auto.conf：种子携带主库的 port=5432，必须改回备库端口 5433（否则抢端口失败）
$autoConf = "$root\pg-b\postgresql.auto.conf"
$autoText = [System.IO.File]::ReadAllText($autoConf)
$autoText = $autoText -replace '(?m)^port\s*=\s*\d+\s*$', 'port = 5433'
if ($autoText -notmatch '(?m)^port\s*=') { $autoText += "`nport = 5433`n" }
[System.IO.File]::WriteAllText($autoConf, $autoText, [System.Text.UTF8Encoding]::new($false))

# 起备机（自动以 standby 模式连主）
& (Join-Path $bin 'pg_ctl.exe') -D "$root\pg-b" -l "$root\pg-b\server.log" -w -t 30 start 2>&1 | Select-Object -Last 1
Start-Sleep 4
Check '备机 B 已启动' ((PgB 'SELECT 1') -eq '1')
$inRecovery = PgB 'SELECT pg_is_in_recovery()'
Check 'B 处于恢复（standby）模式' ($inRecovery -eq 't')

# 3) 写入传播
Write-Host "`n--- 步骤3：写入传播 ---"
PgA "INSERT INTO hotha_demo(item) VALUES ('流复制-实时写入');" | Out-Null
Start-Sleep 3
$rowInB = PgB "SELECT COUNT(*) FROM hotha_demo WHERE item='流复制-实时写入'"
Check 'A 写入实时流复制到 B' ($rowInB -eq '1')

# 4) LSN 追平
$lsnA = PgA 'SELECT pg_current_wal_lsn()'
$lsnB = PgB 'SELECT pg_last_wal_replay_lsn()'
Write-Host "主 LSN=$lsnA  备 LSN=$lsnB"
Start-Sleep 2
$lsnA2 = PgA 'SELECT pg_current_wal_lsn()'
$lsnB2 = PgB 'SELECT pg_last_wal_replay_lsn()'
Check 'LSN 收敛（追平）' ($lsnA2 -eq $lsnB2) "A=$lsnA2 B=$lsnB2"

# 5) Promote：B 升主（pg_promote，PG13+）
Write-Host "`n--- 步骤5：B 升主（pg_promote）---"
PgB 'SELECT pg_promote(wait := true);' | Out-Null
Start-Sleep 2
$isPrimary = PgB 'SELECT pg_is_in_recovery()'
Check 'B 已提升为主（pg_is_in_recovery=f）' ($isPrimary -eq 'f')

# 6) 新主写入
PgB "INSERT INTO hotha_demo(item) VALUES ('接管后-新主写入');" | Out-Null
$newRow = PgB "SELECT COUNT(*) FROM hotha_demo WHERE item='接管后-新主写入'"
Check '新主 B 可写' ($newRow -eq '1')

# 7) pg_rewind：A 降级为新主 B 的备库（方向反转）
Write-Host "`n--- 步骤7：pg_rewind A→B 方向反转 ---"
& (Join-Path $bin 'pg_ctl.exe') -D "$root\pg-a" -m fast -w -t 20 stop 2>$null
Start-Sleep 2
$aStopped = -not (Get-Process postgres -ErrorAction SilentlyContinue | Where-Object { $_.Id -ne $null })
# 只有 A 真正停了才做 rewind（避免半死状态破坏数据目录）
$aPid5432 = (netstat -ano | Select-String ':5432.*LISTENING')
if ($aPid5432) {
    # 兜底强杀 A 实例的进程树，只动本脚本自己的实例：PID 取 pg-a 数据目录的 postmaster.pid（没有则取 5432 监听者），
    # 且必须是命令行指向 pg-a 的 postgres 进程才杀。不得按进程名全杀 postgres——宿主机上其它 PostgreSQL
    # （开发库 / 演示库）会被一并杀掉（同目录 pg2 / pg3 已按 PID 处理，此处对齐）
    $aPid = 0
    $pmPid = "$root\pg-a\postmaster.pid"
    if (Test-Path $pmPid) {
        [int]::TryParse(([System.IO.File]::ReadAllText($pmPid) -split "`n")[0].Trim(), [ref]$aPid) | Out-Null
    }
    if ($aPid -le 0) { [int]::TryParse(($aPid5432[0].ToString().Trim() -split '\s+')[-1], [ref]$aPid) | Out-Null }
    $aProc = if ($aPid -gt 0) { Get-CimInstance Win32_Process -Filter "ProcessId = $aPid" -ErrorAction SilentlyContinue } else { $null }
    $aCmd = if ($aProc) { [string]$aProc.CommandLine } else { '' }
    if ($aProc -and $aProc.Name -ieq 'postgres.exe' -and $aCmd.Replace('/', '\').ToLowerInvariant().Contains("$root\pg-a".ToLowerInvariant())) {
        Write-Host "pg_ctl stop 未停干净，强杀 A 实例进程树 PID $aPid"
        # 先子进程后 postmaster：Windows 上 postgres 子进程不会因父进程消失而自行退出，顺序反过来会留下占着数据目录的孤儿
        Get-Process postgres -ErrorAction SilentlyContinue | Where-Object { $_.Parent.Id -eq $aPid } | Stop-Process -Force -ErrorAction SilentlyContinue
        Stop-Process -Id $aPid -Force -ErrorAction SilentlyContinue
    } else {
        Write-Host "5432 仍被监听（PID $aPid），但不是 pg-a 的 postgres 进程，不杀——请人工确认后重跑" -f Yellow
    }
    Start-Sleep 2
}
# 清掉 A 可能残留的 standby 标识（上轮脚本可能留下）
Remove-Item "$root\pg-a\standby.signal" -Force -ErrorAction SilentlyContinue
$rewindOut = & (Join-Path $bin 'pg_rewind.exe') -D "$root\pg-a" --source-server="host=127.0.0.1 port=5433 user=postgres dbname=postgres" 2>&1 | Out-String
Write-Host ("pg_rewind: " + ($rewindOut.Trim() -split "`n" | Select-Object -Last 1))
# 重建 standby.signal + primary_conninfo 指向 B（并覆盖 port 回 5432）
'' | Set-Content "$root\pg-a\standby.signal" -NoNewline
$acfA = "$root\pg-a\postgresql.auto.conf"
$acfText = [System.IO.File]::ReadAllText($acfA)
$acfText = ($acfText -split "`n" | Where-Object { $_ -notmatch 'primary_conninfo|^\s*port\s*=' }) -join "`n"
$acfText += "primary_conninfo = 'host=127.0.0.1 port=5433 user=postgres application_name=hotha'`nport = 5432`n"
[System.IO.File]::WriteAllText($acfA, $acfText, [System.Text.UTF8Encoding]::new($false))
& (Join-Path $bin 'pg_ctl.exe') -D "$root\pg-a" -l "$root\pg-a\server2.log" -w -t 30 start 2>&1 | Select-Object -Last 1
Start-Sleep 4
$aRecovered = PgA 'SELECT pg_is_in_recovery()'
Check 'A 已降级为 B 的 standby' ($aRecovered -eq 't')
$rowInA = PgA "SELECT COUNT(*) FROM hotha_demo WHERE item='接管后-新主写入'"
Check '新主 B 的写入传播到降级后的 A' ($rowInA -eq '1')

Write-Host ""
if ($failCount -eq 0) {
    Write-Host "========== PostgreSQL 流复制链路真实验证：全部通过 ==========" -ForegroundColor Green
    exit 0
} else {
    Write-Host "========== PostgreSQL 验证失败 $failCount 项 ==========" -ForegroundColor Red
    exit 1
}
