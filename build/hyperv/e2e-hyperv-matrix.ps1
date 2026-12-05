# Hyper-V 双 VM 故障注入矩阵（七场景）——前置：build\hyperv\hyperv-provision.ps1 已完成供应。
# 双轨：-Track 2025（HA25-*，biz 50.x/hb 60.x，net10 安装包）/ 2012R2（HA12-*，biz 52.x/hb 62.x，legacy48 部署）。
#       心跳 UDP5390 走 hb 专网，仲裁见证=宿主 vNIC <biz>.1（biz 网关），VIP=<biz>.200@BIZ。
# 场景（注入手段全部 VM/网卡级，等价真实双机）：宕机 Stop-VM / 恢复回切(Manual+failover) / 杀 Agent /
#       断业务网卡 / 断心跳网卡 / 全断网 / 断电 Turn-VM。
# DB 矩阵：默认三库同步 job（MySQL 主从/PG 流复制/SQL Server 日志传送）并入基线与宕机切换断言，
#       数据库由 build\hyperv\hyperv-deploy-db.ps1 部署；未部署库时用 -NoDb 只跑文件矩阵。
# 用法（提权）：powershell -ExecutionPolicy Bypass -File build\hyperv\e2e-hyperv-matrix.ps1 [-Track 2012R2] [-SkipProvisionCheck] [-NoDb]
param([ValidateSet('2025','2012R2')][string]$Track='2025', [switch]$SkipProvisionCheck, [switch]$NoDb)
$ErrorActionPreference = 'Continue'
$fail = 0
function Check($n,$ok,$d=''){ if($ok){Write-Host "[PASS] $n" -f Green}else{Write-Host "[FAIL] $n $d" -f Red;$script:fail++} }
function WStep($m){ Write-Host "`n=== $m ===" -f Cyan }

# 轨道参数化：2025 轨 192.168.50/60 + HA25-*，2012R2 轨 192.168.52/62 + HA12-*
$bizNet = if ($Track -eq '2025') { '192.168.50.' } else { '192.168.52.' }
$hbNet  = if ($Track -eq '2025') { '192.168.60.' } else { '192.168.62.' }
$A_Biz=$bizNet+'11'; $B_Biz=$bizNet+'12'
$A_Hb =$hbNet+'11';  $B_Hb =$hbNet+'12'
$Witness=$bizNet+'1'; $Vip=$bizNet+'200'
$VmA = if ($Track -eq '2025') { 'HA25-A' } else { 'HA12-A' }
$VmB = if ($Track -eq '2025') { 'HA25-B' } else { 'HA12-B' }
$Pw = ConvertTo-SecureString 'HotHA-Lab#2026' -AsPlainText -Force
$Cred = New-Object System.Management.Automation.PSCredential('Administrator', $Pw)
# 两轨统一经 HotHA-Setup 安装（1.3.3 起单包 net48 轨），CLI 路径一致
$CliPath = 'C:\Program Files\HotHA\hotha.exe'
$CfgPath = 'C:\ProgramData\HotHA\cluster.json'
$DataDir = 'C:\ha-data'
# DB 布局（hyperv-deploy-db.ps1 落地）：MySQL/PG portable 在 C:\db\，数据在 C:\dbdata\
$DbPwd  = 'Hotha#2026'
$MySqlBin = 'C:\db\mysql\bin'
$PgBin    = 'C:\db\pg\bin'
# SQL Server 仅 2012R2 轨（SQL2012 SP4）；2025 轨无可用官方介质（Eval CDN 下架+SSEI 静默不可用），不装不测
$Mssql = ($Track -eq '2012R2')
$SqlCmd = 'C:\Program Files\Microsoft SQL Server\110\Tools\Binn\sqlcmd.exe'   # SQL2012 SP4 版本目录

