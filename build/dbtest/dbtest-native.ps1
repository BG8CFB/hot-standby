# HotHA Tier-B 本机便携版数据库环境（E:\hotstandby-dbtest，驱动真实 Provider 代码路径）
# 用法：
#   powershell -File build\dbtest\dbtest-native.ps1 -Engine mysql8      # MySQL 8.0 双实例 3306/3307
#   powershell -File build\dbtest\dbtest-native.ps1 -Engine mysql57     # MySQL 5.7 双实例 3316/3317
#   powershell -File build\dbtest\dbtest-native.ps1 -Engine pg          # PostgreSQL 16 双实例 5432/5433
#   -Stop 只停实例。root 密码 hotha-test-2026，复制账号 repl / hotha-repl-2026（PG: postgres / hotha-test-2026）
param(
    [Parameter(Mandatory = $true)][ValidateSet('mysql8', 'mysql57', 'pg')][string]$Engine,
    [switch]$Stop
)
$ErrorActionPreference = 'Continue'
$root = 'E:\hotstandby-dbtest'
$pass = 'hotha-test-2026'; $passRepl = 'hotha-repl-2026'
function WStep($m) { Write-Host "=== $m ===" -ForegroundColor Cyan }
# 端口被 docker 0.0.0.0/:: 映射占用时，原生实例启动即绑定失败退出，就绪判定若只查「端口有监听」
# 会被 docker 骗过（bench run6 实测：原生 mysqld 没起来，全部操作落进容器，容器内 127.0.0.1 指向
# 容器自身导致复制报 equal server ids）——必须校验监听进程身份
function Test-NativeListen([int]$port, [string]$procName) {
    foreach ($c in (Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue)) {
        $p = Get-Process -Id $c.OwningProcess -ErrorAction SilentlyContinue
        if ($p -and $p.ProcessName -eq $procName) { return $true }
    }
    return $false
}

