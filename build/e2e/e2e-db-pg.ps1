# HotHA E2E：PostgreSQL Provider 全链路真测（真实 Ha.Agent 双进程 + 本机双 PG 实例）
# 覆盖：引擎协商 → Provider 初始种子（pg_basebackup→Transfer→B 恢复命令文件→standby 起库）→
#       实时写入传播 → 杀主机 → 备机接管（Provider Promote：pg_promote）→ 接管后可写
# 前置：build\publish-all.cmd 已发布；本脚本自动准备/重置 dbtest-native 环境
# 用法：powershell -File build\e2e\e2e-db-pg.ps1 [-Force]（-Force：本机装有真实 HotHA 产品/配置时仍然运行，默认拒跑）
param([switch]$Force)
$ErrorActionPreference = 'Continue'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')   # 宿主机保护：本机装有真实 HotHA 产品/配置时默认拒跑（-Force 才继续）
Assert-HotHaE2EHost -Force:$Force
$binDirAgent = Join-Path $root 'dist\agent'
$dbRoot = 'E:\hotstandby-dbtest'
$bin = Join-Path $dbRoot 'pgsql\bin'
$psql = Join-Path $bin 'psql.exe'
if (-not (Test-Path $psql)) { throw "psql.exe 不存在：$bin（先解压 pg16 便携版）" }
$pass = 'hotha-test-2026'
$fail = 0
function Check($n, $ok, $d = '') { if ($ok) { Write-Host "[PASS] $n" -f Green } else { Write-Host "[FAIL] $n $d" -f Red; $script:fail++ } }
function WStep($m) { Write-Host "`n=== $m ===" -f Cyan }
$env:PGPASSWORD = $pass
# psql 无控制台时 client_encoding 按 UTF8 解码，而 PS 命令行传给 psql 的中文实为 GBK 字节，
# 服务端报 invalid byte sequence 且 INSERT 失败（server.log 实测 0xd6 0xd6）——声明 GBK 让服务端转码
$env:PGCLIENTENCODING = 'GBK'
function Pg([int]$port, [string]$sql) { & $psql -h 127.0.0.1 -p $port -U postgres -d postgres -t -A -c $sql 2>$null }
function PgX([int]$port, [string]$sql) { & $psql -h 127.0.0.1 -p $port -U postgres -d postgres -c $sql 2>$null }