WStep '0) 前置：双 VM WinRM 可达 + HotHA 在位'
if (-not $SkipProvisionCheck) {
    foreach ($ip in $A_Biz,$B_Biz) { Check "WinRM $ip" (Test-NetConnection $ip -Port 5985 -WarningAction SilentlyContinue).TcpTestSucceeded }
}
function Invoke-VM([string]$ip,[scriptblock]$sb,[object[]]$ArgumentList){
    # 必须显式接收并转发 -ArgumentList：简单函数不会把未声明的命名参数传给 Invoke-Command，
    # 来宾 param() 全为 null（Test-Path null / Get-NetIPAddress null——实测首跑即挂在前置）
    Invoke-Command -ComputerName $ip -Credential $Cred -ScriptBlock $sb -ArgumentList $ArgumentList }
$cli = Invoke-VM $A_Biz { param($p) Test-Path $p } -ArgumentList $CliPath
Check "CLI 在位（$CliPath）" ($cli -eq $true)
if ($fail) { exit 1 }

# 引擎配置：心跳走 hb 专网（peerAddress=对端 hb），见证=网关；文件任务双端同路径（source=主侧源，target=备侧落地）。
# DB job 键名对齐各 provider 的 SettingKeys：MySQL PascalCase / PG camelCase / SQL Server PascalCase；
# 复制链路统一走 hb 专网（PeerHost=对端 hb IP），server-id A=1/B=2 两端互补。
function MkCfg([bool]$prefer,[string]$selfName,[string]$selfHb,[string]$peerName,[string]$peerHb,[string]$selfRole){
    $jobs = @(
        @{ id='files1'; kind=2; name='datadir'; enabled=$true
           settings = @{ sourceDir=$DataDir; targetDir=$DataDir; exclude='*.tmp' } }
    )
    if (-not $NoDb) {
        $sid   = if ($selfRole -eq 'A') { '1' } else { '2' }
        $psid  = if ($selfRole -eq 'A') { '2' } else { '1' }
        $jobs += @(
            @{ id='mysql1'; kind=0; name='mysql-repl'; enabled=$true; waitForCatchUpOnFailover=$true
               settings = @{ Host='127.0.0.1'; Port='3306'; PeerHost=$peerHb; PeerPort='3306'
                             User='repl'; Password=$DbPwd; RootPassword=$DbPwd; AdminUser='root'
                             BinDir=$MySqlBin; ServerId=$sid; PeerServerId=$psid; Databases='hotdb' } }
            @{ id='pg1'; kind=3; name='pg-stream'; enabled=$true; waitForCatchUpOnFailover=$true
               settings = @{ host='127.0.0.1'; port='5432'; peerHost=$peerHb; peerPort='5432'
                             user='postgres'; password=$DbPwd
                             binDir=$PgBin; dataDir='C:\dbdata\pg\data'; slotName='hotha_slot' } }
        )
        if ($Mssql) {
            $jobs += @{ id='mssql1'; kind=1; name='mssql-logship'; enabled=$true; waitForCatchUpOnFailover=$true
                        settings = @{ Database='hotdb'; Instance='MSSQLSERVER'; SaPassword=$DbPwd
                                      PeerHost=$peerHb; BackupDir='C:\dbdata\mssqlbak' } }
        }
    }
    [ordered]@{
        version=1; name='vm-matrix'; preferPrimary=$prefer
        self  = @{ name=$selfName; peerAddress=$peerHb; localAddress=$selfHb }
        peer  = @{ name=$peerName; peerAddress=$peerHb }
        heartbeat = @{ intervalMs=1000; deadThreshold=5; port=5390; peerPort=$null
                       witnessAddress=$Witness; failOnHeartbeatOnly=$false }
        vip = @{ ip=$Vip; prefixLength=24; adapterName='BIZ'; gratuitousArpCount=3 }
        failback = @{ policy='Manual' }
        guardedServices = @()
        syncJobs = $jobs
    } | ConvertTo-Json -Depth 6
}
function Reset-Cluster([bool]$aPrefer){
    # 第一遍：只写配置（不重启）——重启必须在 Token 同步之后统一做。
    # 实测教训：cluster.json 不携带 Token，各节点 token.txt 由引擎独立随机生成 →
    # 两节点 Token 不一致 → 心跳 HMAC 互拒（双方各自「从未收到心跳」→A 单机成主/B 待命）
    # 且种子推送 401（POST mkdir Unauthorized）→ 同步链路全灭。配对语义=生产向导的
    # 「导出对端配置文件」（文件携带 Token），此处等价于把 A 的 token.txt 复制到 B。
    foreach ($vm in @{ip=$A_Biz;cfg=(MkCfg $aPrefer $VmA $A_Hb $VmB $B_Hb 'A')},
                     @{ip=$B_Biz;cfg=(MkCfg (-not $aPrefer) $VmB $B_Hb $VmA $A_Hb 'B')}) {
        Invoke-VM $vm.ip { param($cfg,$path,$dir)
            if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
            [IO.File]::WriteAllText($path, $cfg)
        } -ArgumentList $vm.cfg,$CfgPath,$DataDir
    }
    $tok = Invoke-VM $A_Biz { $t = "$env:ProgramData\HotHA\token.txt"; if (Test-Path $t) { (Get-Content $t -Raw).Trim() } }
    if ($tok) {
        Invoke-VM $B_Biz { param($t) Set-Content "$env:ProgramData\HotHA\token.txt" $t -NoNewline -Encoding Ascii } -ArgumentList $tok
    }
    foreach ($ip in $A_Biz,$B_Biz) {
        # Restart-Service -Force 不等老进程真正退出（实测 UDP 5390 套接字可残留 ~20-30s，
        # 新进程引擎绑端口失败、曾致整轮 B 无接管）。先停服务→等进程退出→强杀残留→再启动
        Invoke-VM $ip {
            Stop-Service HotHA -Force -ErrorAction SilentlyContinue
            $deadline = (Get-Date).AddSeconds(30)
            while ((Get-Process Ha.Agent -ErrorAction SilentlyContinue) -and ((Get-Date) -lt $deadline)) { Start-Sleep 1 }
            Get-Process Ha.Agent -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            Start-Sleep 2
            Start-Service HotHA
        }
    }
    Start-Sleep 8
}
# 每轮矩阵开始时快照双 VM 日志行数，Get-Logs 只读本轮增量——日志文件按天累计，
# 上一轮的「故障切换完成」等字样会污染本轮断言（实测假阳性：切换失败但断言过）
$script:logBase = @{}
function Snap-Logs {
    foreach ($ip in $A_Biz,$B_Biz) {
        try { $script:logBase[$ip] = [int](Invoke-VM $ip { param($dir)
            $f = Join-Path $dir "logs\hotha-$(Get-Date -Format yyyyMMdd).log"
            if (Test-Path $f) { @(Get-Content $f -Encoding UTF8).Count } else { 0 } } -ArgumentList 'C:\ProgramData\HotHA') } catch { $script:logBase[$ip] = 0 }
    }
}
function Get-Logs([string]$ip){
    # 注意参数模式坑：-ArgumentList 里裸写 [int]$x 会被当成字符串字面量（argument mode 解析），
    # 必须先在表达式环境算好再传（实测 Skip 收到 "[int]Hashtable[...]" 直接炸）。
    # 另：PS 5.1 的 Hashtable 无 TryGetValue（那是 Dictionary 方法），用 ContainsKey 取
    $skip = 0; if ($script:logBase.ContainsKey($ip)) { $skip = [int]$script:logBase[$ip] }
    Invoke-VM $ip { param($dir,$skip)
        $f = Join-Path $dir "logs\hotha-$(Get-Date -Format yyyyMMdd).log"
        if (Test-Path $f) { Get-Content $f -Encoding UTF8 | Select-Object -Skip $skip } else { @() }
    } -ArgumentList 'C:\ProgramData\HotHA', $skip }
