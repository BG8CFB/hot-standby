# HotHA MySQL 同步链路真实验证（Docker 双实例版；dbtest-verify-mysql.ps1 的容器化等价流程）
# 环境依赖：docker run 起的 hotha-mysql-a(127.0.0.1:3306)/hotha-mysql-b(127.0.0.1:3307)，GTID ON
# 验证：在线/GTID → 种子（mysqldump A→B）→ GTID 复制 A→B → 写入传播 → 追平 → B Promote → A 反向 Demote
# 灌备法（MySQL 官方标准）：dump 带 --set-gtid-purged=ON（内含 SET gtid_purged + SQL_LOG_BIN=0），
#   B 导入后 GTID 执行集 = A 的历史集，AUTO_POSITION 只拉 dump 之后的增量——与表历史状态解耦，
#   任意轮次重跑幂等。（OFF+空集方案会全量重放 A 的 binlog，正确性依赖 DELETE 历史恰好覆盖，实测会 1032/1062）
# 用法：powershell -ExecutionPolicy Bypass -File build\dbtest\dbtest-verify-mysql-docker.ps1
$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$pass = 'hotha-test-2026'
$passRepl = 'hotha-repl-2026'

$failCount = 0
function Check($name, $ok, $detail='') {
    if ($ok) { Write-Host "[PASS] $name" -ForegroundColor Green }
    else { Write-Host "[FAIL] $name $detail" -ForegroundColor Red; $script:failCount++ }
}
function Sql($container, $sql) {
    $out = docker exec $container mysql -uroot "-p$pass" --connect-timeout=5 -N -s -e $sql 2>$null
    return ($out | Where-Object { $_ -notmatch 'Warning.*password' })
}
function SqlRaw($container, $sql) {
    docker exec $container mysql -uroot "-p$pass" --connect-timeout=5 -e $sql 2>$null | Out-Null
}
# 尽力型：--force 容忍单条报错继续（如未配置复制时 STOP REPLICA 报 1200），用于状态复位类批处理；
# 其结果均由后续 Check 间接验证（线程状态/行数），不在静默中失真
function SqlBestEffort($container, $sql) {
    docker exec $container mysql -uroot "-p$pass" --connect-timeout=5 -f -e $sql 2>$null | Out-Null
}

# --- 步骤0：状态复位（幂等重跑）。解锁写必须先行且严格成功；复制清退尽力即可 ---
foreach ($c in 'hotha-mysql-a','hotha-mysql-b') {
    SqlRaw $c "SET GLOBAL read_only=0; SET GLOBAL super_read_only=0;"
    SqlBestEffort $c "STOP REPLICA; RESET REPLICA ALL;"
    Sql $c "CREATE DATABASE IF NOT EXISTS hotha_demo" | Out-Null
    Sql $c "CREATE TABLE IF NOT EXISTS hotha_demo.orders(id INT AUTO_INCREMENT PRIMARY KEY, item VARCHAR(100), ts TIMESTAMP DEFAULT CURRENT_TIMESTAMP)" | Out-Null
    SqlRaw $c "TRUNCATE TABLE hotha_demo.orders"
}
Write-Host "=== HotHA MySQL 同步链路真实验证（Docker 双实例 8.0）$(Get-Date -Format HH:mm:ss) ===" -ForegroundColor Cyan

# 1) 双实例在线与 GTID
Check '实例 A(3306) 在线且 GTID ON' ((Sql 'hotha-mysql-a' 'SELECT @@gtid_mode') -match 'ON')
Check '实例 B(3307) 在线且 GTID ON' ((Sql 'hotha-mysql-b' 'SELECT @@gtid_mode') -match 'ON')

# 2) 种子：A→B（容器内 mysqldump 落盘 + docker cp 两跳，绕开宿主侧文本管线重编码）
Write-Host "`n--- 步骤2：种子同步（A 的 hotha_demo 灌入 B）---"
Sql 'hotha-mysql-a' "INSERT INTO hotha_demo.orders(item) VALUES('种子前-数据1'),('种子前-数据2');" | Out-Null
$tmpDump = Join-Path $env:TEMP 'hotha-seed-docker.sql'
docker exec hotha-mysql-a sh -c "mysqldump -uroot -p$pass --single-transaction --source-data=2 --set-gtid-purged=ON --databases hotha_demo 2>/dev/null > /tmp/seed.sql"
docker cp hotha-mysql-a:/tmp/seed.sql $tmpDump
if (-not (Test-Path $tmpDump) -or (Get-Item $tmpDump).Length -lt 500) {
    # 8.0 旧小版本语法回退
    docker exec hotha-mysql-a sh -c "mysqldump -uroot -p$pass --single-transaction --master-data=2 --set-gtid-purged=ON --databases hotha_demo 2>/dev/null > /tmp/seed.sql"
    docker cp hotha-mysql-a:/tmp/seed.sql $tmpDump
}
$dumpLen = if (Test-Path $tmpDump) { (Get-Item $tmpDump).Length } else { 0 }
Check 'mysqldump 导出成功' ($dumpLen -gt 500) "字节数: $dumpLen"
# B 侧清执行集（SET gtid_purged 要求 executed 为空），导入后 B 的 GTID 集 = A 的历史集
SqlRaw 'hotha-mysql-b' "RESET MASTER;"
docker cp $tmpDump hotha-mysql-b:/tmp/seed.sql | Out-Null
docker exec hotha-mysql-b sh -c "mysql -uroot -p$pass --default-character-set=utf8mb4 -e 'source /tmp/seed.sql' 2>/dev/null" | Out-Null
$rowsInB = Sql 'hotha-mysql-b' "SELECT COUNT(*) FROM hotha_demo.orders"
Check 'B 收到种子数据' ($rowsInB -ge 2) "B 计数: $rowsInB"

