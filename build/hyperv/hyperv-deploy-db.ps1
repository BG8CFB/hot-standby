# Hyper-V 双 VM 数据库部署（与 e2e-hyperv-matrix.ps1 的 DB 布局对齐）：
#   MySQL 8.0.46 portable -> C:\db\mysql，服务 MySQLHA，root/Hotha#2026（含 root@'%' 供对端管理），3306，binlog+GTID 预开
#   PostgreSQL 2025 轨 16.9 / 2012R2 轨 12.22 portable -> C:\db\pg，服务 pgsqlHA，postgres/Hotha#2026，5432，监听全网卡+hb 网段放行
#   SQL Server 仅 2012R2 轨（SQL2012 SP4 Express 自解压静默装，默认实例，sa/Hotha#2026，TCP 1433 固定）——
#     2025 轨不装（用户决定：SQL2022 官方介质不可得——Eval CDN 下架+SSEI 静默不可用，不做交互下载）
# 前置：hyperv-provision.ps1 -Track <轨> 已完成（WinRM 可达、HotHA 服务在位）。
# 用法（提权）：powershell -ExecutionPolicy Bypass -File build\hyperv\hyperv-deploy-db.ps1 [-Track 2012R2] [-SkipMssql]
param(
    [ValidateSet('2025','2012R2')][string]$Track = '2025',
    [string]$DbTestDir = 'E:\hotstandby-dbtest',
    [string]$IsoDir = 'E:\ISO',
    [string]$Pg12Zip = 'E:\ISO\pgsql12-win64-binaries.zip',
    [switch]$SkipMssql,
    [switch]$ResetDb   # 擦除两 VM 的 DB 数据目录与 HotHA 节点标记后全新初始化（矩阵纯净态：
                       # 多轮 Turn-Off 注入会留下非干净关机的数据目录/陈旧流位点，污染后续轮判定）
)
$ErrorActionPreference = 'Continue'
$fail = 0
function Check($n,$ok,$d=''){ if($ok){Write-Host "[PASS] $n" -f Green}else{Write-Host "[FAIL] $n $d" -f Red;$script:fail++} }
function WStep($m){ Write-Host "`n=== $m ===" -f Cyan }

$bizNet = if ($Track -eq '2025') { '192.168.50.' } else { '192.168.52.' }
$hbNet  = if ($Track -eq '2025') { '192.168.60.' } else { '192.168.62.' }
# server-id / VM 序号：A=1 B=2，与 matrix 的 MkCfg ServerId 对齐
# 注意 PS 里 if 是语句不是表达式：哈希表字面量内不能写 Name=(if ...)（解析能过、运行期把 if
# 当命令找，$vms 整体赋值中断为 null → 后续检查与部署循环全空转、exit 0 假绿——实测教训）
$nameA = if ($Track -eq '2025') { 'HA25-A' } else { 'HA12-A' }
$nameB = if ($Track -eq '2025') { 'HA25-B' } else { 'HA12-B' }
$vms = @(
    @{ Name=$nameA; Ip=$bizNet+'11'; SrvId=1 },
    @{ Name=$nameB; Ip=$bizNet+'12'; SrvId=2 }
)
if (-not $vms -or $vms.Count -ne 2) { Write-Host '[FAIL] $vms 构造异常（应为 2 台 VM）' -f Red; exit 1 }
$DbPwd = 'Hotha#2026'

$myZip = Join-Path $DbTestDir 'downloads\mysql-8.0.46-winx64.zip'
$pgZip = if ($Track -eq '2025') { Join-Path $DbTestDir 'downloads\postgresql-16.9-1-windows-x64-binaries.zip' } else { $Pg12Zip }
$vcExe = Join-Path $IsoDir 'VC_redist.x64_2019.exe'
$sqlMedia = Join-Path $IsoDir 'SQLEXPR2012SP4_x64_ENU.exe'
# SQL2012 SP4 的 sqlcmd 路径（版本目录 110）
$scPath = 'C:\Program Files\Microsoft SQL Server\110\Tools\Binn\sqlcmd.exe'
$withMssql = ($Track -eq '2012R2' -and -not $SkipMssql)