function VipHolder(){ # 返回 'A'/'B'/'-'（轮询双 VM 本机地址表）
    $onA = $false; $onB = $false
    try { $onA = Invoke-VM $A_Biz { param($vip) [bool](Get-NetIPAddress -IPAddress $vip -ErrorAction SilentlyContinue) } -ArgumentList $Vip } catch {}
    try { $onB = Invoke-VM $B_Biz { param($vip) [bool](Get-NetIPAddress -IPAddress $vip -ErrorAction SilentlyContinue) } -ArgumentList $Vip } catch {}
    if ($onA -and -not $onB) { 'A' } elseif ($onB -and -not $onA) { 'B' } elseif ($onA -and $onB) { 'AB' } else { '-' }
}
function Wait-Vip([string]$who,[int]$seconds){ # 返回耗时（秒）；超时 -1
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $seconds) {
        if ((VipHolder) -eq $who) { return [int]$sw.Elapsed.TotalSeconds }
        Start-Sleep 2
    }
    -1
}
function Failover([string]$ip){
    # CLI 输出必须带回（实测教训：Out-Null 吞掉拒因后，场景 3 failover 静默失败无从定位——
    # 引擎可能以「副本未就绪/对端不在线」拒绝，断言只看到超时）
    $out = Invoke-VM $ip { param($p) (& $p failover --yes 2>&1 | Out-String).Trim() } -ArgumentList $CliPath
    Write-Host "  failover@${ip}: $out" -f DarkGray
    $out
}
# 计划内回切的前置：备侧副本真实挂载（MySQL REPLICA STATUS 有行 + PG streaming）——
# 接管守卫会阻断未就绪备机（数据保护，正确行为），操作语义上等价于运维「等同步好了再切」。
# 分项探测：失败时在断言明细里指明 mysql/PG 哪侧未就绪（实测教训：合二为一的 FAIL 无法定位）；
# 窗口 6 分钟：VM 启动 90s+协商+B 侧 60s reconcile 节拍+basebackup ~40s+恢复 ~40s 全链在内
function Wait-ReplicaReady([string]$ip,[int]$minutes=6){
    $sw=[Diagnostics.Stopwatch]::StartNew(); $ok=$false; $detail=''
    do {
        Start-Sleep 10
        $detail = Invoke-VM $ip { param($my,$pg,$pw)
            $m = (@(& "$my\mysql.exe" -uroot "-p$pw" -N -B -e "SHOW REPLICA STATUS" 2>$null | Where-Object { $_ -match '\S' }) -join '').Length -gt 0
            $env:PGPASSWORD=$pw
            $p = (& "$pg\psql.exe" -U postgres -h 127.0.0.1 -tAc "SELECT pg_is_in_recovery() AND EXISTS(SELECT 1 FROM pg_stat_wal_receiver WHERE status='streaming')" 2>$null)
            $mm = if ($m) {'mysql=ok'} else {'mysql=未挂载'}
            $pp = if ("$p".Trim() -eq 't') {'pg=streaming'} else {'pg=未流复制'}
            if ($m -and ("$p".Trim() -eq 't')) { 'OK' } else { "$mm $pp" }
        } -ArgumentList $MySqlBin,$PgBin,$DbPwd
        $ok = "$detail".Trim() -eq 'OK'
    } until ($ok -or $sw.Elapsed.TotalMinutes -gt $minutes)
    if (-not $ok) { Write-Host "  副本就绪超时（$minutes 分钟）：$detail" -f Yellow }
    $ok
}
# VipHolder 返回 'A'/'B'，转 Hyper-V VM 名（旧版把 'A' 直接传 -VMName，实跑必挂）
function VmOf([string]$who){ if ($who -eq 'A') { $VmA } elseif ($who -eq 'B') { $VmB } else { $null } }