# --- 环境准备/重置（幂等）：上一轮结束时任一侧都可能是 standby 克隆（接管/让位后消费过种子），双侧全重置 ---
$e2e = Join-Path $env:TEMP ("hotha-dbpg-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
$dirA = Join-Path $e2e 'A'; $dirB = Join-Path $e2e 'B'
New-Item -ItemType Directory -Force -Path "$dirA\HotHA", "$dirB\HotHA" | Out-Null
WStep '准备本机 PG 双实例'
$pgA = Join-Path $dbRoot 'pg-a'
$pgB = Join-Path $dbRoot 'pg-b'
foreach ($d in $pgA, $pgB) { & (Join-Path $bin 'pg_ctl.exe') -D $d -m fast stop 2>$null | Out-Null }
if ((Test-Path (Join-Path $pgA 'PG_VERSION')) -or (Test-Path (Join-Path $pgB 'PG_VERSION'))) {
    Remove-Item -Recurse -Force $pgA, $pgB -ErrorAction SilentlyContinue
    # 删除失败（postgres 仍占用文件）必须显式失败：静默跳过会让该侧带着上一轮 standby 状态跑本轮断言
    if (Test-Path $pgA) { throw "pg-a 数据目录删除失败（postgres.exe 仍占用？），请手工处理：$pgA" }
    if (Test-Path $pgB) { throw "pg-b 数据目录删除失败（postgres.exe 仍占用？），请手工处理：$pgB" }
    # 恢复流程改名留存的旧目录也会堆积，一并清理（双侧：让位竞态曾让 A 也消费过种子）
    Get-ChildItem "$dbRoot\pg-*.hotha-bak-*" -Directory -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    # 种子残留会被本轮备侧立即消费到旧数据：清本次运行配置目录下的种子与主侧 %TEMP% 暂存；%ProgramData%\HotHA 的真实种子不碰（见 host-guard.ps1）
    Remove-HotHaSeedDirs "$dirA\HotHA", "$dirB\HotHA"
    Remove-Item -Recurse -Force (Join-Path $env:TEMP 'hotha-pg-seed') -ErrorAction SilentlyContinue
    & "$root\build\dbtest\dbtest-native.ps1" -Engine pg | Out-Null
}
& "$root\build\dbtest\dbtest-native.ps1" -Engine pg 2>$null | Out-Null
Start-Sleep 2
if ((Pg 5432 'SELECT 1') -ne '1' -or (Pg 5433 'SELECT 1') -ne '1') { throw 'PG 双实例未就绪，先手工跑 dbtest-native.ps1 -Engine pg 排查' }
PgX 5432 "SELECT pg_drop_replication_slot('hotha_slot') FROM pg_replication_slots WHERE slot_name='hotha_slot';" 2>$null
PgX 5432 "TRUNCATE hotha_demo;"
PgX 5432 "INSERT INTO hotha_demo(item) VALUES('种子-e2e-A');"

$hbA = 27500; $hbB = 27501; $tpA = 27510; $tpB = 27511
$mk = {
    param($name, $selfPort, $peerPort, $tp, $peerTp, $prefer, $port, $peerPortDb, $dataDir)
    @{
        version = 1; name = 'dbpg-e2e'; preferPrimary = $prefer
        self = @{ name = $name; peerAddress = '127.0.0.1'; localAddress = '127.0.0.1' }
        peer = @{ name = if ($prefer) { 'PGB' } else { 'PGA' }; peerAddress = '127.0.0.1' }
        # deadThreshold 放宽到 12s：PG 全量种子推送（目录级 ~40MB）会饿死心跳发送循环
        # （250ms 轮询 + Task.Delay，线程池任务），2s 阈值下 B 会误判 A 死并触发双主让位震荡（run10 实测）
        heartbeat = @{ intervalMs = 500; deadThreshold = 24; port = $selfPort; peerPort = $peerPort; witnessAddress = $null; failOnHeartbeatOnly = $true }
        vip = @{ ip = '203.0.113.66'; prefixLength = 24; adapterName = $null; gratuitousArpCount = 3 }
        guardedServices = @()
        syncJobs = @(@{
            id = 'job-pg-1'; kind = 3; name = 'PG业务库'; enabled = $true
            settings = @{
                host = '127.0.0.1'; port = "$port"; peerHost = '127.0.0.1'; peerPort = "$peerPortDb"
                user = 'postgres'; password = $pass; binDir = $bin; slotName = 'hotha_slot'; dataDir = $dataDir
            }
            waitForCatchUpOnFailover = $true
        })
        transferPort = $tp; peerTransferPort = $peerTp
    } | ConvertTo-Json -Depth 6
}
$cfgA = & $mk 'PGA' $hbA $hbB $tpA $tpB $true 5432 5433 (Join-Path $dbRoot 'pg-a')
$cfgB = & $mk 'PGB' $hbB $hbA $tpB $tpA $false 5433 5432 (Join-Path $dbRoot 'pg-b')
[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", $cfgA, (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$dirB\HotHA\cluster.json", $cfgB, (New-Object System.Text.UTF8Encoding($false)))

$today = Get-Date -Format 'yyyyMMdd'
function ReadLog($which) { $f = Join-Path $e2e "$which\HotHA\logs\hotha-$today.log"; if (Test-Path $f) { Get-Content $f -Encoding UTF8 } else { @() } }

$env:HOTHA_TOKEN = 'e2e-dbpg-token'
# 残留 Agent 防护：上一轮异常退出可能留下占用心跳/传输端口的进程，新一轮 Agent 会因
# TransferServer 绑定失败在启动期 FATAL 退出（实测 run5 根因）。只杀监听本 e2e 端口的 Ha.Agent。
foreach ($p in $hbA, $hbB, $tpA, $tpB) {
    Get-NetTCPConnection -LocalPort $p -State Listen -ErrorAction SilentlyContinue | ForEach-Object {
        $lp = Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue
        if ($lp -and $lp.ProcessName -eq 'Ha.Agent') {
            Write-Host "清理残留 Agent PID $($lp.Id)（占用端口 $p）" -f Yellow
            Stop-Process -Id $lp.Id -Force
        }
    }
}
WStep '启动 A（主）'
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"
$procA = Start-Process -FilePath "$binDirAgent\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 3
WStep '启动 B（备）'
$env:HOTHA_CONFIG_DIR = "$dirB\HotHA"
$procB = Start-Process -FilePath "$binDirAgent\Ha.Agent.exe" -WorkingDirectory $dirB -PassThru -WindowStyle Hidden

WStep '等待 Provider 完成初始种子（pg_basebackup→Transfer→B standby 化，上限 120s）'
$deadline = (Get-Date).AddSeconds(120); $seeded = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep 3
    if ($procA.HasExited -or $procB.HasExited) { break }
    if ((Pg 5433 'SELECT 1') -eq '1' -and (Pg 5433 'SELECT pg_is_in_recovery()') -eq 't') {
        $n = Pg 5433 "SELECT COUNT(*) FROM hotha_demo WHERE item='种子-e2e-A'"
        if ($n -eq '1') { $seeded = $true; break }
    }
}
Check '初始种子完成（B=standby 且收到 A 预置数据）' $seeded
if (-not $seeded) {
    Write-Host 'A 日志尾部：' -f Yellow; ReadLog 'A' | Select-Object -Last 15 | ForEach-Object { Write-Host "  $_" }
    Write-Host 'B 日志尾部：' -f Yellow; ReadLog 'B' | Select-Object -Last 15 | ForEach-Object { Write-Host "  $_" }
    Write-Host 'B PG server.log 尾部：' -f Yellow; Get-Content (Join-Path $dbRoot 'pg-b\server.log') -Tail 8 -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "  $_" }
}

