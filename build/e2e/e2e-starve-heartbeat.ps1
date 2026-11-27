# 定向复现审计遗留缺陷场景（bench run10/11）：大库初始种子推送期间心跳是否断流触发假切换。
# 与 bench-impact.ps1 的差别：判死阈值用紧凑值（intervalMs=500, deadThreshold=10 → 5s 判死，
# failOnHeartbeatOnly=true 最恶劣配置）——修复前该场景心跳断流 >60s，5s 阈值必然假切换；
# 修复后（心跳发送/接收专属线程）必须全程无假死亡、无假切换，B 干净进入 streaming。
# 断言（含非空泛防护：两侧日志必须非空，否则断言无效直接失败）：
#   0) A/B 两侧引擎日志均非空（断言有效性前提）
#   1) B 侧日志全程无「判定不可用」（未发生心跳判死）
#   2) B 侧日志无「故障切换开始」（未发生假切换/接管尝试）
#   3) B 进入 standby + streaming（种子真实送达，数据链路建立）
#   4) A 全程 Primary（有「成为主节点」且无「成为备节点」）
#   5) 种子后写入传播到 B（数据一致性证据）
# 用法：powershell -ExecutionPolicy Bypass -File build\e2e\e2e-starve-heartbeat.ps1 [-Force]（-Force：本机装有真实 HotHA 产品/配置时仍然运行，默认拒跑）
param([switch]$Force)
$ErrorActionPreference = 'Continue'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')   # 宿主机保护：本机装有真实 HotHA 产品/配置时默认拒跑（-Force 才继续）
Assert-HotHaE2EHost -Force:$Force
$binDirAgent = Join-Path $root 'dist\agent'
$dbRoot = 'E:\hotstandby-dbtest'
$pass = 'hotha-test-2026'
$pgBin = Join-Path $dbRoot 'pgsql\bin'
$pgA = Join-Path $dbRoot 'pg-a'; $pgB = Join-Path $dbRoot 'pg-b'
$fail = 0
function WStep($m) { Write-Host "`n=== $m ===" -f Cyan }
function Pass($m) { Write-Host "[PASS] $m" -f Green }
function Bad($m) { Write-Host "[FAIL] $m" -f Red; $script:fail++ }

WStep '环境清理与双实例初始化（dbtest-native）'
$e2e = Join-Path $env:TEMP ("hotha-starve-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
$dirA = Join-Path $e2e 'A'; $dirB = Join-Path $e2e 'B'
New-Item -ItemType Directory -Force -Path "$dirA\HotHA", "$dirB\HotHA" | Out-Null
foreach ($p in 27600, 27601, 27610, 27611) {
    Get-NetTCPConnection -LocalPort $p -State Listen -ErrorAction SilentlyContinue | ForEach-Object {
        $lp = Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue
        if ($lp -and $lp.ProcessName -eq 'Ha.Agent') { Stop-Process -Id $lp.Id -Force -ErrorAction SilentlyContinue }
    }
}
foreach ($d in $pgA, $pgB) { & (Join-Path $pgBin 'pg_ctl.exe') -D $d -m fast stop 2>$null | Out-Null }
Remove-Item -Recurse -Force $pgA, $pgB -ErrorAction SilentlyContinue
if ((Test-Path $pgA) -or (Test-Path $pgB)) { Write-Host '[FATAL] pg 数据目录清理失败'; exit 1 }
Get-ChildItem "$dbRoot\pg-*.hotha-bak-*" -Directory -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
Remove-HotHaSeedDirs "$dirA\HotHA", "$dirB\HotHA"   # 只清本次运行配置目录下的种子；%ProgramData%\HotHA 的真实种子不碰
Remove-Item -Recurse -Force (Join-Path $env:TEMP 'hotha-pg-seed') -ErrorAction SilentlyContinue
& (Join-Path $root 'build\dbtest\dbtest-native.ps1') -Engine pg 2>$null | Out-Null
$env:PGPASSWORD = $pass; $env:PGCLIENTENCODING = 'GBK'
function Pg([int]$port, [string]$sql) { & (Join-Path $pgBin 'psql.exe') -h 127.0.0.1 -p $port -U postgres -d postgres -t -A -c $sql 2>$null }

WStep '构造 run11 同款数据集（pgbench -s 5 ≈ 209MB，实测曾饿死心跳 >60s）'
& (Join-Path $pgBin 'pgbench.exe') -h 127.0.0.1 -p 5432 -U postgres -i -s 5 -q postgres 2>$null | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Host '[FATAL] pgbench -i 失败'; exit 1 }
Write-Host ("数据集规模: " + (Pg 5432 "SELECT pg_size_pretty(pg_database_size('postgres'))"))