# ---- DB 辅助（MySQL/PG/SQL Server 三库 seed 与行数查询；-NoDb 时跳过）----
function DbSeed([string]$ip){ # 在主侧建 hotdb.t1 并写入 seed 行（初始建库建表随引擎复制链路自动到备侧）
    Invoke-VM $ip { param($my,$pg,$sc,$pw,$ms)
        & "$my\mysql.exe" -uroot "-p$pw" -e "CREATE DATABASE IF NOT EXISTS hotdb; CREATE TABLE IF NOT EXISTS hotdb.t1(id INT AUTO_INCREMENT PRIMARY KEY, v VARCHAR(64)); INSERT INTO hotdb.t1(v) VALUES ('seed-1'),('seed-2'),('seed-3');" 2>&1 | Out-Null
        $env:PGPASSWORD=$pw
        $has = (& "$pg\psql.exe" -U postgres -h 127.0.0.1 -tAc "SELECT 1 FROM pg_database WHERE datname='hotdb'" 2>$null)
        if (-not "$has".Trim()) { & "$pg\psql.exe" -U postgres -h 127.0.0.1 -c "CREATE DATABASE hotdb" 2>&1 | Out-Null }
        & "$pg\psql.exe" -U postgres -h 127.0.0.1 -d hotdb -c "CREATE TABLE IF NOT EXISTS t1(id SERIAL PRIMARY KEY, v TEXT); INSERT INTO t1(v) VALUES ('seed-1'),('seed-2'),('seed-3');" 2>&1 | Out-Null
        if ($ms) { & $sc -C -S 127.0.0.1 -U sa -P $pw -W -b -Q "IF DB_ID('hotdb') IS NULL CREATE DATABASE hotdb; IF OBJECT_ID('hotdb.dbo.t1') IS NULL CREATE TABLE hotdb.dbo.t1(id INT IDENTITY PRIMARY KEY, v NVARCHAR(64)); INSERT INTO hotdb.dbo.t1(v) VALUES(N'seed-1'),(N'seed-2'),(N'seed-3');" 2>&1 | Out-Null }
    } -ArgumentList $MySqlBin,$PgBin,$SqlCmd,$DbPwd,$Mssql
}
function DbCounts([string]$ip){ # 返回 @{mysql=<n>; pg=<n>; mssql=<n>}，任一库不可达为 -1（2025 轨无 mssql 键）
    Invoke-VM $ip { param($my,$pg,$sc,$pw,$ms)
        $r = @{}
        $m = (& "$my\mysql.exe" -uroot "-p$pw" -N -B -e "SELECT COUNT(*) FROM hotdb.t1" 2>$null); $r.mysql  = if ($m -match '^\d+$') { [int]$m } else { -1 }
        $env:PGPASSWORD=$pw
        $p = (& "$pg\psql.exe" -U postgres -h 127.0.0.1 -d hotdb -tAc "SELECT COUNT(*) FROM t1" 2>$null); $r.pg = if ("$p".Trim() -match '^\d+$') { [int]"$p".Trim() } else { -1 }
        if ($ms) { $s = (& $sc -C -S 127.0.0.1 -U sa -P $pw -W -h -1 -Q "SET NOCOUNT ON; SELECT COUNT(*) FROM hotdb.dbo.t1" 2>$null); $s = "$s".Trim(); $r.mssql = if ($s -match '^\d+$') { [int]$s } else { -1 } }
        $r
    } -ArgumentList $MySqlBin,$PgBin,$SqlCmd,$DbPwd
}