WStep '实时写入传播（流复制活着）'
PgX 5432 "INSERT INTO hotha_demo(item) VALUES('实时-流复制写入');"
$deadline = (Get-Date).AddSeconds(20); $prop = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep 2
    $n = Pg 5433 "SELECT COUNT(*) FROM hotha_demo WHERE item='实时-流复制写入'"
    if ($n -eq '1') { $prop = $true; break }
}
Check 'A 实时写入传播到 B（流复制运行中）' $prop

WStep '杀 A（模拟主机宕机）'
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue

WStep '等待 B 接管（引擎故障切换 → Provider Promote：pg_promote，上限 75s）'
# 预算 = 判死阈值 12s + 引擎接管前追平窗口 30s + 提升/重启余量
$deadline = (Get-Date).AddSeconds(75); $took = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep 1
    if (@(ReadLog 'B' | Where-Object { $_ -match '故障切换完成' }).Count -gt 0) { $took = $true; break }
}
Check 'B 接管（引擎故障切换完成）' $took

WStep '接管后 B 侧可写（Promote 语义）'
Start-Sleep 3
$rec = Pg 5433 'SELECT pg_is_in_recovery()'
Check 'B pg_is_in_recovery=f（已升主）' ($rec -eq 'f')
PgX 5433 "INSERT INTO hotha_demo(item) VALUES('接管后-B写入');"
$cnt = Pg 5433 "SELECT COUNT(*) FROM hotha_demo WHERE item='接管后-B写入'"
Check 'B 接管后写入成功（新主可服务业务）' ($cnt -eq '1')

if ($procB -and -not $procB.HasExited) { Stop-Process -Id $procB.Id -Force -ErrorAction SilentlyContinue }
# 失败时留取双端引擎日志到 .ai_temp（排障；全绿时不留）
if ($fail -gt 0) {
    $keep = Join-Path $root '.ai_temp\e2e-dbpg-logs'
    New-Item -ItemType Directory -Force -Path $keep | Out-Null
    Copy-Item "$e2e\A\HotHA\logs" "$keep\A" -Recurse -Force -ErrorAction SilentlyContinue
    Copy-Item "$e2e\B\HotHA\logs" "$keep\B" -Recurse -Force -ErrorAction SilentlyContinue
}
Remove-Item -Recurse -Force $e2e -ErrorAction SilentlyContinue

Write-Host ''
if ($fail -eq 0) { Write-Host '========== E2E PostgreSQL Provider 全链路：全部通过 ==========' -f Green; exit 0 }
else { Write-Host "========== 失败 $fail 项 ==========" -f Red; exit 1 }
