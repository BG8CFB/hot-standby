# HotHA 数据库测试 Docker 环境编排（Tier A：真实引擎双容器互备）
# 用法：
#   powershell -File build\dbtest\dbtest-docker-up.ps1 -Suite mysql57,mysql8,mysql84,pg12,pg14,pg16,pg17,mssql2019,mssql2022
#   powershell -File build\dbtest\dbtest-docker-up.ps1 -Down   # 只拆环境
# 容器命名 hotha-<suite>-a/b，互联网络 hotha-net（复制/日志链走容器名，最接近真实双机）
param(
    [string[]]$Suite = @('mysql57', 'mysql8', 'mysql84', 'pg16', 'mssql2022'),
    [switch]$Down
)
# 不设 Stop：docker exec 的客户端 stderr（密码告警等）在 PS5.1 会升级为错误记录中断脚本
$ErrorActionPreference = 'Continue'
$net = 'hotha-net'
$label = 'hotha-dbtest'
$pass = 'hotha-test-2026'
$sapass = 'HotHA-Test-2026!'

if ($Down) {
    Write-Host '=== 拆除 HotHA DB 测试环境 ===' -ForegroundColor Cyan
    $ids = docker ps -aq --filter "label=$label"
    if ($ids) { docker rm -f @ids | Out-Null }
    docker network rm $net 2>$null | Out-Null
    Write-Host '已清理。' -ForegroundColor Green
    exit 0
}

function Ensure-Network {
    $exists = docker network ls --format '{{.Name}}' | Select-String -SimpleMatch $net
    if (-not $exists) { docker network create $net | Out-Null }
}

function Wait-Mysql([string]$c) {
    $deadline = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $deadline) {
        $out = docker exec $c mysql -uroot "-p$pass" -N -s -e 'SELECT 1' 2>$null
        if ($out -eq '1') { return $true }
        Start-Sleep 2
    }
    return $false
}
function Wait-Pg([string]$c) {
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline) {
        $out = docker exec -e PGPASSWORD=$pass $c psql -U postgres -t -A -c 'SELECT 1' 2>$null
        if ($out -eq '1') { return $true }
        Start-Sleep 2
    }
    return $false
}
function Wait-Mssql([string]$c) {
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline) {
        foreach ($p in @('/opt/mssql-tools18/bin/sqlcmd', '/opt/mssql-tools/bin/sqlcmd')) {
            $out = docker exec $c $p -S localhost -U sa -P $sapass -C -l 5 -h -1 -Q 'SELECT 1' 2>$null
            if ($LASTEXITCODE -eq 0 -and "$out" -match '1') { $script:mssqlCmd = $p; return $true }
        }
        Start-Sleep 3
    }
    return $false
}

Ensure-Network

foreach ($s in $Suite) {
    # 已存在（幂等重跑）则跳过创建
    $existing = docker ps -a --format '{{.Names}}'
    if ($existing -contains "hotha-$s-a" -and $existing -contains "hotha-$s-b") {
        Write-Host "[$s] 容器已存在，跳过" -ForegroundColor DarkGray
        continue
    }

    if ($s -in @('mysql57', 'mysql8', 'mysql84')) {
        $img = @{ mysql57 = 'mysql:5.7'; mysql8 = 'mysql:8.0'; mysql84 = 'mysql:8.4' }[$s]
        $suffix = @{ mysql57 = '57'; mysql8 = '8'; mysql84 = '84' }[$s]
        $portA = @{ mysql57 = 3326; mysql8 = 3306; mysql84 = 3346 }[$s]
        foreach ($side in 'a', 'b') {
            $id = if ($side -eq 'a') { "10$suffix" } else { "11$suffix" }
            $port = if ($side -eq 'a') { $portA } else { $portA + 1 }
            docker run -d --name "hotha-$s-$side" --network $net --label $label `
                -e MYSQL_ROOT_PASSWORD=$pass -p "${port}:3306" `
                $img --server-id=$id --gtid-mode=ON --enforce-gtid-consistency=ON `
                --log-bin=mysql-bin --character-set-server=utf8mb4 --bind-address=0.0.0.0 | Out-Null
        }
        if ((Wait-Mysql "hotha-$s-a") -and (Wait-Mysql "hotha-$s-b")) {
            Write-Host "[$s] 双实例就绪（镜像 $img，宿主端口 $($portA)/$($portA+1)）" -ForegroundColor Green
        } else { Write-Host "[$s] 实例未在时限内就绪" -ForegroundColor Red }
    }
    elseif ($s -in @('pg12', 'pg14', 'pg16', 'pg17')) {
        $ver = $s.Substring(2)
        $portA = 5520 + [int]$ver * 10   # pg12→5540 区域；保证各版本不重叠
        foreach ($side in 'a', 'b') {
            $port = if ($side -eq 'a') { $portA } else { $portA + 1 }
            docker run -d --name "hotha-$s-$side" --network $net --label $label `
                -e POSTGRES_PASSWORD=$pass -p "${port}:5432" `
                "postgres:$ver-alpine" -c wal_level=replica -c wal_log_hints=on `
                -c max_wal_senders=10 -c max_replication_slots=10 | Out-Null
        }
        if ((Wait-Pg "hotha-$s-a") -and (Wait-Pg "hotha-$s-b")) {
            Write-Host "[$s] 双实例就绪（postgres:$ver-alpine，宿主端口 $($portA)/$($portA+1)）" -ForegroundColor Green
        } else { Write-Host "[$s] 实例未在时限内就绪" -ForegroundColor Red }
    }
    elseif ($s -in @('mssql2019', 'mssql2022')) {
        $yy = $s.Substring(5)
        $portA = if ($yy -eq '2019') { 1433 } else { 1443 }
        foreach ($side in 'a', 'b') {
            $port = if ($side -eq 'a') { $portA } else { $portA + 1 }
            docker run -d --name "hotha-$s-$side" --network $net --label $label `
                -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD=$sapass -p "${port}:1433" `
                "mcr.microsoft.com/mssql/server:$yy-latest" | Out-Null
        }
        $sqlcmd = ''
        if ((Wait-Mssql "hotha-$s-a") -and (Wait-Mssql "hotha-$s-b")) {
            $sqlcmd = $script:mssqlCmd
            Write-Host "[$s] 双实例就绪（宿主端口 $($portA)/$($portA+1)，sqlcmd=$sqlcmd）" -ForegroundColor Green
        } else { Write-Host "[$s] 实例未在时限内就绪" -ForegroundColor Red }
    }
    else { Write-Host "未知套件 $s（支持 mysql57/mysql8/mysql84/pg12/pg14/pg16/pg17/mssql2019/mssql2022）" -ForegroundColor Yellow }
}
Write-Host '环境编排完成。' -ForegroundColor Green
