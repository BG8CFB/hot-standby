# HotHA 真实数据库测试环境：PostgreSQL 16 同机双实例（模拟双机）
# 实例A（"主"）：端口 5432，data=D:\hotstandby-dbtest\pg-a
# 实例B（"备"）：端口 5433，data=D:\hotstandby-dbtest\pg-b
# 用户 postgres / 密码 hotha-test-2026；wal_level=replica；max_wal_senders=10
# 用法：powershell -ExecutionPolicy Bypass -File build\dbtest\dbtest-setup-pg.ps1

$ErrorActionPreference = 'Stop'
$root = 'D:\hotstandby-dbtest'
$pgRoot = Join-Path $root 'pgsql'
$bin = Join-Path $pgRoot 'bin'
$pass = 'hotha-test-2026'

if (-not (Test-Path (Join-Path $bin 'initdb.exe'))) { throw "initdb.exe 不存在，请先解压 pg16.zip 的 pqsql 目录到 $pgRoot" }

function Write-Step($m) { Write-Host "=== $m ===" -ForegroundColor Cyan }

$env:PGPASSWORD = $pass

# 1) 初始化双实例
$instances = @(
    @{ Name='A'; Port=5432; Data=Join-Path $root 'pg-a' },
    @{ Name='B'; Port=5433; Data=Join-Path $root 'pg-b' }
)

foreach ($ins in $instances) {
    if (Test-Path (Join-Path $ins.Data 'PG_VERSION')) { Write-Host "实例 $($ins.Name) 已初始化"; continue }
    Write-Step "initdb 实例 $($ins.Name)（端口 $($ins.Port)）"
    $env:PGDATA = $ins.Data
    & (Join-Path $bin 'initdb.exe') -U postgres -E UTF8 --locale=C -A scram-sha-256 "--pwfile=$root\pw.txt" 2>&1 | Select-Object -Last 2
    if ($LASTEXITCODE -ne 0) {
        # 兼容：--pwfile 参数形态差异，回退 pwfile=
        & (Join-Path $bin 'initdb.exe') -U postgres -E UTF8 --locale=C -A scram-sha-256 -W 2>&1 | Out-Null
    }
    if (-not (Test-Path (Join-Path $ins.Data 'PG_VERSION'))) { throw "实例 $($ins.Name) initdb 失败" }

    # 配置：监听+端口+复制参数
    $conf = Join-Path $ins.Data 'postgresql.conf'
    Add-Content $conf @"
listen_addresses = '127.0.0.1'
port = $($ins.Port)
wal_level = replica
max_wal_senders = 10
max_replication_slots = 10
wal_log_hints = on
password_encryption = scram-sha-256
"@
    $hba = Join-Path $ins.Data 'pg_hba.conf'
    Add-Content $hba "host    all             all             127.0.0.1/32            scram-sha-256`nhost    replication     all             127.0.0.1/32            scram-sha-256"
}

# 2) 启动双实例
foreach ($ins in $instances) {
    $existing = Get-NetTCPConnection -LocalPort $ins.Port -State Listen -ErrorAction SilentlyContinue
    if ($existing) { Write-Host "实例 $($ins.Name) 已运行"; continue }
    Write-Step "启动 PG 实例 $($ins.Name)"
    & (Join-Path $bin 'pg_ctl.exe') -D $ins.Data -l (Join-Path $ins.Data 'server.log') start 2>&1 | Select-Object -Last 1
    Start-Sleep 3
    if (-not (Get-NetTCPConnection -LocalPort $ins.Port -State Listen -ErrorAction SilentlyContinue)) {
        throw "实例 $($ins.Name) 启动失败，看日志 $($ins.Data)\server.log"
    }
    Write-Host "实例 $($ins.Name) 监听 $($ins.Port) ✓" -ForegroundColor Green
}

# 3) 主侧建复制账号 + 复制槽 + 测试表
$psql = Join-Path $bin 'psql.exe'
Write-Step "配置实例 A（主）"
& $psql -h 127.0.0.1 -p 5432 -U postgres -d postgres -c "CREATE ROLE hotha_repl WITH REPLICATION LOGIN PASSWORD '$pass';" 2>$null
& $psql -h 127.0.0.1 -p 5432 -U postgres -d postgres -c "SELECT pg_create_physical_replication_slot('hotha_slot');" 2>$null
& $psql -h 127.0.0.1 -p 5432 -U postgres -d postgres -c "CREATE TABLE IF NOT EXISTS hotha_demo(id serial PRIMARY KEY, item text, ts timestamp DEFAULT now());" 2>$null
& $psql -h 127.0.0.1 -p 5432 -U postgres -d postgres -c "INSERT INTO hotha_demo(item) VALUES ('种子-数据1'),('种子-数据2');" 2>$null

Write-Host ""
Write-Host "PG 双实例就绪：A=127.0.0.1:5432（主）  B=127.0.0.1:5433（备）  postgres/$pass  复制槽 hotha_slot" -ForegroundColor Green
