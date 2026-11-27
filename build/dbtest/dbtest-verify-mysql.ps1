# HotHA MySQL Provider 真实链路测试（依赖 dbtest-setup-mysql.ps1 已跑通）
# 验证：连接→GTID 复制搭建→写入传播→追平判定→Promote（B 升主）→原 A 只读降级
# 用法：powershell -ExecutionPolicy Bypass -File build\dbtest\dbtest-verify-mysql.ps1

$ErrorActionPreference = 'Continue'
$root = 'E:\hotstandby-dbtest'
$mysqlRoot = Join-Path $root 'mysql-8.0.46-winx64'
$mysql = Join-Path $mysqlRoot 'bin\mysql.exe'
$dump = Join-Path $mysqlRoot 'bin\mysqldump.exe'
$pass = 'hotha-test-2026'
$passRepl = 'hotha-repl-2026'

$failCount = 0
function Check($name, $ok, $detail='') {
    if ($ok) { Write-Host "[PASS] $name" -ForegroundColor Green }
    else { Write-Host "[FAIL] $name $detail" -ForegroundColor Red; $script:failCount++ }
}
function Sql($port, $sql) { & $mysql -h 127.0.0.1 -P $port -u root "-p$pass" --connect-timeout=5 -N -s -e $sql 2>$null }
function SqlRaw($port, $sql) { & $mysql -h 127.0.0.1 -P $port -u root "-p$pass" --connect-timeout=5 -e $sql 2>$null }


# --- 步骤0：状态复位（幂等重跑）---
foreach ($p in 3306, 3307) {
    SqlRaw $p "STOP REPLICA; RESET REPLICA ALL; SET GLOBAL read_only=0; SET GLOBAL super_read_only=0;"
    Sql $p "CREATE DATABASE IF NOT EXISTS hotha_demo" | Out-Null
    Sql $p "CREATE TABLE IF NOT EXISTS hotha_demo.orders(id INT AUTO_INCREMENT PRIMARY KEY, item VARCHAR(100), ts TIMESTAMP DEFAULT CURRENT_TIMESTAMP)" | Out-Null
    Sql $p "DELETE FROM hotha_demo.orders" | Out-Null
}
Write-Host "=== HotHA MySQL 同步链路真实验证 $(Get-Date -Format HH:mm:ss) ===" -ForegroundColor Cyan

# 1) 双实例在线
Check '实例 A(3306) 在线' ((Sql 3306 'SELECT 1') -eq '1')
Check '实例 B(3307) 在线' ((Sql 3307 'SELECT 1') -eq '1')
Check 'A 的 GTID 开启' ((Sql 3306 "SELECT @@gtid_mode") -match 'ON')
Check 'B 的 GTID 开启' ((Sql 3307 "SELECT @@gtid_mode") -match 'ON')

# 2) 种子：A→B（mysqldump 全量）
Write-Host "`n--- 步骤2：种子同步（A 的 hotha_demo 灌入 B）---"
# A 侧 binlog/GTID 历史清零（2026-10-20 实测坑：数据目录残留数日旧 binlog 时，AUTO_POSITION
# 从头重放全部历史事件——事件时间戳是旧的，Seconds_Behind_Source 显示数十万秒且追赶远超
# 脚本的 4s 判定窗口；双侧同刻清零后事件时间戳从现在开始，追赶即时完成）
SqlRaw 3306 "RESET BINARY LOGS AND GTIDS;" 2>$null
if ($LASTEXITCODE -ne 0) { SqlRaw 3306 "RESET MASTER;" 2>$null }
$insert1 = Sql 3306 "INSERT INTO hotha_demo.orders(item) VALUES('种子前-数据1'),('种子前-数据2');"
$dumpOut = & $dump -h 127.0.0.1 -P 3306 -u root "-p$pass" --single-transaction --source-data=2 --databases hotha_demo 2>$null
if (-not $dumpOut) { $dumpOut = & $dump -h 127.0.0.1 -P 3306 -u root "-p$pass" --single-transaction --master-data=2 --databases hotha_demo 2>$null }
Check 'mysqldump 导出成功' ($null -ne $dumpOut -and $dumpOut.Count -gt 10) "行数: $($dumpOut.Count)"
# B 侧导入
# B 侧清 GTID 历史（重灌语义，与 Provider 的 RESET BINARY LOGS 设计一致）
SqlRaw 3307 "RESET BINARY LOGS AND GTIDS;" 2>$null
if ($LASTEXITCODE -ne 0) { SqlRaw 3307 "RESET MASTER;" 2>$null }
# PS 管道传 SQL 会因编码坏损 → 走临时文件（UTF-8 无 BOM）
$tmpDump = Join-Path $env:TEMP "hotha-seed.sql"
[System.IO.File]::WriteAllLines($tmpDump, [string[]]$dumpOut, [System.Text.UTF8Encoding]::new($false))
& $mysql -h 127.0.0.1 -P 3307 -u root "-p$pass" --default-character-set=utf8mb4 -e "source $tmpDump" 2>$null
$rowsInB = Sql 3307 "SELECT COUNT(*) FROM hotha_demo.orders"
Check 'B 收到种子数据' ($rowsInB -ge 2) "B 计数: $rowsInB"

