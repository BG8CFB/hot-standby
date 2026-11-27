# HotHA PostgreSQL 链路验证·下半场（B standby 已起：5433 在流复制中）
# 直接验证：传播→追平→promote→新主写→rewind 反转
$bin = 'D:\hotstandby-dbtest\pgsql\bin'
$env:PGPASSWORD = 'hotha-test-2026'
$psql = "$bin\psql.exe"
$fail = 0
function Check($n,$ok,$d=''){ if($ok){Write-Host "[PASS] $n" -f Green}else{Write-Host "[FAIL] $n $d" -f Red;$script:fail++} }
function PgA($sql){ & $psql -h 127.0.0.1 -p 5432 -U postgres -d postgres -t -A -c $sql 2>$null }
function PgB($sql){ & $psql -h 127.0.0.1 -p 5433 -U postgres -d postgres -t -A -c $sql 2>$null }

Write-Host "=== PG 链路下半场验证 $(Get-Date -Format HH:mm:ss) ===" -f Cyan
Check 'A(5432) 在线' ((PgA 'SELECT 1') -eq '1')
Check 'B(5433) 在线' ((PgB 'SELECT 1') -eq '1')
$rec = PgB 'SELECT pg_is_in_recovery()'
Check 'B 为 standby（恢复模式）' ($rec -eq 't')

# 写传播
PgA "INSERT INTO hotha_demo(item) VALUES ('stream-live');" | Out-Null
Start-Sleep 3
$live = PgB "SELECT COUNT(*) FROM hotha_demo WHERE item='stream-live'"
Check '实时流复制传播 A→B' ($live -eq '1')

# 追平（LSN 收敛）
$la = PgA 'SELECT pg_current_wal_lsn()'
Start-Sleep 2
$lb = PgB 'SELECT pg_last_wal_replay_lsn()'
Check "LSN 收敛（A=$la B=$lb）" ($la -eq $lb)

# Promote B
PgB 'SELECT pg_promote(wait := true);' | Out-Null
Start-Sleep 2
$isP = PgB 'SELECT pg_is_in_recovery()'
Check 'B 升主成功（pg_promote）' ($isP -eq 'f')

# 新主写
PgB "INSERT INTO hotha_demo(item) VALUES ('after-promote');" | Out-Null
$nw = PgB "SELECT COUNT(*) FROM hotha_demo WHERE item='after-promote'"
Check '新主 B 可写' ($nw -eq '1')

# rewind 反转：A→B 的备
Get-Process postgres -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowTitle -eq '' } | Out-Null
# 找 A 的 postmaster（5432 监听者）单独停
$aPidLine = (netstat -ano | Select-String ':5432.*LISTENING')
if ($aPidLine) {
    $aPid = ($aPidLine[0].ToString().Trim() -split '\s+')[-1]
    & "$bin\pg_ctl.exe" -D 'D:\hotstandby-dbtest\pg-a' -m fast stop 2>$null
    Start-Sleep 2
    if (Get-Process -Id $aPid -ErrorAction SilentlyContinue) { Stop-Process -Id $aPid -Force -ErrorAction SilentlyContinue; Start-Sleep 1 }
}
$rw = & "$bin\pg_rewind.exe" -D 'D:\hotstandby-dbtest\pg-a' --source-server="host=127.0.0.1 port=5433 user=postgres dbname=postgres" 2>&1 | Out-String
Write-Host ("pg_rewind: " + (($rw.Trim() -split "`n") | Select-Object -Last 1))
'' | Set-Content 'D:\hotstandby-dbtest\pg-a\standby.signal' -NoNewline
$acf = 'D:\hotstandby-dbtest\pg-a\postgresql.auto.conf'
$t = [System.IO.File]::ReadAllText($acf)
$t = ($t -split "`n" | Where-Object { $_ -notmatch 'primary_conninfo' }) -join "`n"
$t += "primary_conninfo = 'host=127.0.0.1 port=5433 user=postgres application_name=hotha'`n"
[System.IO.File]::WriteAllText($acf, $t, [System.Text.UTF8Encoding]::new($false))
& "$bin\pg_ctl.exe" -D 'D:\hotstandby-dbtest\pg-a' -l 'D:\hotstandby-dbtest\pg-a\server3.log' -w -t 30 start 2>&1 | Out-Null
Start-Sleep 6
$aRec = PgA 'SELECT pg_is_in_recovery()'
Check 'A 降级为 B 的 standby' ($aRec -eq 't')
$rowA = PgA "SELECT COUNT(*) FROM hotha_demo WHERE item='after-promote'"
Check '新主 B 的写入传播到降级后的 A' ($rowA -eq '1')

Write-Host ""
if($fail -eq 0){ Write-Host "========== PG 链路下半场：全部通过 ==========" -f Green; exit 0 }
else { Write-Host "========== 失败 $fail 项 ==========" -f Red; exit 1 }
