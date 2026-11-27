# HotHA 业务影响实测：同步开 vs 关的 DB 吞吐、文件 IO、限速有效性
# 方法对齐报告：同负载各 3 轮取均值；pgbench（PG 物理复制=全库负载都走复制）、
# mysqlslap（create-schema=hotha_demo，负载落在被复制库）、文件负载（2000×4KB 写+全量读）。
# 结果以 RESULT|key|value 行输出（尾部汇总），供回填验证记录。
# 前置：dist\agent 已发布；本机便携版 PG/MySQL（E:\hotstandby-dbtest）已解压。
# 用法：powershell -ExecutionPolicy Bypass -File build\e2e\bench-impact.ps1 [-Force]（-Force：本机装有真实 HotHA 产品/配置时仍然运行，默认拒跑）
param([switch]$Force)
$ErrorActionPreference = 'Continue'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')   # 宿主机保护：本机装有真实 HotHA 产品/配置时默认拒跑（-Force 才继续）
Assert-HotHaE2EHost -Force:$Force
$binDirAgent = Join-Path $root 'dist\agent'
$dbRoot = 'E:\hotstandby-dbtest'
$pass = 'hotha-test-2026'; $passRepl = 'hotha-repl-2026'
$pgBin = Join-Path $dbRoot 'pgsql\bin'; $myBin = Join-Path $dbRoot 'mysql-8.0.46-winx64\bin'
$results = [ordered]@{}
function WStep($m) { Write-Host "`n=== $m ===" -f Cyan }
function Fail($m) { Write-Host "[BENCH-FAIL] $m" -f Red }

function StartPair([string]$cfgJsonA, [string]$cfgJsonB, [string]$dirA, [string]$dirB) {
    [System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", $cfgJsonA, (New-Object System.Text.UTF8Encoding($false)))
    [System.IO.File]::WriteAllText("$dirB\HotHA\cluster.json", $cfgJsonB, (New-Object System.Text.UTF8Encoding($false)))
    $env:HOTHA_TOKEN = 'bench-token'
    $env:HOTHA_CONFIG_DIR = "$dirA\HotHA"
    $a = Start-Process -FilePath "$binDirAgent\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
    Start-Sleep 2
    $env:HOTHA_CONFIG_DIR = "$dirB\HotHA"
    $b = Start-Process -FilePath "$binDirAgent\Ha.Agent.exe" -WorkingDirectory $dirB -PassThru -WindowStyle Hidden
    , @($a, $b)
}
function StopPair($pair) { foreach ($p in $pair) { if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } } }
function Clear-PortAgents($ports) {
    # 残留 Agent 防护（同 e2e-db-pg run5 教训）：占端口的旧进程会让新一轮 Agent 启动即 FATAL
    foreach ($p in $ports) {
        Get-NetTCPConnection -LocalPort $p -State Listen -ErrorAction SilentlyContinue | ForEach-Object {
            $lp = Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue
            if ($lp -and $lp.ProcessName -eq 'Ha.Agent') { Stop-Process -Id $lp.Id -Force -ErrorAction SilentlyContinue }
        }
    }
}