if ($Engine -like 'mysql*') {
    $ver = if ($Engine -eq 'mysql8') { '8.0' } else { '5.7' }
    $mysqlRoot = if ($Engine -eq 'mysql8') { Join-Path $root 'mysql-8.0.46-winx64' } else { Join-Path $root 'mysql57\mysql-5.7.44-winx64' }
    $bin = Join-Path $mysqlRoot 'bin'
    if (-not (Test-Path (Join-Path $bin 'mysqld.exe'))) { throw "mysqld.exe 不存在：$bin（先解压对应 zip）" }
    $basePort = if ($Engine -eq 'mysql8') { 3306 } else { 3316 }
    $instances = @(
        @{ Name = 'a'; Port = $basePort; ServerId = 101; Data = Join-Path $root "mysql-$($ver.Replace('.', ''))-a" },
        @{ Name = 'b'; Port = $basePort + 1; ServerId = 102; Data = Join-Path $root "mysql-$($ver.Replace('.', ''))-b" }
    )
    $mysql = Join-Path $bin 'mysql.exe'
    if ($Stop) {
        foreach ($ins in $instances) { & $mysql -h 127.0.0.1 -P $ins.Port -u root "-p$pass" -e 'SHUTDOWN' 2>$null }
        Write-Host '已请求停机'; exit 0
    }
    foreach ($ins in $instances) {
        if (Test-Path (Join-Path $ins.Data 'my.ini')) { Write-Host "实例 $($ins.Name) 已初始化，跳过"; continue }
        WStep "初始化 MySQL $ver 实例 $($ins.Name)（端口 $($ins.Port)）"
        $dataSub = Join-Path $ins.Data 'data'
        New-Item -ItemType Directory -Force -Path $dataSub | Out-Null
        $myini = @"
[mysqld]
basedir=$($mysqlRoot -replace '\\','/')
datadir=$($dataSub -replace '\\','/')
port=$($ins.Port)
server_id=$($ins.ServerId)
gtid_mode=ON
enforce_gtid_consistency=ON
log_bin=binlog
binlog_format=ROW
binlog_expire_logs_seconds=86400
max_connections=200
character-set-server=utf8mb4
innodb_buffer_pool_size=256M
[client]
port=$($ins.Port)
"@
        [System.IO.File]::WriteAllText((Join-Path $ins.Data 'my.ini'), $myini, [System.Text.UTF8Encoding]::new($false))
        & (Join-Path $bin 'mysqld.exe') "--defaults-file=$(Join-Path $ins.Data 'my.ini')" --initialize-insecure --console 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "实例 $($ins.Name) 初始化失败" }
    }
    foreach ($ins in $instances) {
        if (Test-NativeListen $ins.Port 'mysqld') { Write-Host "实例 $($ins.Name) 已在运行"; continue }
        WStep "启动实例 $($ins.Name)"
        Start-Process -FilePath (Join-Path $bin 'mysqld.exe') -ArgumentList "--defaults-file=`"$($ins.Data)\my.ini`"", '--console' -WindowStyle Hidden
        $deadline = (Get-Date).AddSeconds(30)
        while ((Get-Date) -lt $deadline -and -not (Test-NativeListen $ins.Port 'mysqld')) { Start-Sleep 1 }
        if (-not (Test-NativeListen $ins.Port 'mysqld')) { throw "实例 $($ins.Name) 启动失败（端口被非 mysqld 进程占用？查 docker 端口映射）" }
        Write-Host "实例 $($ins.Name) 监听 $($ins.Port) OK" -ForegroundColor Green
    }
    foreach ($ins in $instances) {
        WStep "配置实例 $($ins.Name)"
        & $mysql -h 127.0.0.1 -P $ins.Port -u root --connect-timeout=5 -e "ALTER USER 'root'@'localhost' IDENTIFIED BY '$pass'; CREATE USER IF NOT EXISTS 'repl'@'%' IDENTIFIED BY '$passRepl'; GRANT REPLICATION SLAVE ON *.* TO 'repl'@'%'; GRANT ALL ON *.* TO 'repl'@'%'; FLUSH PRIVILEGES; CREATE DATABASE IF NOT EXISTS hotha_demo; CREATE TABLE IF NOT EXISTS hotha_demo.orders(id INT AUTO_INCREMENT PRIMARY KEY, item VARCHAR(100), ts TIMESTAMP DEFAULT CURRENT_TIMESTAMP);" 2>$null
        & $mysql -h 127.0.0.1 -P $ins.Port -u root "-p$pass" --connect-timeout=5 -e "SELECT 1" 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "实例 $($ins.Name) 配置验证失败（root 密码登录 127.0.0.1 不通——配置块可能落到了别的实例上）" }
    }
    Write-Host "MySQL $ver 双实例就绪：A=127.0.0.1:$basePort B=127.0.0.1:$($basePort+1)（BinDir=$bin）" -ForegroundColor Green
}
elseif ($Engine -eq 'pg') {
    $pgRoot = Join-Path $root 'pgsql'; $bin = Join-Path $pgRoot 'bin'
    if (-not (Test-Path (Join-Path $bin 'initdb.exe'))) { throw "initdb.exe 不存在：$bin" }
    $env:PGPASSWORD = $pass
    $env:PGCLIENTENCODING = 'GBK' # 命令行中文实为 GBK 字节，不声明则 INSERT 报 invalid byte sequence（同 e2e-db-pg）
    $instances = @(
        @{ Name = 'A'; Port = 5432; Data = Join-Path $root 'pg-a' },
        @{ Name = 'B'; Port = 5433; Data = Join-Path $root 'pg-b' }
    )
    $pwfile = Join-Path $root 'pw.txt'
    if (-not (Test-Path $pwfile)) { [System.IO.File]::WriteAllText($pwfile, $pass, [System.Text.UTF8Encoding]::new($false)) }
    if ($Stop) {
        foreach ($ins in $instances) { & (Join-Path $bin 'pg_ctl.exe') -D $ins.Data -m fast stop 2>$null }
        Write-Host '已请求停机'; exit 0
    }
    foreach ($ins in $instances) {
        if (Test-Path (Join-Path $ins.Data 'PG_VERSION')) { Write-Host "实例 $($ins.Name) 已初始化"; continue }
        WStep "initdb 实例 $($ins.Name)（端口 $($ins.Port)）"
        & (Join-Path $bin 'initdb.exe') -D $ins.Data -U postgres -E UTF8 --locale=C -A scram-sha-256 "--pwfile=$pwfile" 2>&1 | Select-Object -Last 2
        if (-not (Test-Path (Join-Path $ins.Data 'PG_VERSION'))) { throw "实例 $($ins.Name) initdb 失败" }
        Add-Content (Join-Path $ins.Data 'postgresql.conf') @"
listen_addresses = '127.0.0.1'
port = $($ins.Port)
wal_level = replica
max_wal_senders = 10
max_replication_slots = 10
wal_log_hints = on
password_encryption = scram-sha-256
"@
        Add-Content (Join-Path $ins.Data 'pg_hba.conf') "host    all             all             127.0.0.1/32            scram-sha-256`nhost    replication     all             127.0.0.1/32            scram-sha-256"
    }
    foreach ($ins in $instances) {
        if (Test-NativeListen $ins.Port 'postgres') { Write-Host "实例 $($ins.Name) 已运行"; continue }
        WStep "启动 PG 实例 $($ins.Name)"
        # Start-Process 不接管道：pg_ctl 拉起的 postgres 会继承 PowerShell 管道写端且不关闭，
        # `| Select-Object -Last 1` 等 EOF 永不返回（实测死等）；就绪探测交给下面的端口等待循环
        Start-Process -FilePath (Join-Path $bin 'pg_ctl.exe') `
            -ArgumentList 'start', '-D', $ins.Data, '-l', (Join-Path $ins.Data 'server.log'), '-w' -WindowStyle Hidden
        $deadline = (Get-Date).AddSeconds(30)
        while ((Get-Date) -lt $deadline -and -not (Test-NativeListen $ins.Port 'postgres')) { Start-Sleep 1 }
        if (-not (Test-NativeListen $ins.Port 'postgres')) { throw "实例 $($ins.Name) 启动失败，看 $($ins.Data)\server.log（端口被非 postgres 进程占用？查 docker 端口映射）" }
        Write-Host "实例 $($ins.Name) 监听 $($ins.Port) OK" -ForegroundColor Green
    }
    $psql = Join-Path $bin 'psql.exe'
    WStep '配置实例 A（主）'
    & $psql -h 127.0.0.1 -p 5432 -U postgres -d postgres -c "CREATE ROLE hotha_repl WITH REPLICATION LOGIN PASSWORD '$pass';" 2>$null
    & $psql -h 127.0.0.1 -p 5432 -U postgres -d postgres -c "CREATE TABLE IF NOT EXISTS hotha_demo(id serial PRIMARY KEY, item text, ts timestamp DEFAULT now());" 2>$null
    & $psql -h 127.0.0.1 -p 5432 -U postgres -d postgres -c "INSERT INTO hotha_demo(item) VALUES ('种子-数据1'),('种子-数据2');" 2>$null
    Write-Host "PG 双实例就绪：A=127.0.0.1:5432 B=127.0.0.1:5433 postgres/$pass（BinDir=$bin）" -ForegroundColor Green
}