WStep '起双 Agent（紧凑判死：500ms×10=5s；failOnHeartbeatOnly=true）'
$mk = {
    param($name, $selfPort, $peerPort, $tp, $peerTp, $prefer, $port, $peerPortDb, $dataDir)
    @{
        version = 1; name = 'starve-pg'; preferPrimary = $prefer
        self = @{ name = $name; peerAddress = '127.0.0.1'; localAddress = '127.0.0.1' }
        peer = @{ name = if ($prefer) { 'PGB' } else { 'PGA' }; peerAddress = '127.0.0.1' }
        heartbeat = @{ intervalMs = 500; deadThreshold = 10; port = $selfPort; peerPort = $peerPort; witnessAddress = $null; failOnHeartbeatOnly = $true }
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
$cfgA = & $mk 'PGA' 27600 27601 27610 27611 $true 5432 5433 $pgA
$cfgB = & $mk 'PGB' 27601 27600 27611 27610 $false 5433 5432 $pgB
[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", $cfgA, (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$dirB\HotHA\cluster.json", $cfgB, (New-Object System.Text.UTF8Encoding($false)))
$env:HOTHA_TOKEN = 'bench-token'
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"
$a = Start-Process -FilePath "$binDirAgent\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 2
$env:HOTHA_CONFIG_DIR = "$dirB\HotHA"
$b = Start-Process -FilePath "$binDirAgent\Ha.Agent.exe" -WorkingDirectory $dirB -PassThru -WindowStyle Hidden
try {
    $t0 = Get-Date
    WStep '等待种子推送 + 流复制建立（上限 8 分钟）'
    $deadline = (Get-Date).AddSeconds(480); $standby = $false
    while ((Get-Date) -lt $deadline) {
        Start-Sleep 5
        if ((Pg 5433 'SELECT 1') -eq '1' -and (Pg 5433 'SELECT pg_is_in_recovery()') -eq 't' -and (Pg 5433 'SELECT status FROM pg_stat_wal_receiver') -eq 'streaming') { $standby = $true; break }
    }
    $elapsed = [int]((Get-Date) - $t0).TotalSeconds

    # 日志发现：递归找两侧 *.log（防路径假设错误导致空泛断言）
    $logsA = @(Get-ChildItem -Recurse -Filter *.log $dirA -ErrorAction SilentlyContinue)
    $logsB = @(Get-ChildItem -Recurse -Filter *.log $dirB -ErrorAction SilentlyContinue)
    Write-Host ("A 日志文件: " + (($logsA | ForEach-Object FullName) -join '; '))
    Write-Host ("B 日志文件: " + (($logsB | ForEach-Object FullName) -join '; '))
    $logA = if ($logsA.Count) { ($logsA | Get-Content -Encoding UTF8 | Out-String) } else { '' }
    $logB = if ($logsB.Count) { ($logsB | Get-Content -Encoding UTF8 | Out-String) } else { '' }

    if ($logA.Length -gt 0 -and $logB.Length -gt 0) { Pass "两侧引擎日志非空（A $($logA.Length) 字符 / B $($logB.Length) 字符）——后续日志断言有效" }
    else { Bad "引擎日志缺失（A=$($logA.Length) B=$($logB.Length) 字符）——其余日志断言将空泛，判定失败" }

    if ($standby) { Pass "B 进入 standby+streaming（种子链路建立，耗时 ${elapsed}s）" } else { Bad 'B 未进入 streaming（超时）' }
    if ($logB -match '判定不可用') { Bad 'B 侧发生心跳判死（种子推送期间心跳断流——饿死缺陷仍在）' } elseif ($logB.Length -gt 0) { Pass 'B 侧全程无心跳判死（种子推送期间心跳不断流）' }
    if ($logB -match '故障切换开始') { Bad 'B 侧发生故障切换（假切换）' } elseif ($logB.Length -gt 0) { Pass 'B 侧无任何故障切换（无假切换/接管尝试）' }
    if ($logB -match '接管被阻断') { Bad 'B 侧出现接管阻断（判死曾成立——与无判死断言矛盾，复查）' }
    $aPromote = ([regex]::Matches($logA, '成为主节点')).Count
    $aDemote = ([regex]::Matches($logA, '成为备节点')).Count
    if ($logA.Length -gt 0 -and $aPromote -ge 1 -and $aDemote -eq 0) { Pass "A 全程 Primary（成为主节点 ×$aPromote，无降级）" } else { Bad "A 角色断言失败（promote=$aPromote demote=$aDemote logLen=$($logA.Length)）" }

    WStep '种子后写入传播（数据一致性证据）'
    Pg 5432 "CREATE TABLE IF NOT EXISTS starve_probe(k int primary key, v text); INSERT INTO starve_probe VALUES (1,'after-seed');" | Out-Null
    $got = $null; $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep 3
        $got = Pg 5433 "SELECT v FROM starve_probe WHERE k=1;"
        if ($got -eq 'after-seed') { break }
    }
    if ($got -eq 'after-seed') { Pass '种子后写入已传播到 B' } else { Bad '写入未传播到 B' }

    if ($fail -eq 0) { Write-Host "`n========== STARVE-VERIFY 通过：种子推送期间心跳无断流、无假切换（${elapsed}s 全程） ==========" -f Green; exit 0 }
    Write-Host "`n========== STARVE-VERIFY 失败：$fail 项 ==========" -f Red; exit 1
}
finally {
    foreach ($p in $a, $b) { if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } }
    foreach ($d in $pgA, $pgB) { & (Join-Path $pgBin 'pg_ctl.exe') -D $d -m fast stop 2>$null | Out-Null }
    # 种子目录在本次运行的 $dirA\HotHA / $dirB\HotHA 之下，已随 $e2e 删除；%ProgramData%\HotHA 不碰
    Remove-Item -Recurse -Force $e2e -ErrorAction SilentlyContinue
    Remove-Item -Recurse -Force (Join-Path $env:TEMP 'hotha-pg-seed') -ErrorAction SilentlyContinue
}