# ---------------- 场景矩阵 ----------------
WStep '1) 基线：A 主 B 备 + 50 文件同步 + VIP@A'
Stop-VM -Name $VmA,$VmB -Force -ErrorAction SilentlyContinue; Start-Sleep 3; Start-VM -Name $VmA,$VmB
# 双 VM 冷启后先等 WinRM（Reset-Cluster 要经它写配置/重启服务），再下发集群配置：
# provision 只装服务不建集群（cluster.json 不存在 → 引擎待配对态、无 VIP、无 ha-data 目录——
# 首轮 40 分钟空跑全超时的根因：Reset-Cluster 曾定义未调用）
$deadline=(Get-Date).AddMinutes(6); do { Start-Sleep 10
    $wa=(Test-NetConnection $A_Biz -Port 5985 -WarningAction SilentlyContinue).TcpTestSucceeded
    $wb=(Test-NetConnection $B_Biz -Port 5985 -WarningAction SilentlyContinue).TcpTestSucceeded
} until (($wa -and $wb) -or ((Get-Date) -gt $deadline))
Check '双 VM WinRM 就绪（重boot 后）' ($wa -and $wb)
Snap-Logs   # 本轮日志基线（此后 Get-Logs 只读增量，断言不受历史轮次污染）
Reset-Cluster $true
$deadline=(Get-Date).AddMinutes(10); do { Start-Sleep 15; $h=VipHolder } until ($h -eq 'A' -or (Get-Date) -gt $deadline)
Check '基线 VIP@A（A 主）' ($h -eq 'A') "holder=$h"
Invoke-VM $A_Biz { param($d) 1..50 | ForEach-Object { Set-Content (Join-Path $d "f$_.txt") "v$_" -Encoding UTF8 } } -ArgumentList $DataDir | Out-Null
$sw=[Diagnostics.Stopwatch]::StartNew(); do { Start-Sleep 5; $n = Invoke-VM $B_Biz { param($d) @(Get-ChildItem $d -Filter *.txt -ErrorAction SilentlyContinue).Count } -ArgumentList $DataDir } until ($n -ge 50 -or $sw.Elapsed.TotalMinutes -gt 5)
Check '基线 50 文件同步到 B' ($n -ge 50) "count=$n"
if (-not $NoDb) {
    DbSeed $A_Biz
    # 复制链路建立有先后（dump/basebackup/备份种子），轮询 B 侧三库行数都≥3（上限 8 分钟）
    $sw2=[Diagnostics.Stopwatch]::StartNew(); $c = $null
    do { Start-Sleep 20; try { $c = DbCounts $B_Biz } catch { $c = $null } }
    until (($c -and $c.mysql -ge 3 -and $c.pg -ge 3 -and (-not $Mssql -or $c.mssql -ge 3)) -or $sw2.Elapsed.TotalMinutes -gt 8)
    Check "基线 DB 同步到 B（MySQL/PG$(if ($Mssql) {'/MSSQL'}) 各≥3 行）" ($c -and $c.mysql -ge 3 -and $c.pg -ge 3 -and (-not $Mssql -or $c.mssql -ge 3)) "mysql=$($c.mysql) pg=$($c.pg) mssql=$($c.mssql)"
}

