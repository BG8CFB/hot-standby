# HotHA E2E：MySQL Provider 全链路真测（真实 Ha.Agent 双进程 + 本机双 MySQL 实例）
# 覆盖：引擎协商 → Provider 初始种子（mysqldump→Transfer→导入→GTID 复制）→ 实时写入传播 →
#       杀主机 → 备机接管（Provider Promote：STOP REPLICA + read_only=0）→ 接管后可写
# 前置：powershell -File build\dbtest\dbtest-native.ps1 -Engine mysql8（或 mysql57）；build\publish-all.cmd 已发布
# 用法：powershell -File build\e2e\e2e-db-mysql.ps1 [-BasePort 3306] [-BinDir …] [-Force]（-Force：本机装有真实 HotHA 产品/配置时仍然运行，默认拒跑）
param([int]$BasePort = 3306, [string]$BinDir = 'E:\hotstandby-dbtest\mysql-8.0.46-winx64\bin',
      [string]$ReplSrcHostA = 'hotha-mysql8-a', [string]$ReplSrcHostB = 'hotha-mysql8-b', [switch]$Force)
# ReplSrcHost*：复制源地址（备库容器视角）。CHANGE ... SOURCE_HOST 在备库容器内执行，
# 127.0.0.1 在容器内指向自身（IO 线程连到自己 → server_id 相同被拒），必须用 docker 网络名。
$ErrorActionPreference = 'Continue'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')   # 宿主机保护：本机装有真实 HotHA 产品/配置时默认拒跑（-Force 才继续）
Assert-HotHaE2EHost -Force:$Force
$binDirAgent = Join-Path $root 'dist\agent'
$mysql = Join-Path $BinDir 'mysql.exe'
if (-not (Test-Path $mysql)) { throw "mysql.exe 不存在：$mysql（先跑 dbtest-native.ps1）" }
$pass = 'hotha-test-2026'; $passRepl = 'hotha-repl-2026'
$fail = 0
function Check($n, $ok, $d = '') { if ($ok) { Write-Host "[PASS] $n" -f Green } else { Write-Host "[FAIL] $n $d" -f Red; $script:fail++ } }
function WStep($m) { Write-Host "`n=== $m ===" -f Cyan }
function Sql([int]$port, [string]$sql) { & $mysql -h 127.0.0.1 -P $port -u root "-p$pass" --connect-timeout=5 -N -s -e $sql 2>$null }

$e2e = Join-Path $env:TEMP ("hotha-dbmysql-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
$dirA = Join-Path $e2e 'A'; $dirB = Join-Path $e2e 'B'
New-Item -ItemType Directory -Force -Path "$dirA\HotHA", "$dirB\HotHA" | Out-Null

# 双实例状态复位（幂等重跑）
foreach ($p in $BasePort, ($BasePort + 1)) {
    Sql $p "STOP REPLICA; RESET REPLICA ALL;" 2>$null
    Sql $p "STOP SLAVE; RESET SLAVE ALL;" 2>$null
    # GTID 历史归零：跨次运行的旧事务集合会让 AUTO_POSITION 重放撞唯一键（1062）；8.4+ 与旧版语句都尽力发
    Sql $p "RESET BINARY LOGS AND GTIDS;" 2>$null
    Sql $p "RESET MASTER;" 2>$null
    Sql $p "SET GLOBAL read_only=0; SET GLOBAL super_read_only=0;"
    Sql $p "DELETE FROM hotha_demo.orders" 2>$null
}

$hbA = 27400; $hbB = 27401; $tpA = 27410; $tpB = 27411
$mk = {
    param($name, $selfPort, $peerPort, $tp, $peerTp, $prefer, $port, $peerPortDb, $sid, $peerSid, $replSrcHost)
    @{
        version = 1; name = 'dbmysql-e2e'; preferPrimary = $prefer
        self = @{ name = $name; peerAddress = '127.0.0.1'; localAddress = '127.0.0.1' }
        peer = @{ name = if ($prefer) { 'DB-B' } else { 'DB-A' }; peerAddress = '127.0.0.1' }
        heartbeat = @{ intervalMs = 500; deadThreshold = 4; port = $selfPort; peerPort = $peerPort; witnessAddress = $null; failOnHeartbeatOnly = $true }
        vip = @{ ip = '203.0.113.77'; prefixLength = 24; adapterName = $null; gratuitousArpCount = 3 }
        guardedServices = @()
        syncJobs = @(@{
            id = 'job-mysql-1'; kind = 0; name = 'MySQL业务库'; enabled = $true
            settings = @{
                Host = '127.0.0.1'; Port = "$port"; PeerHost = '127.0.0.1'; PeerPort = "$peerPortDb"
                User = 'repl'; Password = $passRepl; AdminUser = 'root'; RootPassword = $pass
                BinDir = $BinDir; Databases = 'hotha_demo'; ServerId = "$sid"; PeerServerId = "$peerSid"
                ReplicationSourceHost = $replSrcHost; ReplicationSourcePort = '3306'
            }
            waitForCatchUpOnFailover = $true
        })
        transferPort = $tp; peerTransferPort = $peerTp
    } | ConvertTo-Json -Depth 6
}
$cfgA = & $mk 'DB-A' $hbA $hbB $tpA $tpB $true $BasePort ($BasePort + 1) 101 102 $ReplSrcHostB
$cfgB = & $mk 'DB-B' $hbB $hbA $tpB $tpA $false ($BasePort + 1) $BasePort 102 101 $ReplSrcHostA
[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", $cfgA, (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$dirB\HotHA\cluster.json", $cfgB, (New-Object System.Text.UTF8Encoding($false)))

$today = Get-Date -Format 'yyyyMMdd'
function ReadLog($which) { $f = Join-Path $e2e "$which\HotHA\logs\hotha-$today.log"; if (Test-Path $f) { Get-Content $f -Encoding UTF8 } else { @() } }

$env:HOTHA_TOKEN = 'e2e-dbmysql-token'
WStep '启动 A（主）'
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"
$procA = Start-Process -FilePath "$binDirAgent\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 3
WStep '启动 B（备）'
$env:HOTHA_CONFIG_DIR = "$dirB\HotHA"
$procB = Start-Process -FilePath "$binDirAgent\Ha.Agent.exe" -WorkingDirectory $dirB -PassThru -WindowStyle Hidden

WStep '种子：A 侧预置数据，等待 Provider 完成初始全量同步（mysqldump→Transfer→B 导入→GTID 复制，上限 90s）'
Sql $BasePort "INSERT INTO hotha_demo.orders(item) VALUES('种子-e2e-A');"
$deadline = (Get-Date).AddSeconds(90); $seeded = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep 2
    if ($procA.HasExited -or $procB.HasExited) { break }
    $n = Sql ($BasePort + 1) "SELECT COUNT(*) FROM hotha_demo.orders WHERE item='种子-e2e-A'"
    if ($n -ge '1') { $seeded = $true; break }
}
Check '初始全量种子完成（B 收到 A 的预置数据）' $seeded
if (-not $seeded) {
    Write-Host 'A 日志尾部：' -f Yellow; ReadLog 'A' | Select-Object -Last 15 | ForEach-Object { Write-Host "  $_" }
    Write-Host 'B 日志尾部：' -f Yellow; ReadLog 'B' | Select-Object -Last 15 | ForEach-Object { Write-Host "  $_" }
}

