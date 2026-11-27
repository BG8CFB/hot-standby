# HotHA PostgreSQL Tier-A 真实链路验证（Docker 双容器，对齐 Provider 的流复制路线）
# 验证：复制槽 → pg_basebackup 种子（B 从 A 拉）→ standby 启动 → 写入传播 → LSN 收敛 →
#       pg_ctl promote（B 升主）→ pg_rewind（A 降级接新主）→ 方向反转后写入传播回 A
# 用法：powershell -File build\dbtest\dbtest-pg-docker.ps1 -Major 16   （12/14/16/17）
#       -Reset 先销毁重建该版本双容器（角色状态清零，推荐首轮使用）
param(
    [Parameter(Mandatory = $true)][ValidateSet('12', '14', '16', '17')][string]$Major,
    [switch]$Reset
)
$ErrorActionPreference = 'Continue'
$s = "pg$Major"; $a = "hotha-$s-a"; $b = "hotha-$s-b"
$img = "postgres:$Major-alpine"
$pass = 'hotha-test-2026'
$dataDir = '/var/lib/postgresql/data'
$failCount = 0
function Check($name, $ok, $detail = '') {
    if ($ok) { Write-Host "[PASS] $name" -ForegroundColor Green }
    else { Write-Host "[FAIL] $name $detail" -ForegroundColor Red; $script:failCount++ }
}
function Pg([string]$c, [string]$sql) {
    docker exec -e PGPASSWORD=$pass $c psql -U postgres -d postgres -t -A -c $sql 2>$null
}
function PgExec([string]$c, [string]$sql) {
    docker exec -e PGPASSWORD=$pass $c psql -U postgres -d postgres -c $sql 2>$null
}
function Wait-Pg([string]$c, [int]$sec = 60) {
    $deadline = (Get-Date).AddSeconds($sec)
    while ((Get-Date) -lt $deadline) {
        if ((Pg $c 'SELECT 1') -eq '1') { return $true }
        Start-Sleep 2
    }
    return $false
}
# 备/降级配置注入：PG12+ 一律 standby.signal + auto.conf（recovery.conf 是 PG11- 机制，PG12 起已移除，与产品 PgVersion.cs 分界一致）
# 辅助容器必须 --volumes-from 目标容器：官方镜像在 $dataDir 声明了 VOLUME，不带此参数会写进辅助容器自己的匿名卷（数据即丢）

Write-Host "=== PostgreSQL $Major Docker 流复制链路真实验证 $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') ===" -ForegroundColor Cyan

if ($Reset) {
    docker rm -f $a $b 2>$null | Out-Null
    & "$PSScriptRoot\dbtest-docker-up.ps1" -Suite $s | Out-Null
}

# 上轮全绿结束态是「A 已反转为 B 的 standby」：直接重跑会把 A 当主库用而静默失败。
# 检测到 A 处于恢复态即强制重建双容器，保证幂等。
if ((Pg $a 'SELECT pg_is_in_recovery()') -eq 't') {
    Write-Host '检测到 A 处于 standby（上轮方向反转的结束态），强制重建环境…' -ForegroundColor Yellow
    docker rm -f $a $b 2>$null | Out-Null
    & "$PSScriptRoot\dbtest-docker-up.ps1" -Suite $s | Out-Null
}

# 1) 双实例在线；槽与种子数据准备
Check '实例 A 在线' ((Pg $a 'SELECT 1') -eq '1')
Check '实例 B 在线' ((Pg $b 'SELECT 1') -eq '1')
if (-not ((Pg $a 'SELECT 1') -eq '1' -and (Pg $b 'SELECT 1') -eq '1')) { Write-Host '实例不在线，中止' -ForegroundColor Red; exit 1 }
Check 'A wal_level=replica' ((Pg $a 'SHOW wal_level') -match 'replica')
PgExec $a "SELECT pg_drop_replication_slot('hotha_slot') FROM pg_replication_slots WHERE slot_name='hotha_slot';" 2>$null
PgExec $b "SELECT pg_drop_replication_slot('hotha_slot') FROM pg_replication_slots WHERE slot_name='hotha_slot';" 2>$null
# 官方镜像默认 pg_hba.conf 无 replication 条目：跨容器 basebackup/walsender 与 pg_rewind 都会被拒。
# 追加 replication + 普通 host 两行 md5（md5 方法遇到 SCRAM 存储的密码自动按 SCRAM 认证，PG12~17 通用）
foreach ($c in $a, $b) {
    # 不用引号：echo 多词参数本身不需要引号，避免 PS5.1→docker→sh 三层引号重排；grep 已存在则不重复追加
    docker exec $c sh -c "grep -q 'host replication all all' $dataDir/pg_hba.conf || echo host replication all all md5 >> $dataDir/pg_hba.conf"
    docker exec $c sh -c "grep -q '^host all all all md5' $dataDir/pg_hba.conf || echo host all all all md5 >> $dataDir/pg_hba.conf"
    PgExec $c 'SELECT pg_reload_conf();'
}
# pg_rewind 要回读旧主分叉点之前的本地 WAL：提高保留量防回收（PG12=wal_keep_segments，13+=wal_keep_size）
$keepSql = if ([int]$Major -ge 13) { "ALTER SYSTEM SET wal_keep_size = '512MB';" } else { "ALTER SYSTEM SET wal_keep_segments = '32';" }
PgExec $a $keepSql; PgExec $b $keepSql
PgExec $a 'SELECT pg_reload_conf();'; PgExec $b 'SELECT pg_reload_conf();'
PgExec $a "SELECT pg_create_physical_replication_slot('hotha_slot');"
PgExec $a "CREATE TABLE IF NOT EXISTS hotha_demo(id serial primary key, item text, ts timestamp default now());"
PgExec $a "TRUNCATE hotha_demo;"
PgExec $a "INSERT INTO hotha_demo(item) VALUES ('种子前-数据1'),('种子前-数据2');"