WStep '2) 宕机（Stop-VM A 优雅关机）→ B 见证确认接管（计时）'
Stop-VM -Name $VmA
$t1 = Wait-Vip 'B' 120
if ($t1 -lt 0) {
    # 切换失败现场诊断信息采集（连通性三要素 + 引擎最近判定），供根因定位（见证路径曾出现窗口性失效）
    Write-Host '  [诊断] B→见证/对端/宿主连通性与引擎最近日志：' -f Yellow
    Invoke-VM $B_Biz { param($w,$pA,$pB)
        "witness: " + ((ping -n 2 -w 1000 $w | Select-String 'Reply|Lost|timed') -join ' | ')
        "peerA:   " + ((ping -n 2 -w 1000 $pA | Select-String 'Reply|Lost|timed') -join ' | ')
        $f = "C:\ProgramData\HotHA\logs\hotha-$(Get-Date -Format yyyyMMdd).log"
        if (Test-Path $f) { Get-Content $f -Encoding UTF8 -Tail 12 }
    } -ArgumentList $Witness,$A_Hb,$B_Hb | ForEach-Object { Write-Host "    $_" -f DarkGray }
}
Check '宕机后 B 持 VIP' ($t1 -ge 0) "未在120s内漂移"
Write-Host ("  切换耗时 ~{0}s（心跳判死 5×1s + 见证确认 3×探测）" -f $t1) -f DarkGray
$logsB = Get-Logs $B_Biz
Check 'B 日志含「故障切换完成」' (@($logsB | Where-Object { $_ -match '故障切换完成' }).Count -gt 0)
$nB = Invoke-VM $B_Biz { param($d) @(Get-ChildItem $d -Filter *.txt -ErrorAction SilentlyContinue).Count } -ArgumentList $DataDir
Check '数据在 B 完整（≥50）' ($nB -ge 50) "count=$nB"
if (-not $NoDb) {
    Start-Sleep 10   # waitForCatchUpOnFailover 接管前追平窗口
    try { $cd = DbCounts $B_Biz } catch { $cd = $null }
    Check "DB 数据在 B 完整（接管侧$(if ($Mssql) {'三库'} else {'两库'}) 各≥3 行）" ($cd -and $cd.mysql -ge 3 -and $cd.pg -ge 3 -and (-not $Mssql -or $cd.mssql -ge 3)) "mysql=$($cd.mysql) pg=$($cd.pg) mssql=$($cd.mssql)"
}

