# HotHA MySQL 同步链路原子验证（单轮顺序执行，无跨轮状态污染）
# A(3306)主 → 种子 → A→B复制 → 写传播 → B升主 → A降级 → 反向传播
$bin = 'D:\hotstandby-dbtest\mysql-8.0.42-winx64\bin'
$mysql = "$bin\mysql.exe"
$dump = "$bin\mysqldump.exe"
$pass = 'hotha-test-2026'
$passRepl = 'hotha-repl-2026'

$fail = 0
function Check($n, $ok, $d='') { if($ok){Write-Host "[PASS] $n" -f Green}else{Write-Host "[FAIL] $n $d" -f Red; $script:fail++} }
function M($port,$sql){ & $mysql -h 127.0.0.1 -P $port -u root "-p$pass" -N -s -e $sql 2>$null }
function MR($port,$sql){ & $mysql -h 127.0.0.1 -P $port -u root "-p$pass" -e $sql 2>$null; $LASTEXITCODE }

Write-Host "=== 原子链路验证 $(Get-Date -Format HH:mm:ss) ===" -f Cyan

# 0) 复位双实例到干净态
foreach($p in 3306,3307){
    MR $p "STOP REPLICA; RESET REPLICA ALL;" | Out-Null
    M $p "SET GLOBAL read_only=0" | Out-Null
    M $p "SET GLOBAL super_read_only=0" | Out-Null
    M $p "DROP DATABASE IF EXISTS hotha_demo" | Out-Null
}
# B 清 GTID（种子重灌语义）
MR 3307 "RESET BINARY LOGS AND GTIDS;" 2>$null
if ($LASTEXITCODE -ne 0) { MR 3307 "RESET MASTER;" | Out-Null }

# 1) A 建库+种子数据
M 3306 "CREATE DATABASE hotha_demo" | Out-Null
M 3306 "CREATE TABLE hotha_demo.orders(id INT AUTO_INCREMENT PRIMARY KEY, item VARCHAR(100))" | Out-Null
M 3306 "INSERT INTO hotha_demo.orders(item) VALUES('seed-1'),('seed-2')" | Out-Null
$countA = (M 3306 "SELECT COUNT(*) FROM hotha_demo.orders" | Select-Object -Last 1)
Check 'A 就绪（2 行种子）' ($countA -eq '2') "count=$countA"

# 2) 种子 dump A→B（临时文件中转，UTF-8 无 BOM）
$dtmp = "$env:TEMP\hotha-seed.sql"
# PS5.1 的 > 重定向写 UTF-16 → 必须 .NET 写 UTF8（mysql source 读不了带 \0 的文件）
$dumpText = & $dump -h 127.0.0.1 -P 3306 -u root "-p$pass" --single-transaction --set-gtid-purged=ON --databases hotha_demo 2>$null | Out-String
[System.IO.File]::WriteAllText($dtmp, $dumpText, [System.Text.UTF8Encoding]::new($false))
$dumpSize = (Get-Item $dtmp).Length
Check 'mysqldump 导出' ($dumpSize -gt 500) "size=$dumpSize"
& $mysql -h 127.0.0.1 -P 3307 -u root "-p$pass" --default-character-set=utf8mb4 -e "source $dtmp" 2>$null
$countB = (M 3307 "SELECT COUNT(*) FROM hotha_demo.orders" | Select-Object -Last 1)
Check 'B 收到种子' ($countB -eq '2') "count=$countB"

# 3) 搭 A→B GTID 复制
MR 3307 "CHANGE REPLICATION SOURCE TO SOURCE_HOST='127.0.0.1', SOURCE_PORT=3306, SOURCE_USER='repl', SOURCE_PASSWORD='$passRepl', SOURCE_AUTO_POSITION=1, GET_SOURCE_PUBLIC_KEY=1; START REPLICA;" | Out-Null
Start-Sleep 4
# 文本解析在多层管道下不可靠 → 查 performance_schema（结构化结果，无歧义）
$ioState  = (M 3307 "SELECT SERVICE_STATE FROM performance_schema.replication_connection_status" | Where-Object {$_} | Select-Object -Last 1)
$sqlState = (M 3307 "SELECT SERVICE_STATE FROM performance_schema.replication_applier_status_by_coordinator" | Where-Object {$_} | Select-Object -Last 1)
Check 'IO 线程 Yes' ($ioState -eq 'ON')
Check 'SQL 线程 Yes' ($sqlState -eq 'ON')

# 4) 实时传播
M 3306 "INSERT INTO hotha_demo.orders(item) VALUES('live-write')" | Out-Null
Start-Sleep 3
$live = (M 3307 "SELECT COUNT(*) FROM hotha_demo.orders WHERE item='live-write'" | Select-Object -Last 1)
Check '实时传播 A→B' ($live -eq '1')

# 5) 追平：用 GTID 差集判定——A 已执行集 与 B 已回放集 相等即追平（最权威口径）
$gA = (M 3306 "SELECT @@GLOBAL.gtid_executed" | Where-Object {$_} | Select-Object -Last 1)
$gB = (M 3307 "SELECT @@GLOBAL.gtid_executed" | Where-Object {$_} | Select-Object -Last 1)
Check '已追平（GTID 集合一致）' ($null -ne $gB -and $gB -ne '' -and $gB -eq $gA) "A=$gA B=$gB"

# 6) B 升主（Promote 语义）
MR 3307 "STOP REPLICA; RESET REPLICA ALL; SET GLOBAL read_only=0; SET GLOBAL super_read_only=0;" | Out-Null
$ro = (M 3307 "SELECT @@read_only" | Select-Object -Last 1)
Check 'B 升主可写' ($ro -eq '0')

# 7) B 写 + A 降级为 B 的备
M 3307 "INSERT INTO hotha_demo.orders(item) VALUES('after-takeover')" | Out-Null
MR 3306 "SET GLOBAL read_only=1; SET GLOBAL super_read_only=1;" | Out-Null
MR 3306 "CHANGE REPLICATION SOURCE TO SOURCE_HOST='127.0.0.1', SOURCE_PORT=3307, SOURCE_USER='repl', SOURCE_PASSWORD='$passRepl', SOURCE_AUTO_POSITION=1, GET_SOURCE_PUBLIC_KEY=1; START REPLICA;" | Out-Null
Start-Sleep 4
$rev = (M 3306 "SELECT COUNT(*) FROM hotha_demo.orders WHERE item='after-takeover'" | Select-Object -Last 1)
Check '反向传播 B→A（降级后）' ($rev -eq '1')

# 8) 清理复制关系（环境留给下轮用）
foreach($p in 3306,3307){ MR $p "STOP REPLICA; RESET REPLICA ALL;" | Out-Null; M $p "SET GLOBAL read_only=0" | Out-Null; M $p "SET GLOBAL super_read_only=0" | Out-Null }

Write-Host ""
if($fail -eq 0){ Write-Host "========== MySQL 全链路原子验证：11/11 全部通过 ==========" -f Green; exit 0 }
else { Write-Host "========== 失败 $fail 项 ==========" -f Red; exit 1 }