# ============ Part 1：PostgreSQL（pgbench，物理复制=全部负载进流复制）============
WStep 'Part1 PostgreSQL 吞吐：同步关（单实例）vs 同步开（standby 流复制）'
$env:PGPASSWORD = $pass
$pgA = Join-Path $dbRoot 'pg-a'; $pgB = Join-Path $dbRoot 'pg-b'
$e2e = Join-Path $env:TEMP ("hotha-bench-pg-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
$dirA = Join-Path $e2e 'A'; $dirB = Join-Path $e2e 'B'
New-Item -ItemType Directory -Force -Path "$dirA\HotHA", "$dirB\HotHA" | Out-Null
Clear-PortAgents 27600, 27601, 27610, 27611
foreach ($d in $pgA, $pgB) { & (Join-Path $pgBin 'pg_ctl.exe') -D $d -m fast stop 2>$null | Out-Null }
Remove-Item -Recurse -Force $pgA, $pgB -ErrorAction SilentlyContinue
# 删除失败（postgres 仍占用）必须显式失败：静默跳过会让该侧带着旧 standby 状态跑本轮（e2e-db-pg 教训）
if ((Test-Path $pgA) -or (Test-Path $pgB)) { Fail 'pg-a/pg-b 数据目录删除失败（postgres.exe 占用？），手工处理后重跑'; exit 1 }
Get-ChildItem "$dbRoot\pg-*.hotha-bak-*" -Directory -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
Remove-HotHaSeedDirs "$dirA\HotHA", "$dirB\HotHA"   # 只清本次运行配置目录下的种子；%ProgramData%\HotHA 的真实种子不碰
Remove-Item -Recurse -Force (Join-Path $env:TEMP 'hotha-pg-seed') -ErrorAction SilentlyContinue
& "$root\build\dbtest\dbtest-native.ps1" -Engine pg 2>$null | Out-Null
$env:PGCLIENTENCODING = 'GBK'
function Pg([int]$port, [string]$sql) { & (Join-Path $pgBin 'psql.exe') -h 127.0.0.1 -p $port -U postgres -d postgres -t -A -c $sql 2>$null }

# 基线数据集：pgbench -i -s 1（种子约 50MB；-s 5 实测种子 209MB，推送吞吐 ~0.4MB/s 会把基准时长拖到不可用）
& (Join-Path $pgBin 'pgbench.exe') -h 127.0.0.1 -p 5432 -U postgres -i -s 1 -q postgres 2>$null | Out-Null
if ($LASTEXITCODE -ne 0) { Fail 'pgbench 初始化失败'; exit 1 }

$off = @()
1..3 | ForEach-Object {
    $out = (& (Join-Path $pgBin 'pgbench.exe') -h 127.0.0.1 -p 5432 -U postgres -c 8 -j 4 -T 10 postgres 2>$null) | Out-String
    if ($out -match 'tps = ([\d.]+)') { $off += [double]$Matches[1] }
}
$offAvg = [math]::Round(($off | Measure-Object -Average).Average, 1)
Write-Host "同步关 TPS 各轮: $($off -join ', ') 均值: $offAvg"
$results['pg_tps_off'] = $offAvg

# 起双 Agent（PG 任务），等 B standby 且 wal receiver 进入 streaming
$mkPg = {
    param($name, $selfPort, $peerPort, $tp, $peerTp, $prefer, $port, $peerPortDb, $dataDir)
    @{
        version = 1; name = 'bench-pg'; preferPrimary = $prefer
        self = @{ name = $name; peerAddress = '127.0.0.1'; localAddress = '127.0.0.1' }
        peer = @{ name = if ($prefer) { 'PGB' } else { 'PGA' }; peerAddress = '127.0.0.1' }
        # 基准不做故障切换：阈值放宽到 300s 只为防大文件/种子推送饿死心跳发送循环触发假切换（run10 教训）
        heartbeat = @{ intervalMs = 500; deadThreshold = 600; port = $selfPort; peerPort = $peerPort; witnessAddress = $null; failOnHeartbeatOnly = $true }
        vip = @{ ip = '203.0.113.66'; prefixLength = 24; adapterName = $null; gratuitousArpCount = 3 }
        guardedServices = @()
        syncJobs = @(@{
            id = 'job-pg-1'; kind = 3; name = 'PG业务库'; enabled = $true
            settings = @{ host = '127.0.0.1'; port = "$port"; peerHost = '127.0.0.1'; peerPort = "$peerPortDb"; user = 'postgres'; password = $pass; binDir = $pgBin; slotName = 'hotha_slot'; dataDir = $dataDir }
            waitForCatchUpOnFailover = $true
        })
        transferPort = $tp; peerTransferPort = $peerTp
    } | ConvertTo-Json -Depth 6
}
$cfgA = & $mkPg 'PGA' 27600 27601 27610 27611 $true 5432 5433 $pgA
$cfgB = & $mkPg 'PGB' 27601 27600 27611 27610 $false 5433 5432 $pgB
$pair = StartPair $cfgA $cfgB $dirA $dirB
$deadline = (Get-Date).AddSeconds(300); $standby = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep 3
    if ((Pg 5433 'SELECT 1') -eq '1' -and (Pg 5433 'SELECT pg_is_in_recovery()') -eq 't' -and (Pg 5433 'SELECT status FROM pg_stat_wal_receiver') -eq 'streaming') { $standby = $true; break }
}
if (-not $standby) { Fail 'PG standby 未进入 streaming，无法测同步开'; StopPair $pair; exit 1 }
Write-Host 'B 已 standby + streaming'