WStep '3) 主机恢复：A 上线=备位（Manual 不自动回切）→ 手动 failover 回切 A'
Start-VM -Name $VmA
Start-Sleep 30
$h = VipHolder
Check 'A 恢复后不自动回切（VIP 仍@B）' ($h -eq 'B') "holder=$h"
Check 'A 重加入副本就绪（MySQL 挂载+PG streaming）' (Wait-ReplicaReady $A_Biz)
Failover $B_Biz | Out-Null
$t2 = Wait-Vip 'A' 180
Check '手动 failover 回切 A（计时）' ($t2 -ge 0)
$logsA = Get-Logs $A_Biz
Check 'A 日志含「故障切换完成」' (@($logsA | Where-Object { $_ -match '故障切换完成' }).Count -gt 0)

WStep '4) 杀 Agent（A 主）：OS 存活 ping 通 → 防脑裂不自动接管 → 人工 failover'
$before = @((Get-Logs $B_Biz) | Where-Object { $_ -match '故障切换完成' }).Count
Invoke-VM $A_Biz { Stop-Service HotHA -Force; Get-Process Ha.Agent -ErrorAction SilentlyContinue | Stop-Process -Force } | Out-Null
Start-Sleep 15
$h = VipHolder
Check 'Agent 挂死后 B 不自动接管（VIP 仍@A，防脑裂）' ($h -eq 'A') "holder=$h"
$logsB2 = Get-Logs $B_Biz
Check 'B 日志「仍 ping 通/暂不接管」留痕' (@($logsB2 | Where-Object { $_ -match '仍 ping 通|暂不接管|仅 Agent' }).Count -gt 0)
Invoke-VM $A_Biz { Start-Service HotHA } | Out-Null
Start-Sleep 10
Failover $A_Biz | Out-Null
$t3 = Wait-Vip 'B' 120
Check '人工 failover 后 B 接管' ($t3 -ge 0)

