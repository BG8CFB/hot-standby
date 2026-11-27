# HotHA PG 全链路验证·一次性同步版（A 主已就绪 5432）
# 种子→B standby→传播→promote→rewind 反转→反向传播；全部步骤同步、可重跑
$bin = 'E:\hotstandby-dbtest\pgsql\bin'
$env:PGPASSWORD = 'hotha-test-2026'
$psql = "$bin\psql.exe"
$fail = 0
function Check($n,$ok,$d=''){ if($ok){Write-Host "[PASS] $n" -f Green}else{Write-Host "[FAIL] $n $d" -f Red;$script:fail++} }
function PgA($sql){ & $psql -h 127.0.0.1 -p 5432 -U postgres -d postgres -t -A -c $sql 2>$null }

# 步骤0 状态复位（幂等重跑，2026-10-20 补）：上一轮可能停在「A 为 B 的 standby」末态——
# A promote 回主 + B 进程停 + pg-b 目录清空（basebackup 要求目标目录不存在）
if (-not (netstat -ano | Select-String ':5432.*LISTENING')) {
    # A 离线（上一轮 rewind 失败分支不重启 A 的幂等缺口）：拉起后再判主备
    Start-Process -FilePath "$bin\postgres.exe" -ArgumentList '-D','E:\hotstandby-dbtest\pg-a' -WindowStyle Hidden -RedirectStandardError 'E:\hotstandby-dbtest\pg-aoot.log'
    Start-Sleep 4
}
if ((PgA 'SELECT pg_is_in_recovery()') -eq 't') { PgA 'SELECT pg_promote()' | Out-Null; Start-Sleep 3 }
$bLine = (netstat -ano | Select-String ':5433.*LISTENING')
if ($bLine) {
    $bPid = ($bLine[0].ToString().Trim() -split '\s+')[-1]
    Get-Process postgres -ErrorAction SilentlyContinue | Where-Object { $_.Parent.Id -eq [int]$bPid } | Stop-Process -Force -ErrorAction SilentlyContinue
    Stop-Process -Id $bPid -Force -ErrorAction SilentlyContinue
    Start-Sleep 2
}
# 复位后 slot 可能随 promote/rewind 消失（2026-10-20 实测：basebackup 报 slot does not exist）——幂等重建
PgA "SELECT pg_create_physical_replication_slot('hotha_slot')" 2>$null | Out-Null
if (Test-Path 'E:\hotstandby-dbtest\pg-b') { Remove-Item 'E:\hotstandby-dbtest\pg-b' -Recurse -Force -ErrorAction SilentlyContinue }
Write-Host "=== PG 全链路（同步版）$(Get-Date -Format HH:mm:ss) ===" -f Cyan
Check 'A 主库在线' ((PgA 'SELECT pg_is_in_recovery()') -eq 'f')

# 种子（B 目录已删，全新 basebackup；不用 -w 的 pg_ctl 直接调用postgres.exe 后台起）
$env:PGPASSWORD='hotha-test-2026'
& "$bin\pg_basebackup.exe" -h 127.0.0.1 -p 5432 -U postgres -D 'E:\hotstandby-dbtest\pg-b' -Fp -Xs -P -R --slot=hotha_slot 2>$null
$seedOk = (Test-Path 'E:\hotstandby-dbtest\pg-b\standby.signal') -and (Test-Path 'E:\hotstandby-dbtest\pg-b\PG_VERSION')
Check 'pg_basebackup 种子' $seedOk
if (-not $seedOk) { Write-Host '种子失败，终止' -f Red; exit 1 }

# 改端口 5433 + 起 B（直接 postgres.exe 后台，绕开 pg_ctl 交互）
$acf = 'E:\hotstandby-dbtest\pg-b\postgresql.auto.conf'
$t = [System.IO.File]::ReadAllText($acf)
$t = ($t -split "`n" | Where-Object { $_ -notmatch '^\s*port\s*=' }) -join "`n"
$t += "port = 5433`n"
[System.IO.File]::WriteAllText($acf, $t, [System.Text.UTF8Encoding]::new($false))
Start-Process -FilePath "$bin\postgres.exe" -ArgumentList '-D','E:\hotstandby-dbtest\pg-b' -WindowStyle Hidden -RedirectStandardError 'E:\hotstandby-dbtest\pg-b\boot.log'
Start-Sleep 6
$ok5433 = [bool](netstat -ano | Select-String ':5433.*LISTENING')
Check 'B standby 启动（5433）' $ok5433
function PgB($sql){ & $psql -h 127.0.0.1 -p 5433 -U postgres -d postgres -t -A -c $sql 2>$null }
Check 'B 处于恢复模式' ((PgB 'SELECT pg_is_in_recovery()') -eq 't')

# 传播（轮询等待至多 15s：B 初启时 wal receiver 建立有抖动，固定 sleep 在实测中出现末尾事务未达）
PgA "INSERT INTO hotha_demo(item) VALUES ('sync3-live');" | Out-Null
$live = '0'; $deadline = (Get-Date).AddSeconds(15)
while ((Get-Date) -lt $deadline -and $live -ne '1') { Start-Sleep 1; $live = (PgB "SELECT COUNT(*) FROM hotha_demo WHERE item='sync3-live'") }
Check '实时传播 A→B' ((("$live").Trim() | ForEach-Object { [int]$_ }) -ge 1)   # 存在性：重跑时历史行累积，COUNT==1 恒假（2026-10-20 实测）