$on = @()
1..3 | ForEach-Object {
    $out = (& (Join-Path $pgBin 'pgbench.exe') -h 127.0.0.1 -p 5432 -U postgres -c 8 -j 4 -T 10 postgres 2>$null) | Out-String
    if ($out -match 'tps = ([\d.]+)') { $on += [double]$Matches[1] }
}
$onAvg = [math]::Round(($on | Measure-Object -Average).Average, 1)
Write-Host "同步开 TPS 各轮: $($on -join ', ') 均值: $onAvg"
$results['pg_tps_on'] = $onAvg
StopPair $pair
# 收尾：B 侧停止并恢复 A 单实例形态（供后续轮次/其他脚本复用）
foreach ($d in $pgA, $pgB) { & (Join-Path $pgBin 'pg_ctl.exe') -D $d -m fast stop 2>$null | Out-Null }
Remove-Item -Recurse -Force $e2e -ErrorAction SilentlyContinue

# ============ Part 2：MySQL 8.0（mysqlslap，负载落在被复制库 hotha_demo）============
WStep 'Part2 MySQL 吞吐：同步关（无备库）vs 同步开（GTID 复制）'
Clear-PortAgents 27620, 27621, 27630, 27631
& "$root\build\dbtest\dbtest-native.ps1" -Engine mysql8 2>$null | Out-Null
$mysql = Join-Path $myBin 'mysql.exe'
function My([int]$port, [string]$sql) { & $mysql -h 127.0.0.1 -P $port -u root "-p$pass" --connect-timeout=5 -e $sql 2>$null }
# 重置复制状态与数据（幂等）：GTID 清零防跨轮 1062；备侧断开复制=「同步关」。
# 解除上一轮备角色 Agent 留下的 super-read-only 残留（强杀不清；产品侧已改为启动自愈，脚本仍幂等清理）
My 3307 'SET GLOBAL super_read_only=0; SET GLOBAL read_only=0; STOP REPLICA; RESET REPLICA ALL;' | Out-Null
My 3306 'RESET MASTER;' | Out-Null
My 3307 'RESET MASTER;' | Out-Null
# mysqlslap 对不存在的 --create-schema 会自建库且跑完即删（实测：随后 Agent mysqldump 报 1049）
# 显式建库建表：种子导出有库、mysqlslap 负载落在被复制库
My 3306 'CREATE DATABASE IF NOT EXISTS hotha_demo; CREATE TABLE IF NOT EXISTS hotha_demo.orders(id INT AUTO_INCREMENT PRIMARY KEY, item VARCHAR(255), ts TIMESTAMP DEFAULT CURRENT_TIMESTAMP);' | Out-Null

$off2 = @()
1..3 | ForEach-Object {
    $out = (& (Join-Path $myBin 'mysqlslap.exe') -h 127.0.0.1 -P 3306 -u root "-p$pass" --concurrency=8 --auto-generate-sql --auto-generate-sql-write-number=1000 --number-of-queries=10000 --create-schema=hotha_demo 2>$null) | Out-String
    if ($out -match 'average number of seconds to run all queries: ([\d.]+)') { $off2 += [double]$Matches[1] }
}
$off2Avg = [math]::Round(($off2 | Measure-Object -Average).Average, 2)
Write-Host "同步关 平均耗时(s) 各轮: $($off2 -join ', ') 均值: $off2Avg"
$results['mysql_sec_off'] = $off2Avg
# 基线后必须重建库：mysqlslap 跑完会 DROP create-schema 库（实测 before=1/after=0），且库已存在时
# --no-drop 反而报 Cannot create schema 退出（8.0.46 实测），故负载轮一律让 mysqlslap 自建自删、两侧同口径，
# 基线结束后显式重建供 Agent 种子导出
My 3306 'CREATE DATABASE IF NOT EXISTS hotha_demo; CREATE TABLE IF NOT EXISTS hotha_demo.orders(id INT AUTO_INCREMENT PRIMARY KEY, item VARCHAR(255), ts TIMESTAMP DEFAULT CURRENT_TIMESTAMP);' | Out-Null

