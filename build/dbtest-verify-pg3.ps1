# HotHA PG 全链路验证·一次性同步版（A 主已就绪 5432）
# 种子→B standby→传播→promote→rewind 反转→反向传播；全部步骤同步、可重跑
$bin = 'D:\hotstandby-dbtest\pgsql\bin'
$env:PGPASSWORD = 'hotha-test-2026'
$psql = "$bin\psql.exe"
$fail = 0
function Check($n,$ok,$d=''){ if($ok){Write-Host "[PASS] $n" -f Green}else{Write-Host "[FAIL] $n $d" -f Red;$script:fail++} }
function PgA($sql){ & $psql -h 127.0.0.1 -p 5432 -U postgres -d postgres -t -A -c $sql 2>$null }

Write-Host "=== PG 全链路（同步版）$(Get-Date -Format HH:mm:ss) ===" -f Cyan
Check 'A 主库在线' ((PgA 'SELECT pg_is_in_recovery()') -eq 'f')

# 种子（B 目录已删，全新 basebackup；不用 -w 的 pg_ctl 直接调用postgres.exe 后台起）
$env:PGPASSWORD='hotha-test-2026'
& "$bin\pg_basebackup.exe" -h 127.0.0.1 -p 5432 -U postgres -D 'D:\hotstandby-dbtest\pg-b' -Fp -Xs -P -R --slot=hotha_slot 2>$null
$seedOk = (Test-Path 'D:\hotstandby-dbtest\pg-b\standby.signal') -and (Test-Path 'D:\hotstandby-dbtest\pg-b\PG_VERSION')
Check 'pg_basebackup 种子' $seedOk
if (-not $seedOk) { Write-Host '种子失败，终止' -f Red; exit 1 }

# 改端口 5433 + 起 B（直接 postgres.exe 后台，绕开 pg_ctl 交互）
$acf = 'D:\hotstandby-dbtest\pg-b\postgresql.auto.conf'
$t = [System.IO.File]::ReadAllText($acf)
$t = ($t -split "`n" | Where-Object { $_ -notmatch '^\s*port\s*=' }) -join "`n"
$t += "port = 5433`n"
[System.IO.File]::WriteAllText($acf, $t, [System.Text.UTF8Encoding]::new($false))
Start-Process -FilePath "$bin\postgres.exe" -ArgumentList '-D','D:\hotstandby-dbtest\pg-b' -WindowStyle Hidden -RedirectStandardError 'D:\hotstandby-dbtest\pg-b\boot.log'
Start-Sleep 6
$ok5433 = [bool](netstat -ano | Select-String ':5433.*LISTENING')
Check 'B standby 启动（5433）' $ok5433
function PgB($sql){ & $psql -h 127.0.0.1 -p 5433 -U postgres -d postgres -t -A -c $sql 2>$null }
Check 'B 处于恢复模式' ((PgB 'SELECT pg_is_in_recovery()') -eq 't')

# 传播
PgA "INSERT INTO hotha_demo(item) VALUES ('sync3-live');" | Out-Null
Start-Sleep 4
$live = PgB "SELECT COUNT(*) FROM hotha_demo WHERE item='sync3-live'"
Check '实时传播 A→B' ($live -eq '1')

# 追平
$la = PgA 'SELECT pg_current_wal_lsn()'
Start-Sleep 2
$lb = PgB 'SELECT pg_last_wal_replay_lsn()'
Check "LSN 收敛（$la = $lb）" ($la -eq $lb)

# Promote
PgB 'SELECT pg_promote(wait := true);' | Out-Null
Start-Sleep 3
Check 'B 升主（pg_promote）' ((PgB 'SELECT pg_is_in_recovery()') -eq 'f')

# 新主写
PgB "INSERT INTO hotha_demo(item) VALUES ('sync3-after-promote');" | Out-Null
Check '新主 B 可写' ((PgB "SELECT COUNT(*) FROM hotha_demo WHERE item='sync3-after-promote'") -eq '1')

# Rewind A→B 的备
$aPidLine = (netstat -ano | Select-String ':5432.*LISTENING')
if ($aPidLine) {
    $aPid = ($aPidLine[0].ToString().Trim() -split '\s+')[-1]
    Stop-Process -Id $aPid -Force -ErrorAction SilentlyContinue
    Get-Process postgres -ErrorAction SilentlyContinue | Where-Object { $_.Parent.Id -eq [int]$aPid } | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep 3
}
$rw = & "$bin\pg_rewind.exe" -D 'D:\hotstandby-dbtest\pg-a' --source-server="host=127.0.0.1 port=5433 user=postgres dbname=postgres" 2>&1 | Out-String
$rwOk = $LASTEXITCODE -eq 0
Check 'pg_rewind A 回退到新主' $rwOk (($rw.Trim() -split "`n") | Select-Object -Last 1)
if ($rwOk) {
    '' | Set-Content 'D:\hotstandby-dbtest\pg-a\standby.signal' -NoNewline
    $acfa = 'D:\hotstandby-dbtest\pg-a\postgresql.auto.conf'
    $ta = [System.IO.File]::ReadAllText($acfa)
    $ta = ($ta -split "`n" | Where-Object { $_ -notmatch 'primary_conninfo' }) -join "`n"
    $ta += "primary_conninfo = 'host=127.0.0.1 port=5433 user=postgres application_name=hotha'`n"
    [System.IO.File]::WriteAllText($acfa, $ta, [System.Text.UTF8Encoding]::new($false))
    Start-Process -FilePath "$bin\postgres.exe" -ArgumentList '-D','D:\hotstandby-dbtest\pg-a' -WindowStyle Hidden -RedirectStandardError 'D:\hotstandby-dbtest\pg-a\boot.log'
    Start-Sleep 6
    Check 'A 降级为 B 的 standby' ((PgA 'SELECT pg_is_in_recovery()') -eq 't')
    $rowA = PgA "SELECT COUNT(*) FROM hotha_demo WHERE item='sync3-after-promote'"
    Check '反向传播 B→A' ($rowA -eq '1')
}

Write-Host ""
if($fail -eq 0){ Write-Host "========== PG 全链路：全部通过 ==========" -f Green; exit 0 }
else { Write-Host "========== 失败 $fail 项 ==========" -f Red; exit 1 }