WStep '5) 断业务网卡（B 主，BIZ NIC）：活动网卡故障检测 → B 让位，A 接管'
# 修复前此处断言「业务网断不误切」——与预期行为相反（心跳走 HB 独立网卡时主 BIZ 断
# 业务中断却无人切换）。修复后引擎检测持有 VIP 网卡状态（NicErrorDelayMs 默认 0）：
# 持续 down → 让位（停服务/解绑 VIP）→ A 凭双备收敛接管（心跳仍在线，走不到判死路径）
Get-VMNetworkAdapter -VMName $VmB | Where-Object Name -eq 'BIZ' | Disable-VMNetworkAdapter
$t5 = Wait-Vip 'A' 120
Check '主节点活动业务网卡断后 A 接管（NicError 让位→双备收敛）' ($t5 -ge 0)
$logsB5 = Get-Logs $B_Biz
Check 'B 日志留痕网卡故障让位（活动网卡故障/NicError）' (@($logsB5 | Where-Object { $_ -match '活动网卡故障|让位' }).Count -gt 0)
$logsA5 = Get-Logs $A_Biz
Check 'A 日志留痕双备收敛接管' (@($logsA5 | Where-Object { $_ -match '双备收敛' }).Count -gt 0)
Get-VMNetworkAdapter -VMName $VmB | Where-Object Name -eq 'BIZ' | Enable-VMNetworkAdapter
Start-Sleep 10
# 恢复 BIZ 后手动倒换回 B：既验证「网卡故障让位后可手动恢复」（自动回切被阻断防振荡），
# 也为步骤 6 恢复「B 主」前提（步骤 6 断 B 心跳网卡检验的是主侧失联的接管路径）
Failover $A_Biz | Out-Null
$t5b = Wait-Vip 'B' 120
Check '网卡恢复后手动倒换回 B（自动回切被 NicError 让位阻断，手动不受限）' ($t5b -ge 0)

WStep '6) 断心跳网卡（B 主，HB NIC）：A 视角心跳+对端判定全失联+见证通 → 接管；双主仲裁收敛记录'
Get-VMNetworkAdapter -VMName $VmB | Where-Object Name -eq 'HB' | Disable-VMNetworkAdapter
$t4 = Wait-Vip 'A' 180
Check '心跳网断后 A 接管（见证确认路径）' ($t4 -ge 0)
Start-Sleep 20   # 双主窗口观察：B 仍活、仍认为自己是主（心跳收不到 A 的）
$logsA3 = Get-Logs $A_Biz
Check 'A 日志留痕接管原因（对端死亡判定/见证确认）' (@($logsA3 | Where-Object { $_ -match '对端死亡判定|见证|接管' }).Count -gt 0)
Get-VMNetworkAdapter -VMName $VmB | Where-Object Name -eq 'HB' | Enable-VMNetworkAdapter
Start-Sleep 20
$h = VipHolder
Check '心跳恢复后仲裁收敛为单主（VIP 单点）' ($h -eq 'A' -or $h -eq 'B') "holder=$h"
$logsB3 = Get-Logs $B_Biz
Check '双主仲裁留痕（至少一方日志「双主冲突」）' ((@($logsA3 | Where-Object { $_ -match '双主冲突' }).Count + @($logsB3 | Where-Object { $_ -match '双主冲突' }).Count) -gt 0)

WStep '7) 全断网（当前主全部 NIC）：对端彻底失联+见证通 → 接管 → 恢复收敛'
$main = VipHolder
$other = if ($main -eq 'A') { $VmB } else { $VmA }
Get-VMNetworkAdapter -VMName (VmOf $main) | Disable-VMNetworkAdapter
$target = if ($main -eq 'A') { 'B' } else { 'A' }
$t5 = Wait-Vip $target 180
Check "全断网后 $target 接管" ($t5 -ge 0)
Get-VMNetworkAdapter -VMName (VmOf $main) | Enable-VMNetworkAdapter
Start-Sleep 25
Check '恢复后无永久双主（VIP 单点）' ((VipHolder) -in 'A','B')

WStep '8) 断电（Turn-VM 当前主，对比优雅关机）'
$main = VipHolder
$target = if ($main -eq 'A') { 'B' } else { 'A' }
Stop-VM -Name (VmOf $main) -TurnOff
$t6 = Wait-Vip $target 180
Check "断电后 $target 接管（计时）" ($t6 -ge 0)
Write-Host ("  断电切换 ~{0}s vs 宕机(优雅) ~{1}s" -f $t6,$t1) -f DarkGray

Write-Host ''
if ($fail -eq 0) { Write-Host '========== Hyper-V 双 VM 矩阵：全部通过 ==========' -f Green; exit 0 }
else { Write-Host "========== 失败 $fail 项 ==========" -f Red; exit 1 }