# 起双 Agent（MySQL 任务），等备库复制线程 IO+SQL 双 Yes
$e2e2 = Join-Path $env:TEMP ("hotha-bench-my-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
$dirA2 = Join-Path $e2e2 'A'; $dirB2 = Join-Path $e2e2 'B'
New-Item -ItemType Directory -Force -Path "$dirA2\HotHA", "$dirB2\HotHA" | Out-Null
Remove-HotHaSeedDirs "$dirA2\HotHA", "$dirB2\HotHA"   # 同上：只清本次运行配置目录下的种子
$mkMy = {
    param($name, $selfPort, $peerPort, $tp, $peerTp, $prefer, $port, $peerPortDb, $sid, $peerSid)
    @{
        version = 1; name = 'bench-my'; preferPrimary = $prefer
        self = @{ name = $name; peerAddress = '127.0.0.1'; localAddress = '127.0.0.1' }
        peer = @{ name = if ($prefer) { 'DB-B' } else { 'DB-A' }; peerAddress = '127.0.0.1' }
        # 基准不做故障切换：阈值放宽到 300s 只为防大文件/种子推送饿死心跳发送循环触发假切换（run10 教训）
        heartbeat = @{ intervalMs = 500; deadThreshold = 600; port = $selfPort; peerPort = $peerPort; witnessAddress = $null; failOnHeartbeatOnly = $true }
        vip = @{ ip = '203.0.113.77'; prefixLength = 24; adapterName = $null; gratuitousArpCount = 3 }
        guardedServices = @()
        syncJobs = @(@{
            id = 'job-mysql-1'; kind = 0; name = 'MySQL业务库'; enabled = $true
            settings = @{ Host = '127.0.0.1'; Port = "$port"; PeerHost = '127.0.0.1'; PeerPort = "$peerPortDb"; User = 'repl'; Password = $passRepl; AdminUser = 'root'; RootPassword = $pass; BinDir = $myBin; Databases = 'hotha_demo'; ServerId = "$sid"; PeerServerId = "$peerSid" }
            waitForCatchUpOnFailover = $true
        })
        transferPort = $tp; peerTransferPort = $peerTp
    } | ConvertTo-Json -Depth 6
}
$cfgA2 = & $mkMy 'DB-A' 27620 27621 27630 27631 $true 3306 3307 101 102
$cfgB2 = & $mkMy 'DB-B' 27621 27620 27631 27630 $false 3307 3306 102 101
$pair2 = StartPair $cfgA2 $cfgB2 $dirA2 $dirB2
$deadline = (Get-Date).AddSeconds(120); $repl = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep 3
    $st = My 3307 'SHOW REPLICA STATUS\G' | Out-String
    # 列名双兼容：8.0.22+ 输出 Replica_IO_Running，5.7 及更早为 Slave_IO_Running（bench run8 实测踩坑）
    if (($st -match 'Replica_IO_Running: Yes' -or $st -match 'Slave_IO_Running: Yes') -and
        ($st -match 'Replica_SQL_Running: Yes' -or $st -match 'Slave_SQL_Running: Yes')) { $repl = $true; break }
}
if (-not $repl) { Fail 'MySQL 备库复制线程未双 Yes'; StopPair $pair2; exit 1 }
Write-Host 'B 复制线程 IO+SQL 双 Yes'