WStep '实时写入传播（复制链路活着）'
Sql $BasePort "INSERT INTO hotha_demo.orders(item) VALUES('实时-复制写入');"
# 预算 45s：种子 PASS 只代表 B 已导入数据（导入先于挂载复制），其后 attach 握手窗最长 15s，
# 再加复制追平；20s 会误伤正常的启动串行时序（实测）
$deadline = (Get-Date).AddSeconds(45); $prop = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep 2
    $n = Sql ($BasePort + 1) "SELECT COUNT(*) FROM hotha_demo.orders WHERE item='实时-复制写入'"
    if ($n -eq '1') { $prop = $true; break }
}
Check 'A 实时写入传播到 B（GTID 复制运行中）' $prop

WStep '杀 A（模拟主机宕机）'
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue

WStep '等待 B 接管（引擎故障切换 → Provider Promote：STOP REPLICA + read_only=0，上限 30s）'
$deadline = (Get-Date).AddSeconds(30); $took = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep 1
    if (@(ReadLog 'B' | Where-Object { $_ -match '故障切换完成' }).Count -gt 0) { $took = $true; break }
}
Check 'B 接管（引擎故障切换完成）' $took

WStep '接管后 B 侧可写（Promote 语义）+ 写入新数据'
Start-Sleep 3
$ro = Sql ($BasePort + 1) 'SELECT @@read_only'
Check 'B 实例 read_only=0' ($ro -eq '0') "read_only=$ro"
$writeOk = $true
Sql ($BasePort + 1) "INSERT INTO hotha_demo.orders(item) VALUES('接管后-B写入');"
$cnt = Sql ($BasePort + 1) "SELECT COUNT(*) FROM hotha_demo.orders WHERE item='接管后-B写入'"
Check 'B 接管后写入成功（新主可服务业务）' ($cnt -eq '1')

if ($procB -and -not $procB.HasExited) { Stop-Process -Id $procB.Id -Force -ErrorAction SilentlyContinue }
# 失败时留取双端引擎日志到 .ai_temp（排障；全绿时不留）
if ($fail -gt 0) {
    $keep = Join-Path $root '.ai_temp\e2e-dbmysql-logs'
    New-Item -ItemType Directory -Force -Path $keep | Out-Null
    Copy-Item "$e2e\A\HotHA\logs" "$keep\A" -Recurse -Force -ErrorAction SilentlyContinue
    Copy-Item "$e2e\B\HotHA\logs" "$keep\B" -Recurse -Force -ErrorAction SilentlyContinue
}
Remove-Item -Recurse -Force $e2e -ErrorAction SilentlyContinue

Write-Host ''
if ($fail -eq 0) { Write-Host '========== E2E MySQL Provider 全链路：全部通过 ==========' -f Green; exit 0 }
else { Write-Host "========== 失败 $fail 项 ==========" -f Red; exit 1 }