# 2) 种子：停 B → 空数据目录 → pg_basebackup 从 A 拉（跨容器走 hotha-net）
#    PS5.1 原生参数传递会剥掉双引号 → 配置内容一律 base64（纯安全字符，零引号）；
#    辅助容器 --user postgres 直跑（PG 工具拒绝 root），PGPASSWORD 走 -e 注入
function ConfToB64([string]$text) {
    return [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($text))
}
docker stop $b | Out-Null
# 版本边界与产品 PgVersion.cs 对齐：PG12 起 recovery.conf 已移除，一律 standby.signal + auto.conf
$connInfo = 'host=' + $a + ' port=5432 user=postgres password=' + $pass + ' application_name=hotha-standby'
$confText = "primary_conninfo = '$connInfo'" + "`n" + "primary_slot_name = 'hotha_slot'" + "`n"
$seedCmd = 'rm -rf ' + $dataDir + '/* && pg_basebackup -h ' + $a + ' -p 5432 -U postgres -D ' + $dataDir + ' -Fp -Xs --slot=hotha_slot' +
    ' && touch ' + $dataDir + '/standby.signal && echo ' + (ConfToB64 $confText) + ' | base64 -d >> ' + $dataDir + '/postgresql.auto.conf'
docker run --rm --user postgres --network hotha-net --volumes-from $b -e PGPASSWORD=$pass $img sh -c $seedCmd
docker start $b | Out-Null
Check '备机 B 已重启为 standby' (Wait-Pg $b 30)
$inRecovery = Pg $b 'SELECT pg_is_in_recovery()'
Check 'B 处于恢复（standby）模式' ($inRecovery -eq 't')

# 3) 写入传播
PgExec $a "INSERT INTO hotha_demo(item) VALUES ('流复制-实时写入');"
Start-Sleep 3
$rowInB = Pg $b "SELECT COUNT(*) FROM hotha_demo WHERE item='流复制-实时写入'"
Check 'A 写入实时流复制到 B' ($rowInB -eq '1')

# 4) LSN 收敛
Start-Sleep 2
$lsnA = Pg $a 'SELECT pg_current_wal_lsn()'
$lsnB = Pg $b 'SELECT pg_last_wal_replay_lsn()'
Check 'LSN 收敛（追平）' ($lsnA -eq $lsnB) "A=$lsnA B=$lsnB"

# 5) Promote B 升主（pg_ctl promote，PG12~17 通吃）
docker exec $b su postgres -c "pg_ctl -D $dataDir promote" 2>$null
Start-Sleep 3
$isPrimary = Pg $b 'SELECT pg_is_in_recovery()'
Check 'B 已提升为主（pg_is_in_recovery=f）' ($isPrimary -eq 'f')
PgExec $b "INSERT INTO hotha_demo(item) VALUES ('接管后-新主写入');"
$newRow = Pg $b "SELECT COUNT(*) FROM hotha_demo WHERE item='接管后-新主写入'"
Check '新主 B 可写' ($newRow -eq '1')

# 6) pg_rewind 方向反转：A 停机 → rewind 到 B 的时间线 → 以 standby 接 B
#    引号纪律同上：单引号包 conninfo（PS 不剥单引号），配置落盘走 base64
docker stop $a | Out-Null
$connInfoA = 'host=' + $b + ' port=5432 user=postgres password=' + $pass + ' application_name=hotha-rewound'
$rewindBase = 'rm -f ' + $dataDir + '/standby.signal ' + $dataDir + '/recovery.conf; pg_rewind -D ' + $dataDir + " --source-server='host=" + $b + ' port=5432 user=postgres dbname=postgres' + "'"
$confTextA = "primary_conninfo = '$connInfoA'" + "`n" + "primary_slot_name = 'hotha_slot'" + "`n"
$rewindCmd = $rewindBase + ' && touch ' + $dataDir + '/standby.signal && echo ' + (ConfToB64 $confTextA) + ' | base64 -d >> ' + $dataDir + '/postgresql.auto.conf'
docker run --rm --user postgres --network hotha-net --volumes-from $a -e PGPASSWORD=$pass $img sh -c $rewindCmd
PgExec $b "SELECT pg_create_physical_replication_slot('hotha_slot');" 2>$null
docker start $a | Out-Null
Check 'A 已重启' (Wait-Pg $a 30)
$aRecovered = Pg $a 'SELECT pg_is_in_recovery()'
Check 'A 已降级为 B 的 standby' ($aRecovered -eq 't')
Start-Sleep 3
$rowInA = Pg $a "SELECT COUNT(*) FROM hotha_demo WHERE item='接管后-新主写入'"
Check '新主 B 的写入传播到降级后的 A' ($rowInA -eq '1')

Write-Host ''
if ($failCount -eq 0) {
    Write-Host "========== PostgreSQL $Major Docker 流复制链路验证：全部通过 ==========" -ForegroundColor Green
    exit 0
} else {
    Write-Host "========== PostgreSQL $Major Docker 验证失败 $failCount 项 ==========" -ForegroundColor Red
    exit 1
}