$on2 = @()
1..3 | ForEach-Object {
    $out = (& (Join-Path $myBin 'mysqlslap.exe') -h 127.0.0.1 -P 3306 -u root "-p$pass" --concurrency=8 --auto-generate-sql --auto-generate-sql-write-number=1000 --number-of-queries=10000 --create-schema=hotha_demo 2>$null) | Out-String
    if ($out -match 'average number of seconds to run all queries: ([\d.]+)') { $on2 += [double]$Matches[1] }
}
$on2Avg = [math]::Round(($on2 | Measure-Object -Average).Average, 2)
Write-Host "同步开 平均耗时(s) 各轮: $($on2 -join ', ') 均值: $on2Avg"
$results['mysql_sec_on'] = $on2Avg
StopPair $pair2
My 3307 'STOP REPLICA; RESET REPLICA ALL;' | Out-Null
Remove-Item -Recurse -Force $e2e2 -ErrorAction SilentlyContinue

# ============ Part 3：文件 IO（2000×4KB 写+全量读，同步开 vs 关）============
WStep 'Part3 文件负载响应：同步开 vs 同步关'
function FileWorkload($dir) {
    $buf = New-Object byte[] 4096
    (New-Object Random(42)).NextBytes($buf)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    for ($i = 0; $i -lt 2000; $i++) { [System.IO.File]::WriteAllBytes((Join-Path $dir "f$i.dat"), $buf) }
    $writeMs = $sw.ElapsedMilliseconds
    $sw.Restart()
    $total = 0L
    foreach ($f in [System.IO.Directory]::EnumerateFiles($dir)) { $total += ([System.IO.File]::ReadAllBytes($f)).Length }
    $readMs = $sw.ElapsedMilliseconds
    , @($writeMs, $readMs)
}
$e2e3 = Join-Path $env:TEMP ("hotha-bench-files-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
Clear-PortAgents 27640, 27641, 27650, 27651
$dirA3 = Join-Path $e2e3 'A'; $dirB3 = Join-Path $e2e3 'B'
$dataA3 = Join-Path $e2e3 'dataA'; $dataB3 = Join-Path $e2e3 'dataB'
New-Item -ItemType Directory -Force -Path "$dirA3\HotHA", "$dirB3\HotHA", $dataA3, $dataB3 | Out-Null
$mkFiles = {
    param($name, $selfPort, $peerPort, $tp, $peerTp, $prefer, $src, $dst, $rate)
    @{
        version = 1; name = 'bench-files'; preferPrimary = $prefer
        self = @{ name = $name; peerAddress = '127.0.0.1'; localAddress = '127.0.0.1' }
        peer = @{ name = if ($prefer) { 'FS-B' } else { 'FS-A' }; peerAddress = '127.0.0.1' }
        # 基准不做故障切换：阈值放宽到 300s 只为防大文件/种子推送饿死心跳发送循环触发假切换（run10 教训）
        heartbeat = @{ intervalMs = 500; deadThreshold = 600; port = $selfPort; peerPort = $peerPort; witnessAddress = $null; failOnHeartbeatOnly = $true }
        vip = @{ ip = '203.0.113.88'; prefixLength = 24; adapterName = $null; gratuitousArpCount = 3 }
        guardedServices = @()
        syncJobs = @(@{ id = 'job-files-1'; kind = 2; name = '附件目录'; enabled = $true; settings = @{ sourceDir = $src; targetDir = $dst; exclude = ''; rateLimitMbps = "$rate" }; waitForCatchUpOnFailover = $false })
        transferPort = $tp; peerTransferPort = $peerTp
    } | ConvertTo-Json -Depth 6
}
# 同步开：Agent 在跑（watcher+推送叠加在负载上），3 轮
$cfgA3 = & $mkFiles 'FS-A' 27640 27641 27650 27651 $true $dataA3 $dataB3 0
$cfgB3 = & $mkFiles 'FS-B' 27641 27640 27651 27650 $false $dataB3 $dataA3 0
$pair3 = StartPair $cfgA3 $cfgB3 $dirA3 $dirB3
Start-Sleep 10   # 等任务构建与 watcher 就位
$won = @(); $ron = @()
1..3 | ForEach-Object {
    Remove-Item (Join-Path $dataA3 '*.dat') -Force -ErrorAction SilentlyContinue
    Start-Sleep 3  # 等删除波传播，避免上一轮文件干扰本轮读计时
    $r = FileWorkload $dataA3
    $won += $r[0]; $ron += $r[1]
}
StopPair $pair3
Start-Sleep 2
# 同步关：Agent 已停，同样 3 轮（目录里只有本轮文件）
$woff = @(); $roff = @()
1..3 | ForEach-Object {
    Remove-Item (Join-Path $dataA3 '*.dat') -Force -ErrorAction SilentlyContinue
    Start-Sleep 1
    $r = FileWorkload $dataA3
    $woff += $r[0]; $roff += $r[1]
}
$wonAvg = [math]::Round(($won | Measure-Object -Average).Average, 0); $ronAvg = [math]::Round(($ron | Measure-Object -Average).Average, 0)
$woffAvg = [math]::Round(($woff | Measure-Object -Average).Average, 0); $roffAvg = [math]::Round(($roff | Measure-Object -Average).Average, 0)
Write-Host "同步开 写2000×4KB: ${wonAvg}ms 读全量: ${ronAvg}ms | 同步关 写: ${woffAvg}ms 读: ${roffAvg}ms"
$results['file_write_ms_on'] = $wonAvg; $results['file_read_ms_on'] = $ronAvg
$results['file_write_ms_off'] = $woffAvg; $results['file_read_ms_off'] = $roffAvg

# ============ Part 4：限速有效性（100MB 初始全量，10Mbps vs 不限速）============
WStep 'Part4 限速有效性：100MB 初始传播，限速 10Mbps vs 不限速'
$big = Join-Path $dataA3 'big.bin'
$chunk = New-Object byte[] (1MB); (New-Object Random(7)).NextBytes($chunk)
$fs = [System.IO.File]::Create($big)
try { 1..100 | ForEach-Object { $fs.Write($chunk, 0, $chunk.Length) } } finally { $fs.Close() }

function RateRound($rate) {
    # 每轮全新 config dir：InitialSyncDone 状态文件残留会让第二轮跳过全量推送，限速就测不到了
    $cfgRoot = Join-Path $env:TEMP ("hotha-bench-rate-$rate-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
    $rcfgA = Join-Path $cfgRoot 'A'; $rcfgB = Join-Path $cfgRoot 'B'
    New-Item -ItemType Directory -Force -Path "$rcfgA\HotHA", "$rcfgB\HotHA" | Out-Null
    Clear-PortAgents 27640, 27641, 27650, 27651
    $cfgA4 = & $mkFiles 'FS-A' 27640 27641 27650 27651 $true $dataA3 $dataB3 $rate
    $cfgB4 = & $mkFiles 'FS-B' 27641 27640 27651 27650 $false $dataB3 $dataA3 $rate
    $pair4 = StartPair $cfgA4 $cfgB4 $rcfgA $rcfgB
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    # 100MB@10Mbps 理论下限 80s，加握手与目录内其他文件（~8MB）的余量
    $deadline = (Get-Date).AddSeconds(150); $done = $false
    while ((Get-Date) -lt $deadline) {
        Start-Sleep 1
        $t = Join-Path $dataB3 'big.bin'
        if ((Test-Path $t) -and (Get-Item $t).Length -eq 100MB) { $done = $true; break }
    }
    $sec = [math]::Round($sw.Elapsed.TotalSeconds, 1)
    StopPair $pair4
    Remove-Item (Join-Path $dataB3 'big.bin') -Force -ErrorAction SilentlyContinue
    Remove-Item -Recurse -Force $cfgRoot -ErrorAction SilentlyContinue
    Start-Sleep 2
    , @($done, $sec)
}
# 不限速（0）
$r0 = RateRound 0
$r10 = RateRound 10
Write-Host ("不限速: 完成={0} {1}s | 限速10Mbps: 完成={2} {3}s（理论下限 80s）" -f $r0[0], $r0[1], $r10[0], $r10[1])
$results['rate_unlimited_s'] = $r0[1]; $results['rate_limited_s'] = $r10[1]
$results['rate_limited_ok'] = if ($r10[0] -and $r10[1] -ge 70) { 'yes' } else { 'no' }

Remove-Item -Recurse -Force $e2e3 -ErrorAction SilentlyContinue

# ============ 汇总 ============
WStep '汇总（RESULT 行供报告回填）'
foreach ($k in $results.Keys) { Write-Host "RESULT|$k|$($results[$k])" }
