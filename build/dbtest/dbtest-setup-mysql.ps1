# HotHA 真实数据库测试环境：MySQL 8.0 同机双实例（模拟双机）
# 实例A（"主"）：端口 3306，server_id=1，data=D:\hotstandby-dbtest\mysql-a
# 实例B（"备"）：端口 3307，server_id=2，data=D:\hotstandby-dbtest\mysql-b
# GTID 开启（行业标准推荐）；root 密码统一 hotha-test-2026
# 用法：powershell -ExecutionPolicy Bypass -File build\dbtest\dbtest-setup-mysql.ps1

# 不设 Stop：原生命令 stderr（如 mysqld 弃用 Warning）在 PS5.1 会被升级为错误记录中断脚本
$root = 'D:\hotstandby-dbtest'
$mysqlRoot = Join-Path $root 'mysql-8.0.42-winx64'
$bin = Join-Path $mysqlRoot 'bin'

if (-not (Test-Path (Join-Path $bin 'mysqld.exe'))) { throw "mysqld.exe 不存在，请先解压 mysql80.zip 到 $mysqlRoot" }

function Write-Step($m) { Write-Host "=== $m ===" -ForegroundColor Cyan }

# 1) 双实例初始化（已存在则跳过）
$instanceDefs = @(
    @{ Name='a'; Port=3306; ServerId=1; Data=Join-Path $root 'mysql-a' },
    @{ Name='b'; Port=3307; ServerId=2; Data=Join-Path $root 'mysql-b' }
)

foreach ($ins in $instanceDefs) {
    if (Test-Path (Join-Path $ins.Data 'my.ini')) { Write-Host "实例 $($ins.Name) 已初始化，跳过"; continue }
    Write-Step "初始化 MySQL 实例 $($ins.Name)（端口 $($ins.Port)）"
    $data = $ins.Data
    $dataSub = Join-Path $data 'data'
    New-Item -ItemType Directory -Force -Path $dataSub | Out-Null
    $datadirFwd = $dataSub -replace '\\','/'

    $myini = @"
[mysqld]
basedir=$($mysqlRoot -replace '\\','/')
datadir=$datadirFwd
port=$($ins.Port)
server_id=$($ins.ServerId)
gtid_mode=ON
enforce_gtid_consistency=ON
log_bin=binlog
binlog_format=ROW
binlog_expire_logs_seconds=86400
max_connections=200
character-set-server=utf8mb4
collation-server=utf8mb4_general_ci
skip_name_resolve=ON
innodb_buffer_pool_size=256M
[client]
port=$($ins.Port)
"@
    [System.IO.File]::WriteAllText((Join-Path $data 'my.ini'), $myini, [System.Text.UTF8Encoding]::new($false))

    # 初始化数据目录（--initialize-insecure：root 空密码，随后统一设置）
    $defaults = Join-Path $data 'my.ini'
    & (Join-Path $bin 'mysqld.exe') "--defaults-file=$defaults" --initialize-insecure --console 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "实例 $($ins.Name) 初始化失败" }
}

# 2) 启动双实例（前台 mysqld 进程，测试期存活）
foreach ($ins in $instanceDefs) {
    $existing = Get-NetTCPConnection -LocalPort $ins.Port -State Listen -ErrorAction SilentlyContinue
    if ($existing) { Write-Host "实例 $($ins.Name) 已在运行（端口 $($ins.Port)）"; continue }
    Write-Step "启动实例 $($ins.Name)"
    Start-Process -FilePath (Join-Path $bin 'mysqld.exe') `
        -ArgumentList "--defaults-file=`"$($ins.Data)\my.ini`"", "--console" `
        -WindowStyle Hidden
    Start-Sleep 6
    $ok = Get-NetTCPConnection -LocalPort $ins.Port -State Listen -ErrorAction SilentlyContinue
    if (-not $ok) { throw "实例 $($ins.Name) 启动后端口未监听" }
    Write-Host "实例 $($ins.Name) 监听端口 $($ins.Port) ✓" -ForegroundColor Green
}

# 3) root 密码统一 + 建复制账号 + 建测试库
$mysql = Join-Path $bin 'mysql.exe'
foreach ($ins in $instanceDefs) {
    Write-Step "配置实例 $($ins.Name)"
    & $mysql -h 127.0.0.1 -P $ins.Port -u root --connect-timeout=5 -e "ALTER USER 'root'@'localhost' IDENTIFIED BY 'hotha-test-2026'; CREATE USER IF NOT EXISTS 'repl'@'%' IDENTIFIED WITH mysql_native_password BY 'hotha-repl-2026'; GRANT REPLICATION SLAVE ON *.* TO 'repl'@'%'; GRANT ALL ON *.* TO 'repl'@'%'; CREATE DATABASE IF NOT EXISTS hotha_demo; CREATE TABLE IF NOT EXISTS hotha_demo.orders(id INT AUTO_INCREMENT PRIMARY KEY, item VARCHAR(100), ts TIMESTAMP DEFAULT CURRENT_TIMESTAMP);" 2>&1 | ForEach-Object { if($_ -is [System.Management.Automation.ErrorRecord]){ Write-Host $_ -ForegroundColor Yellow } else { $_ } }
}
Write-Host ""
Write-Host "MySQL 双实例就绪：A=127.0.0.1:3306（server_id=1）  B=127.0.0.1:3307（server_id=2）" -ForegroundColor Green
Write-Host "root 密码: hotha-test-2026   复制账号: repl / hotha-repl-2026"