# 3) 搭建 GTID 复制 A→B（CHANGE REPLICATION SOURCE TO ... SOURCE_AUTO_POSITION）
Write-Host "`n--- 步骤3：搭建 A→B GTID 复制 ---"
SqlRaw 3307 "STOP REPLICA; RESET REPLICA ALL;"
$changeOut = & $mysql -h 127.0.0.1 -P 3307 -u root "-p$pass" -e "CHANGE REPLICATION SOURCE TO SOURCE_HOST='127.0.0.1', SOURCE_PORT=3306, SOURCE_USER='repl', SOURCE_PASSWORD='$passRepl', SOURCE_AUTO_POSITION=1, GET_SOURCE_PUBLIC_KEY=1; START REPLICA;" 2>&1
if ($LASTEXITCODE -ne 0) {
    # 5.7 语法回退
    & $mysql -h 127.0.0.1 -P 3307 -u root "-p$pass" -e "CHANGE MASTER TO MASTER_HOST='127.0.0.1', MASTER_PORT=3306, MASTER_USER='repl', MASTER_PASSWORD='$passRepl', MASTER_AUTO_POSITION=1; START SLAVE;" 2>$null
}
Start-Sleep 4
$replicaStatus = & $mysql -h 127.0.0.1 -P 3307 -u root "-p$pass" -e "SHOW REPLICA STATUS\G" 2>$null
if (-not $replicaStatus) { $replicaStatus = & $mysql -h 127.0.0.1 -P 3307 -u root "-p$pass" -e "SHOW SLAVE STATUS\G" 2>$null }
$statusFresh = & $mysql -h 127.0.0.1 -P 3307 -u root "-p$pass" -e "SHOW REPLICA STATUS\G" 2>$null
if (-not $statusFresh) { $statusFresh = & $mysql -h 127.0.0.1 -P 3307 -u root "-p$pass" -e "SHOW SLAVE STATUS\G" 2>$null }
$ioRunning  = ($statusFresh | Select-String '\s*(Replica|Slave)_IO_Running: Yes').Count -gt 0
$sqlRunning = ($statusFresh | Select-String '\s*(Replica|Slave)_SQL_Running: Yes').Count -gt 0
Check '复制 IO 线程运行' $ioRunning
Check '复制 SQL 线程运行' $sqlRunning

# 4) 写入传播验证（A 写 → B 自动到）
SqlRaw 3306 "INSERT INTO hotha_demo.orders(item) VALUES('复制测试-实时写入');"
Start-Sleep 3
$rowInB = Sql 3307 "SELECT COUNT(*) FROM hotha_demo.orders WHERE item='复制测试-实时写入'"
Check 'A 的写入实时传播到 B' ($rowInB -eq '1')

# 5) 追平判定（Seconds_Behind_Master = 0）
$statusLag = & $mysql -h 127.0.0.1 -P 3307 -u root "-p$pass" -e "SHOW REPLICA STATUS\G" 2>$null
if (-not $statusLag) { $statusLag = & $mysql -h 127.0.0.1 -P 3307 -u root "-p$pass" -e "SHOW SLAVE STATUS\G" 2>$null }
$behindLine = $statusLag | Select-String 'Seconds_Behind_(Master|Source): (\d+)'
$behind = if ($behindLine) { $behindLine.Matches[0].Groups[2].Value } else { '' }
Check 'B 已追平（延迟=0）' ($behind -eq '0') "当前延迟: ${behind}s"

# 6) Promote 演练：B 升主（STOP REPLICA; RESET REPLICA ALL; read_only=0）
Write-Host "`n--- 步骤6：B 升主（模拟故障接管）---"
SqlRaw 3307 "STOP REPLICA; RESET REPLICA ALL; SET GLOBAL read_only=0; SET GLOBAL super_read_only=0;"
$promoted = Sql 3307 "SELECT @@read_only"
Check 'B 已可写（read_only=0）' ($promoted -eq '0')

# 7) 反向：新主 B 写，原主 A 降级为 B 的从库（Demote 语义）
Write-Host "`n--- 步骤7：A 降级为 B 的备库（方向反转）---"
SqlRaw 3306 "SET GLOBAL read_only=1; SET GLOBAL super_read_only=1;"
Sql 3307 "INSERT INTO hotha_demo.orders(item) VALUES('接管后-新主写入');" | Out-Null
& $mysql -h 127.0.0.1 -P 3306 -u root "-p$pass" -e "CHANGE REPLICATION SOURCE TO SOURCE_HOST='127.0.0.1', SOURCE_PORT=3307, SOURCE_USER='repl', SOURCE_PASSWORD='$passRepl', SOURCE_AUTO_POSITION=1, GET_SOURCE_PUBLIC_KEY=1; START REPLICA;" 2>$null
if ($LASTEXITCODE -ne 0) {
    & $mysql -h 127.0.0.1 -P 3306 -u root "-p$pass" -e "CHANGE MASTER TO MASTER_HOST='127.0.0.1', MASTER_PORT=3307, MASTER_USER='repl', MASTER_PASSWORD='$passRepl', MASTER_AUTO_POSITION=1; START SLAVE;" 2>$null
}
Start-Sleep 4
$rowInA = Sql 3306 "SELECT COUNT(*) FROM hotha_demo.orders WHERE item='接管后-新主写入'"
Check '新主 B 的写入传播到降级后的 A' ($rowInA -eq '1')

# 8) 收尾摘要
Write-Host ""
if ($failCount -eq 0) {
    Write-Host "========== MySQL 同步链路真实验证：全部通过 ==========" -ForegroundColor Green
    exit 0
} else {
    Write-Host "========== MySQL 验证失败 $failCount 项 ==========" -ForegroundColor Red
    exit 1
}