# 3) 搭建 GTID 复制 A→B（容器网络：宿主侧网关 host.docker.internal）
Write-Host "`n--- 步骤3：搭建 A→B GTID 复制 ---"
SqlBestEffort 'hotha-mysql-b' "STOP REPLICA; RESET REPLICA ALL;"
docker exec hotha-mysql-b mysql -uroot "-p$pass" -e "CHANGE REPLICATION SOURCE TO SOURCE_HOST='host.docker.internal', SOURCE_PORT=3306, SOURCE_USER='repl', SOURCE_PASSWORD='$passRepl', SOURCE_AUTO_POSITION=1, GET_SOURCE_PUBLIC_KEY=1; START REPLICA;" 2>$null | Out-Null
Start-Sleep 4
$statusFresh = docker exec hotha-mysql-b mysql -uroot "-p$pass" -e "SHOW REPLICA STATUS\G" 2>$null
# \G 输出的字段名前有大量缩进，不能按 ^ 行首锚定（实测曾因此把运行中的线程误判为 FAIL）
$ioRunning  = ($statusFresh | Select-String '(Replica|Slave)_IO_Running:\s*Yes').Count -gt 0
$sqlRunning = ($statusFresh | Select-String '(Replica|Slave)_SQL_Running:\s*Yes').Count -gt 0
if (-not ($ioRunning -and $sqlRunning)) {
    $errLines = ($statusFresh | Select-String 'Last_(IO|SQL)_(Error|Errno)').Line
    Write-Host "  复制线程未就绪，错误详情: $($errLines -join ' | ')" -ForegroundColor Yellow
}
Check '复制 IO 线程运行' $ioRunning
Check '复制 SQL 线程运行' $sqlRunning

# 4) 写入传播验证（A 写 → B 自动到）
SqlRaw 'hotha-mysql-a' "INSERT INTO hotha_demo.orders(item) VALUES('复制测试-实时写入');"
Start-Sleep 3
$rowInB = Sql 'hotha-mysql-b' "SELECT COUNT(*) FROM hotha_demo.orders WHERE item='复制测试-实时写入'"
Check 'A 的写入实时传播到 B' ($rowInB -eq '1')

# 5) 追平判定（Seconds_Behind_Master = 0）
$statusLag = docker exec hotha-mysql-b mysql -uroot "-p$pass" -e "SHOW REPLICA STATUS\G" 2>$null
$behindLine = $statusLag | Select-String 'Seconds_Behind_(Master|Source): (\d+)'
$behind = if ($behindLine) { $behindLine.Matches[0].Groups[2].Value } else { '' }
Check 'B 已追平（延迟=0）' ($behind -eq '0') "当前延迟: ${behind}s"

# 6) Promote 演练：B 升主
Write-Host "`n--- 步骤6：B 升主（模拟故障接管）---"
SqlRaw 'hotha-mysql-b' "STOP REPLICA; RESET REPLICA ALL; SET GLOBAL read_only=0; SET GLOBAL super_read_only=0;"
$promoted = Sql 'hotha-mysql-b' "SELECT @@read_only"
Check 'B 已可写（read_only=0）' ($promoted -eq '0')

# 7) 反向：新主 B 写，原主 A 降级为 B 的从库（Demote 语义）。
# A 不清自身 GTID 执行集——AUTO_POSITION 声明历史后，B 只补差集（新主的增量），与灌备法闭环一致
Write-Host "`n--- 步骤7：A 降级为 B 的备库（方向反转）---"
SqlRaw 'hotha-mysql-a' "SET GLOBAL read_only=1; SET GLOBAL super_read_only=1;"
Sql 'hotha-mysql-b' "INSERT INTO hotha_demo.orders(item) VALUES('接管后-新主写入');" | Out-Null
SqlBestEffort 'hotha-mysql-a' "STOP REPLICA; RESET REPLICA ALL;"
docker exec hotha-mysql-a mysql -uroot "-p$pass" -e "CHANGE REPLICATION SOURCE TO SOURCE_HOST='host.docker.internal', SOURCE_PORT=3307, SOURCE_USER='repl', SOURCE_PASSWORD='$passRepl', SOURCE_AUTO_POSITION=1, GET_SOURCE_PUBLIC_KEY=1; START REPLICA;" 2>$null | Out-Null
Start-Sleep 4
$rowInA = Sql 'hotha-mysql-a' "SELECT COUNT(*) FROM hotha_demo.orders WHERE item='接管后-新主写入'"
Check '新主 B 的写入传播到降级后的 A' ($rowInA -eq '1')

# 8) 收尾
Remove-Item $tmpDump -Force -ErrorAction SilentlyContinue
Write-Host ""
if ($failCount -eq 0) {
    Write-Host "========== MySQL 同步链路真实验证（Docker）：全部通过 ==========" -ForegroundColor Green
    exit 0
} else {
    Write-Host "========== MySQL 验证失败 $failCount 项 ==========" -ForegroundColor Red
    exit 1
}