WStep "0) 前置检查（轨道 $Track / SQL Server $(if ($withMssql) {'启用'} else {'本轨不装'})）"
foreach ($ip in ($vms | ForEach-Object { $_.Ip })) { Check "WinRM $ip" (Test-NetConnection $ip -Port 5985 -WarningAction SilentlyContinue).TcpTestSucceeded }
Check "MySQL zip" (Test-Path $myZip) $myZip
Check "PG zip" (Test-Path $pgZip) $pgZip
Check "VC++ redist" (Test-Path $vcExe) $vcExe
if ($withMssql) { Check "SQL 介质" (Test-Path $sqlMedia) $sqlMedia }
if ($fail) { exit 1 }
$Pw = ConvertTo-SecureString 'HotHA-Lab#2026' -AsPlainText -Force
$Cred = New-Object System.Management.Automation.PSCredential('Administrator', $Pw)

# 来宾侧统一用 .NET ZipFile 解压（2012R2 自带 PS4.0 无 Expand-Archive，.NET 4.8 已装）

foreach ($vm in $vms) {
    if ($ResetDb) {
        WStep "0.5) $($vm.Name)：重置数据面（停引擎/库 → 擦 dbdata/ha-data/节点标记）"
        Invoke-VM $vm.Ip { param($pw)
            Stop-Service HotHA -Force -ErrorAction SilentlyContinue
            Stop-Service MySQLHA -Force -ErrorAction SilentlyContinue
            # PG 可能被引擎托管（Windows 服务停着而 postgres 进程在跑）：按数据目录掐进程
            Get-Process postgres -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            Start-Sleep 3
            Remove-Item -Recurse -Force 'C:\dbdata','C:\ha-data' -ErrorAction SilentlyContinue
            Remove-Item -Force 'C:\ProgramData\HotHA\node-state.json' -ErrorAction SilentlyContinue
            Start-Service HotHA -ErrorAction SilentlyContinue
        } -ArgumentList $DbPwd | Out-Null
    }
    WStep "1) $($vm.Name)：传输介质 + VC++ redist"
    $s = New-PSSession -ComputerName $vm.Ip -Credential $Cred
    Copy-Item $myZip -Destination 'C:\mysql.zip' -ToSession $s -Force
    Copy-Item $pgZip -Destination 'C:\pgzip.zip' -ToSession $s -Force
    Copy-Item $vcExe -Destination 'C:\vc_redist.exe' -ToSession $s -Force
    Invoke-Command $s { Start-Process 'C:\vc_redist.exe' -ArgumentList '/install','/quiet','/norestart' -Wait } | Out-Null
    Remove-Item 'C:\vc_redist.exe' -Force -ErrorAction SilentlyContinue

    WStep "2) $($vm.Name)：MySQL 8 portable（服务 MySQLHA / 3306 / binlog+GTID）"
    Invoke-Command $s { param($zip,$pw,$srvId)
        if (-not (Test-Path 'C:\db\mysql\bin\mysqld.exe')) {
            New-Item -ItemType Directory -Path 'C:\db' -Force | Out-Null
            Add-Type -AssemblyName System.IO.Compression.FileSystem; [System.IO.Compression.ZipFile]::ExtractToDirectory($zip, 'C:\db')
            Move-Item 'C:\db\mysql-8.0.46-winx64' 'C:\db\mysql' -Force
            Remove-Item $zip -Force
        }
        New-Item -ItemType Directory -Path 'C:\dbdata\mysql\data' -Force | Out-Null
        @"
[mysqld]
datadir=C:/dbdata/mysql/data
port=3306
server-id=$srvId
log_bin=mysql-bin
gtid_mode=ON
enforce_gtid_consistency=ON
binlog_format=ROW
[client]
port=3306
"@ | Out-File 'C:\db\mysql\my.ini' -Encoding ascii
        if (-not (Test-Path 'C:\dbdata\mysql\data\mysql')) {
            & 'C:\db\mysql\bin\mysqld.exe' --defaults-file=C:\db\mysql\my.ini --initialize-insecure 2>&1 | Out-Null
        }
        if (-not (Get-Service MySQLHA -ErrorAction SilentlyContinue)) {
            & 'C:\db\mysql\bin\mysqld.exe' --install MySQLHA --defaults-file=C:\db\mysql\my.ini
        }
        Start-Service MySQLHA -ErrorAction SilentlyContinue
        Start-Sleep 3
    } -ArgumentList 'C:\mysql.zip', $DbPwd, $vm.SrvId | Out-Null
    Invoke-Command $s { param($pw)
        # root@'%'：引擎 provider 用 PeerHost+RootPassword 管理对端，必须允许远端 root
        & 'C:\db\mysql\bin\mysql.exe' -uroot -e "ALTER USER 'root'@'localhost' IDENTIFIED BY '$pw'; CREATE USER IF NOT EXISTS 'root'@'%' IDENTIFIED BY '$pw'; GRANT ALL PRIVILEGES ON *.* TO 'root'@'%' WITH GRANT OPTION; FLUSH PRIVILEGES;" 2>&1 | Out-Null
    } -ArgumentList $DbPwd | Out-Null
    $mysqlOk = Invoke-Command $s { param($pw) (& 'C:\db\mysql\bin\mysql.exe' -uroot "-p$pw" -N -B -e 'SELECT 1' 2>$null) } -ArgumentList $DbPwd
    Check "$($vm.Name) MySQLHA 就绪" ("$mysqlOk".Trim() -eq '1')
    $svcM = Invoke-Command $s { Get-Service MySQLHA -ErrorAction SilentlyContinue }
    Check "$($vm.Name) MySQLHA 服务 Running" ($svcM -and $svcM.Status -eq 'Running')

    WStep "3) $($vm.Name)：PostgreSQL portable（服务 pgsqlHA / 5432 / 监听全网卡）"
    Invoke-Command $s { param($zip,$pw,$hbSubnet)
        if (-not (Test-Path 'C:\db\pg\bin\postgres.exe')) {
            New-Item -ItemType Directory -Path 'C:\db' -Force | Out-Null
            Add-Type -AssemblyName System.IO.Compression.FileSystem; [System.IO.Compression.ZipFile]::ExtractToDirectory($zip, 'C:\dbstage') # EDB zip 根目录 pgsql\
            Move-Item 'C:\dbstage\pgsql' 'C:\db\pg' -Force
            Remove-Item 'C:\dbstage' -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item $zip -Force
        }
        $dataDir = 'C:\dbdata\pg\data'
        if (-not (Test-Path (Join-Path $dataDir 'PG_VERSION'))) {
            New-Item -ItemType Directory -Path (Split-Path $dataDir) -Force | Out-Null
            $pw | Out-File 'C:\dbdata\pg\pw.txt' -Encoding ascii
            & 'C:\db\pg\bin\initdb.exe' -D $dataDir -U postgres -A scram-sha-256 --pwfile='C:\dbdata\pg\pw.txt' -E UTF8 2>&1 | Out-Null
            Remove-Item 'C:\dbdata\pg\pw.txt' -Force -ErrorAction SilentlyContinue
        }
        $cfg = Join-Path $dataDir 'postgresql.conf'
        if (-not (Select-String $cfg -Pattern "listen_addresses = '\*'" -Quiet -ErrorAction SilentlyContinue)) {
            Add-Content $cfg "listen_addresses = '*'"
        }
        # wal_log_hints 必须显式 append：initdb 模板里有「#wal_log_hints = off」注释行，
        # 按模式查存在与否会误判已设置（实测：关着跑 → 引擎告警 pg_rewind 不可用、回切退化为重种子）
        if (-not (Select-String $cfg -Pattern '^\s*wal_log_hints\s*=\s*on' -Quiet -ErrorAction SilentlyContinue)) {
            Add-Content $cfg "wal_log_hints = on"
        }
        $hba = Join-Path $dataDir 'pg_hba.conf'
        if (-not (Select-String $hba -Pattern $hbSubnet -Quiet -ErrorAction SilentlyContinue)) {
            Add-Content $hba "host    all             all             $hbSubnet      scram-sha-256"
            Add-Content $hba "host    replication     postgres        $hbSubnet      scram-sha-256"
        }
        if (-not (Get-Service pgsqlHA -ErrorAction SilentlyContinue)) {
            & 'C:\db\pg\bin\pg_ctl.exe' register -N pgsqlHA -D $dataDir
        }
        Restart-Service pgsqlHA -Force -ErrorAction SilentlyContinue
        # 服务起慢（负载/首启 fsync）3s 常不够——轮询 30s（实测 B 侧偶发慢启被固定 sleep 误判 FAIL）
        $pgDeadline = (Get-Date).AddSeconds(30)
        while ((Get-Date) -lt $pgDeadline -and (Get-Service pgsqlHA).Status -ne 'Running') { Start-Sleep 2 }
    } -ArgumentList 'C:\pgzip.zip', $DbPwd, ($hbNet + '0/24') | Out-Null
        $pgOk = Invoke-Command $s { param($pw) $env:PGPASSWORD=$pw; (& 'C:\db\pg\bin\psql.exe' -U postgres -h 127.0.0.1 -tAc 'SELECT 1' 2>$null) } -ArgumentList $DbPwd
        Check "$($vm.Name) pgsqlHA 就绪" ("$pgOk".Trim() -eq '1')
        # 引擎以 standby 角色托管 PG 时会停掉 Windows 服务、自管 postgres 进程（流复制受控重启），
        # 「服务 Running」不是就绪必要条件——以 5432 可查询为准（实测 B 备轨误判 FAIL）
        $svcP = Invoke-Command $s { Get-Service pgsqlHA -ErrorAction SilentlyContinue }
        Check "$($vm.Name) pgsqlHA 进程在位（服务 Running 或引擎托管）" (($svcP -and $svcP.Status -eq 'Running') -or ("$pgOk".Trim() -eq '1'))

    if ($withMssql) {
        WStep "4) $($vm.Name)：SQL Server 2012 SP4 静默安装（默认实例 / sa / TCP1433）"
        Copy-Item $sqlMedia -Destination 'C:\sqlexpr.exe' -ToSession $s -Force
        Invoke-Command $s { param($pw)
            if (-not (Test-Path 'C:\sqlstage\setup.exe')) { Start-Process 'C:\sqlexpr.exe' -ArgumentList '/Q','/X:C:\sqlstage' -Wait }
            Start-Process 'C:\sqlstage\setup.exe' -ArgumentList '/ACTION=Install','/FEATURES=SQLENGINE','/QS','/IACCEPTSQLSERVERLICENSETERMS','/INSTANCENAME=MSSQLSERVER','/SQLSVCACCOUNT=NT Service\MSSQLSERVER','/SQLSYSADMINACCOUNTS=Administrator','/SECURITYMODE=SQL',"/SAPWD=$pw",'/TCPENABLED=1','/INSTALLSQLDATADIR=C:\dbdata\mssql','/SQLTEMPDBDIR=C:\dbdata\mssql\tempdb','/SQLTEMPDBLOGDIR=C:\dbdata\mssql\tempdb','/SQLUSERDBDIR=C:\dbdata\mssql\userdata','/SQLUSERDBLOGDIR=C:\dbdata\mssql\userlog','/BROWSERSVCSTARTUPTYPE=Disabled','/UPDATEENABLED=0' -Wait
        } -ArgumentList $DbPwd | Out-Null
        # 固定 TCP1433：默认实例键名随版本（MSSQL11.MSSQLSERVER 等），几处都试
        Invoke-Command $s {
            foreach ($k in 'HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\MSSQL11.MSSQLSERVER\MSSQLServer\SuperSocketNetLib\Tcp\IPAll',
                           'HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\MSSQLServer\MSSQLServer\SuperSocketNetLib\Tcp\IPAll') {
                if (Test-Path $k) { Set-ItemProperty $k -Name TcpPort -Value '1433'; Set-ItemProperty $k -Name TcpDynamicPorts -Value '' }
            }
            Restart-Service MSSQLSERVER -Force
            Start-Sleep 5
        } | Out-Null
        $sqlOk = Invoke-Command $s { param($p,$pw) (& $p -S 127.0.0.1 -U sa -P $pw -h -1 -Q 'SET NOCOUNT ON; SELECT 1' 2>$null) } -ArgumentList $scPath,$DbPwd
        Check "$($vm.Name) SQL Server 就绪（sa 登录 1433）" ("$sqlOk".Trim() -match '^1')
        $svcS = Invoke-Command $s { Get-Service MSSQLSERVER -ErrorAction SilentlyContinue }
        Check "$($vm.Name) MSSQLSERVER 服务 Running" ($svcS -and $svcS.Status -eq 'Running')
    }
    Remove-PSSession $s
}
Write-Host ''
$dbDesc = if ($withMssql) { '三库' } else { '两库（MySQL+PG）' }
if ($fail -eq 0) { Write-Host "========== 轨道 $Track $dbDesc 部署完成，可跑 e2e-hyperv-matrix.ps1 -Track $Track（DB 断言自动启用） ==========" -f Green; exit 0 }
else { Write-Host "========== 失败 $fail 项 ==========" -f Red; exit 1 }
