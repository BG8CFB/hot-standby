# HotHA MySQL Tier-A 真实链路验证（Docker 双容器，对齐 Provider 的 GTID 原生复制路线）
# 验证：GTID 开启 → mysqldump 种子（A→B）→ CHANGE ... SOURCE_AUTO_POSITION 复制 → 写入传播 →
#       追平 → B Promote（升主）→ 方向反转（A 降级为 B 的从库）→ 新主写入传播回 A
# 用法：powershell -File build\dbtest\dbtest-mysql-docker.ps1 -Tag 5.7   （或 8.0 / 8.4）
param([Parameter(Mandatory = $true)][ValidateSet('5.7', '8.0', '8.4')][string]$Tag)
$ErrorActionPreference = 'Continue'
$suffix = @{ '5.7' = '57'; '8.0' = '8'; '8.4' = '84' }[$Tag]
$a = "hotha-mysql$suffix-a"; $b = "hotha-mysql$suffix-b"
$pass = 'hotha-test-2026'; $passRepl = 'hotha-repl-2026'
$failCount = 0
function Check($name, $ok, $detail = '') {
    if ($ok) { Write-Host "[PASS] $name" -ForegroundColor Green }
    else { Write-Host "[FAIL] $name $detail" -ForegroundColor Red; $script:failCount++ }
}
function Sql([string]$c, [string]$sql) {
    docker exec $c mysql -uroot "-p$pass" --connect-timeout=5 -N -s -e $sql 2>$null
}
function SqlRaw([string]$c, [string]$sql) {
    docker exec $c mysql -uroot "-p$pass" --connect-timeout=5 -e $sql 2>$null
}
function ReplicaStatus([string]$c) {
    $r = docker exec $c mysql -uroot "-p$pass" -e "SHOW REPLICA STATUS\G" 2>$null
    if (-not $r) { $r = docker exec $c mysql -uroot "-p$pass" -e "SHOW SLAVE STATUS\G" 2>$null }
    return $r
}

Write-Host "=== MySQL $Tag Docker 双容器同步链路真实验证 $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') ===" -ForegroundColor Cyan

# 0) 状态复位（幂等重跑）
foreach ($c in $a, $b) {
    SqlRaw $c "STOP REPLICA; RESET REPLICA ALL;" 2>$null
    SqlRaw $c "STOP SLAVE; RESET SLAVE ALL;" 2>$null
    SqlRaw $c "SET GLOBAL read_only=0; SET GLOBAL super_read_only=0;"
    SqlRaw $c "CREATE DATABASE IF NOT EXISTS hotha_demo"
    SqlRaw $c "CREATE TABLE IF NOT EXISTS hotha_demo.orders(id INT AUTO_INCREMENT PRIMARY KEY, item VARCHAR(100), ts TIMESTAMP DEFAULT CURRENT_TIMESTAMP)"
    SqlRaw $c "DELETE FROM hotha_demo.orders"
    # 复制账号（方向反转要用，两端都建）
    SqlRaw $c "CREATE USER IF NOT EXISTS 'repl'@'%' IDENTIFIED BY '$passRepl';"
    SqlRaw $c "GRANT REPLICATION SLAVE ON *.* TO 'repl'@'%'; FLUSH PRIVILEGES;"
}

# 1) 双实例在线 + GTID
Check '实例 A 在线' ((Sql $a 'SELECT 1') -eq '1')
Check '实例 B 在线' ((Sql $b 'SELECT 1') -eq '1')
Check 'A 的 GTID 开启' ((Sql $a 'SELECT @@gtid_mode') -match 'ON') "gtid_mode=$(Sql $a 'SELECT @@gtid_mode')"
Check 'B 的 GTID 开启' ((Sql $b 'SELECT @@gtid_mode') -match 'ON')

# 2) 种子：A mysqldump（带 --master-data/--source-data=2 复制坐标，对齐产品 Provider 的位点模式）
#    dump 落到 A 容器 /tmp → docker cp 到宿主（保字节流不经过 PowerShell 管道）→ 解析坐标 → 推 B 导入
SqlRaw $a "INSERT INTO hotha_demo.orders(item) VALUES('种子前-数据1'),('种子前-数据2');"
$tmpSql = Join-Path $env:TEMP "hotha-mysql-$suffix-seed.sql"
docker exec $a sh -c "mysqldump -uroot -p$pass --single-transaction --master-data=2 --databases hotha_demo > /tmp/seed.sql" 2>$null
docker cp "${a}:/tmp/seed.sql" "$tmpSql" 2>$null | Out-Null
$dumpText = [System.IO.File]::ReadAllText($tmpSql)
Check 'mysqldump 导出成功（非空）' ($dumpText.Length -gt 1000) "字节数: $($dumpText.Length)"
# 解析复制坐标：--master-data=2 与 --source-data=2 两种注释形态（产品 SqlText.ParseLogCoordinate 同源逻辑）
$coord = ''
if ($dumpText -match "CHANGE (?:MASTER|REPLICATION SOURCE) TO (?:MASTER|SOURCE)_LOG_FILE='([^']+)', (?:MASTER|SOURCE)_LOG_POS=(\d+)") {
    $coord = "LOG_FILE='$($Matches[1])', LOG_POS=$($Matches[2])"
}
Check '解析出复制坐标（位点模式）' ($coord.Length -gt 0) $dumpText.Substring(0, [Math]::Min(200, $dumpText.Length))
SqlRaw $b "RESET BINARY LOGS AND GTIDS;" 2>$null
if ($LASTEXITCODE -ne 0) { SqlRaw $b "RESET MASTER;" 2>$null }
docker cp "$tmpSql" "${b}:/tmp/seed.sql" 2>$null | Out-Null
docker exec $b sh -c "mysql -uroot -p$pass --default-character-set=utf8mb4 -e 'source /tmp/seed.sql'" 2>$null
$rowsInB = Sql $b 'SELECT COUNT(*) FROM hotha_demo.orders'
Check 'mysqldump 种子同步成功' ($rowsInB -ge 2) "B 计数: $rowsInB"