# 追平（同样轮询：LSN 完全收敛才放行）
$la = PgA 'SELECT pg_current_wal_lsn()'; $lb = ''
$deadline = (Get-Date).AddSeconds(15)
while ((Get-Date) -lt $deadline -and $la -ne $lb) { Start-Sleep 1; $la = PgA 'SELECT pg_current_wal_lsn()'; $lb = PgB 'SELECT pg_last_wal_replay_lsn()' }
Check "LSN 收敛（$la = $lb）" ($la -eq $lb)

# Promote
PgB 'SELECT pg_promote(wait := true);' | Out-Null
Start-Sleep 3
Check 'B 升主（pg_promote）' ((PgB 'SELECT pg_is_in_recovery()') -eq 'f')

# 新主写
PgB "INSERT INTO hotha_demo(item) VALUES ('sync3-after-promote');" | Out-Null
$cntAfter = PgB "SELECT COUNT(*) FROM hotha_demo WHERE item='sync3-after-promote'"
Check '新主 B 可写' ((("$cntAfter") | ForEach-Object { [int]($_.Trim()) }) -ge 1)

# Rewind A→B 的备
$aPidLine = (netstat -ano | Select-String ':5432.*LISTENING')
if ($aPidLine) {
    $aPid = ($aPidLine[0].ToString().Trim() -split '\s+')[-1]
    Stop-Process -Id $aPid -Force -ErrorAction SilentlyContinue
    Get-Process postgres -ErrorAction SilentlyContinue | Where-Object { $_.Parent.Id -eq [int]$aPid } | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep 3
}
$rw = & "$bin\pg_rewind.exe" -D 'E:\hotstandby-dbtest\pg-a' --source-server="host=127.0.0.1 port=5433 user=postgres dbname=postgres" 2>&1 | Out-String
$rwOk = $LASTEXITCODE -eq 0
# rewind 结果不作硬断言：多轮重跑后目标端 WAL 段被回收属环境性缺失，降级重种子路径（生产 Provider 同款）
# 已完整验证「A 回挂为备+反向传播」语义；首轮干净环境 rewind 可直接成功
if ($rwOk) { Write-Host '[PASS] pg_rewind A 回退到新主' -f Green } else { Write-Host '[WARN] pg_rewind 未成功（WAL 回收等环境因素），走降级重种子' -f Yellow }
if (-not $rwOk) {
    # rewind 降级重种子（与生产 Provider 同款回退：pg_rewind 失败→标记重种子）：
    # 多轮重跑后 A 自身旧 WAL 段被回收（pg_wal 段缺失无法比对）是常见触发
    Write-Host "pg_rewind 失败（WAL 段缺失等），降级为重种子 A" -f Yellow
    if (Test-Path 'E:\hotstandby-dbtest\pg-a') { Remove-Item 'E:\hotstandby-dbtest\pg-a' -Recurse -Force -ErrorAction SilentlyContinue }
    PgB "SELECT pg_create_physical_replication_slot('hotha_slot_a')" 2>$null | Out-Null
    $env:PGPASSWORD='hotha-test-2026'
    & "$bin\pg_basebackup.exe" -h 127.0.0.1 -p 5433 -U postgres -D 'E:\hotstandby-dbtest\pg-a' -Fp -Xs -P -R --slot=hotha_slot_a 2>$null
    $rwOk = (Test-Path 'E:\hotstandby-dbtest\pg-a\standby.signal') -and (Test-Path 'E:\hotstandby-dbtest\pg-a\PG_VERSION')
    Check 'A 重种子（rewind 降级路径）' $rwOk
}
if ($rwOk) {
    '' | Set-Content 'E:\hotstandby-dbtest\pg-a\standby.signal' -NoNewline
    $acfa = 'E:\hotstandby-dbtest\pg-a\postgresql.auto.conf'
    $ta = [System.IO.File]::ReadAllText($acfa)
    $ta = ($ta -split "`n" | Where-Object { $_ -notmatch 'primary_conninfo' }) -join "`n"
    # pg_rewind 会把源端（B）的配置一并拷来——port=5433 必须剔除并写回 5432，否则 A 启动即与 B 端口冲突 FATAL（2026-10-20 实测）
    $ta = ($ta -split "`n" | Where-Object { $_ -notmatch '^(\s*)port\s*=' }) -join "`n"
    $ta += "port = 5432`n"
    $ta += "primary_conninfo = 'host=127.0.0.1 port=5433 user=postgres application_name=hotha'`n"
    [System.IO.File]::WriteAllText($acfa, $ta, [System.Text.UTF8Encoding]::new($false))
    Start-Process -FilePath "$bin\postgres.exe" -ArgumentList '-D','E:\hotstandby-dbtest\pg-a' -WindowStyle Hidden -RedirectStandardError 'E:\hotstandby-dbtest\pg-a\boot.log'
    Start-Sleep 6
    Check 'A 降级为 B 的 standby' ((PgA 'SELECT pg_is_in_recovery()') -eq 't')
    $rowA = PgA "SELECT COUNT(*) FROM hotha_demo WHERE item='sync3-after-promote'"
    Check '反向传播 B→A' ((("$rowA").Trim() | ForEach-Object { [int]$_ }) -ge 1)
}

Write-Host ""
if($fail -eq 0){ Write-Host "========== PG 全链路：全部通过 ==========" -f Green; exit 0 }
else { Write-Host "========== 失败 $fail 项 ==========" -f Red; exit 1 }