# 3) 按位点挂载复制 A→B（容器名互访；8.x 与 5.7 双语法回退，对齐产品 Provider 路线）
SqlRaw $b "STOP REPLICA; RESET REPLICA ALL;"
docker exec $b mysql -uroot "-p$pass" -e "CHANGE REPLICATION SOURCE TO SOURCE_HOST='$a', SOURCE_PORT=3306, SOURCE_USER='repl', SOURCE_PASSWORD='$passRepl', SOURCE_LOG_FILE='$($Matches[1])', SOURCE_LOG_POS=$($Matches[2]), GET_SOURCE_PUBLIC_KEY=1; START REPLICA;" 2>$null
if ($LASTEXITCODE -ne 0) {
    docker exec $b mysql -uroot "-p$pass" -e "CHANGE MASTER TO MASTER_HOST='$a', MASTER_PORT=3306, MASTER_USER='repl', MASTER_PASSWORD='$passRepl', MASTER_LOG_FILE='$($Matches[1])', MASTER_LOG_POS=$($Matches[2]); START SLAVE;" 2>$null
}
Start-Sleep 4
$statusFresh = ReplicaStatus $b
$ioRunning = ($statusFresh | Select-String '(Replica|Slave)_IO_Running: Yes').Count -gt 0
$sqlRunning = ($statusFresh | Select-String '(Replica|Slave)_SQL_Running: Yes').Count -gt 0
Check '复制 IO 线程运行' $ioRunning
Check '复制 SQL 线程运行' $sqlRunning

# 4) 写入传播
SqlRaw $a "INSERT INTO hotha_demo.orders(item) VALUES('复制测试-实时写入');"
Start-Sleep 3
$rowInB = Sql $b "SELECT COUNT(*) FROM hotha_demo.orders WHERE item='复制测试-实时写入'"
Check 'A 的写入实时传播到 B' ($rowInB -eq '1')

# 5) 追平
$statusLag = ReplicaStatus $b
$behindLine = $statusLag | Select-String 'Seconds_Behind_(Master|Source): (\d+)'
$behind = if ($behindLine) { $behindLine.Matches[0].Groups[2].Value } else { '' }
Check 'B 已追平（延迟=0）' ($behind -eq '0') "当前延迟: ${behind}s"

# 6) Promote B 升主
SqlRaw $b "STOP REPLICA; RESET REPLICA ALL; SET GLOBAL read_only=0; SET GLOBAL super_read_only=0;"
$promoted = Sql $b 'SELECT @@read_only'
Check 'B 已可写（read_only=0）' ($promoted -eq '0')

# 7) 方向反转：A 降级为 B 的从库
SqlRaw $a "SET GLOBAL read_only=1; SET GLOBAL super_read_only=1;"
SqlRaw $b "INSERT INTO hotha_demo.orders(item) VALUES('接管后-新主写入');"
docker exec $a mysql -uroot "-p$pass" -e "CHANGE REPLICATION SOURCE TO SOURCE_HOST='$b', SOURCE_PORT=3306, SOURCE_USER='repl', SOURCE_PASSWORD='$passRepl', SOURCE_AUTO_POSITION=1, GET_SOURCE_PUBLIC_KEY=1; START REPLICA;" 2>$null
if ($LASTEXITCODE -ne 0) {
    docker exec $a mysql -uroot "-p$pass" -e "CHANGE MASTER TO MASTER_HOST='$b', MASTER_PORT=3306, MASTER_USER='repl', MASTER_PASSWORD='$passRepl', MASTER_AUTO_POSITION=1; START SLAVE;" 2>$null
}
Start-Sleep 4
$rowInA = Sql $a "SELECT COUNT(*) FROM hotha_demo.orders WHERE item='接管后-新主写入'"
Check '新主 B 的写入传播到降级后的 A' ($rowInA -eq '1')

Write-Host ''
if ($failCount -eq 0) {
    Write-Host "========== MySQL $Tag Docker 同步链路验证：全部通过 ==========" -ForegroundColor Green
    exit 0
} else {
    Write-Host "========== MySQL $Tag Docker 验证失败 $failCount 项 ==========" -ForegroundColor Red
    exit 1
}
