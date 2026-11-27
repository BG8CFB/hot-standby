# HotHA SQL Server Tier-A 真实链路验证（Docker 双容器，对齐 Provider 的托管日志传送路线）
# 验证：FULL 恢复模式 → 种子 BACKUP/RESTORE(WITH NORECOVERY,REPLACE,MOVE) → 日志链 RESTORE LOG
#       → 4326 重复应用幂等（Provider 跳过机制）→ WITH RECOVERY 接管 → 数据一致
#       → 尾日志 WITH NORECOVERY,NO_TRUNCATE（受控降级语义：旧主 RESTORING 防双写）
# 文件搬运用 docker cp（模拟 Provider 的跨节点 Transfer 通道）
# 用法：powershell -File build\dbtest\dbtest-mssql-docker.ps1 -Year 2022   （或 2019）
param([Parameter(Mandatory = $true)][ValidateSet('2019', '2022')][string]$Year)
$ErrorActionPreference = 'Continue'
$s = "mssql$Year"; $a = "hotha-$s-a"; $b = "hotha-$s-b"
$sapass = 'HotHA-Test-2026!'
# sqlcmd 路径不按年份假设：新版 2019-latest 同样可能只带 mssql-tools18，双路径探测（顺带兼作就绪等待）
$sqlcmd = ''
$probeDeadline = (Get-Date).AddSeconds(120)
while ((Get-Date) -lt $probeDeadline -and -not $sqlcmd) {
    foreach ($p in @('/opt/mssql-tools18/bin/sqlcmd', '/opt/mssql-tools/bin/sqlcmd')) {
        docker exec $a $p -S localhost -U sa -P $sapass -C -l 5 -h -1 -Q 'SELECT 1' 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) { $sqlcmd = $p; break }
    }
    if (-not $sqlcmd) { Start-Sleep 3 }
}
if (-not $sqlcmd) { Write-Host "实例 A 在 120s 内未就绪（mssql-tools/mssql-tools18 双路径探测均失败）" -ForegroundColor Red; exit 1 }
Write-Host "sqlcmd 路径: $sqlcmd" -ForegroundColor DarkGray
$bkdir = '/var/opt/mssql/backup'
$tmp = Join-Path $env:TEMP "hotha-mssql-$Year"
$failCount = 0
function Check($name, $ok, $detail = '') {
    if ($ok) { Write-Host "[PASS] $name" -ForegroundColor Green }
    else { Write-Host "[FAIL] $name $detail" -ForegroundColor Red; $script:failCount++ }
}
# -h -1 无表头 -W 去尾空格 -s"|" 列分隔（便于解析）；-l 连接超时；-b SQL 批处理报错时退出码非 0（否则报错也返回 0，检查形同虚设）
function Q([string]$c, [string]$sql) {
    docker exec $c $sqlcmd -S localhost -U sa -P $sapass -C -h -1 -W -s"|" -l 10 -b -Q $sql 2>$null
}
# 带错误号检测：stdout+stderr 合并取回（PS 的 2>&1 1>$null 会把合并流全丢，不能那样写）
function QErr([string]$c, [string]$sql) {
    $all = docker exec $c $sqlcmd -S localhost -U sa -P $sapass -C -h -1 -W -s"|" -l 10 -Q $sql 2>&1 | Out-String
    return "$all"
}

Write-Host "=== SQL Server $Year Docker 日志传送链路真实验证 $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') ===" -ForegroundColor Cyan

$ver = (Q $a "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128))" | Where-Object { $_ -match '\d+\.\d+' } | Select-Object -First 1)
Write-Host "A ProductVersion: $ver"
Check '实例 A 在线' ($null -ne $ver -and $ver -match '\d+')
Check '实例 B 在线' ((Q $b 'SELECT 1') -match '1')

# 0) 状态复位（幂等重跑：RESTORING 的库先 RECOVERY 解锁再 DROP）；$tmp 清空重建，杜绝上一轮残留 .trn 混入链路
if (Test-Path $tmp) { Remove-Item -Recurse -Force $tmp }
New-Item -ItemType Directory -Force -Path $tmp | Out-Null
foreach ($c in $a, $b) {
    docker exec $c mkdir -p $bkdir
    docker exec $c sh -c "rm -f $bkdir/*.trn $bkdir/*.bak"
    $state = Q $c "SELECT state_desc FROM sys.databases WHERE name='hotha_demo'" | Where-Object { $_ -match '^[A-Z]+$' } | Select-Object -First 1
    if ($state -eq 'RESTORING') { Q $c "RESTORE DATABASE hotha_demo WITH RECOVERY" | Out-Null; Start-Sleep 1 }
    $exists = Q $c "SELECT COUNT(*) FROM sys.databases WHERE name='hotha_demo'" | Where-Object { $_ -match '^\d+$' }
    if ($exists -eq '1') { Q $c 'DROP DATABASE hotha_demo' | Out-Null }
}

# 1) A：建库（FULL）+ 种子数据 + 全量备份
Q $a 'CREATE DATABASE hotha_demo' | Out-Null
$deadline = (Get-Date).AddSeconds(30)
while ((Get-Date) -lt $deadline) {
    $st = Q $a "SELECT state_desc FROM sys.databases WHERE name='hotha_demo'" | Where-Object { $_ -eq 'ONLINE' } | Select-Object -First 1
    if ($st -eq 'ONLINE') { break }
    Start-Sleep 1
}
Q $a 'ALTER DATABASE hotha_demo SET RECOVERY FULL' | Out-Null
Q $a "CREATE TABLE hotha_demo.dbo.orders(id INT IDENTITY PRIMARY KEY, item NVARCHAR(100), ts DATETIME2 DEFAULT SYSDATETIME())" | Out-Null
Q $a "INSERT INTO hotha_demo.dbo.orders(item) VALUES(N'seed-1'),(N'seed-2')" | Out-Null
$bk = Q $a "BACKUP DATABASE hotha_demo TO DISK='$bkdir/seed.bak' WITH INIT, CHECKSUM, COMPRESSION"
if ($LASTEXITCODE -ne 0) { $bk = Q $a "BACKUP DATABASE hotha_demo TO DISK='$bkdir/seed.bak' WITH INIT, CHECKSUM" }
Check 'A 全量种子备份成功' ($LASTEXITCODE -eq 0)
$model = Q $a "SELECT recovery_model_desc FROM sys.databases WHERE name='hotha_demo'" | Where-Object { $_ -match 'FULL' } | Select-Object -First 1
Check 'A 恢复模式=FULL' ($model -eq 'FULL')

# 2) 种子搬运 + B 恢复（FILELISTONLY → MOVE 重定位 → NORECOVERY,REPLACE）
docker cp "${a}:$bkdir/seed.bak" "$tmp/seed.bak" 2>$null | Out-Null
docker cp "$tmp/seed.bak" "${b}:$bkdir/seed.bak" 2>$null | Out-Null
Check '种子文件已推送到 B' ($LASTEXITCODE -eq 0)
$fl = Q $b "RESTORE FILELISTONLY FROM DISK='$bkdir/seed.bak'" | Where-Object { $_ -match '\|D\||\|L\|' }
$idxD = 0; $idxL = 0; $moves = @()
foreach ($row in $fl) {
    $t = $row -split '\|'
    if ($t.Count -lt 3) { continue }
    $logical = $t[0]; $type = $t[2]
    if ($type -eq 'D') { $idxD++; $suffix = if ($idxD -gt 1) { $idxD } else { '' }; $moves += "MOVE '$logical' TO '/var/opt/mssql/data/hotha_demo$suffix.mdf'" }
    elseif ($type -eq 'L') { $idxL++; $suffix = if ($idxL -gt 1) { $idxL } else { '' }; $moves += "MOVE '$logical' TO '/var/opt/mssql/data/hotha_demo_log$suffix.ldf'" }
}
Check 'FILELISTONLY 解析出数据/日志文件' ($moves.Count -ge 2)
$restoreSql = "RESTORE DATABASE hotha_demo FROM DISK='$bkdir/seed.bak' WITH NORECOVERY, REPLACE, " + ($moves -join ', ')
$r = Q $b $restoreSql
$bState = Q $b "SELECT state_desc FROM sys.databases WHERE name='hotha_demo'" | Where-Object { $_ -match '^[A-Z]+$' } | Select-Object -First 1
Check 'B 种子恢复为 NORECOVERY（RESTORING）' ($bState -eq 'RESTORING')

# 3) 日志链：A 写入 → BACKUP LOG → 搬运 → B RESTORE LOG（逐步校验退出码，任何一步失败即报失败点）
function Ship-Log([string]$name) {
    Q $a "INSERT INTO hotha_demo.dbo.orders(item) VALUES(N'$name')" | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Host "  Ship-Log $name 失败于：A 写入" -ForegroundColor Yellow; return $false }
    Q $a "BACKUP LOG hotha_demo TO DISK='$bkdir/$name.trn' WITH INIT, CHECKSUM" | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Host "  Ship-Log $name 失败于：A BACKUP LOG" -ForegroundColor Yellow; return $false }
    docker cp "${a}:$bkdir/$name.trn" "$tmp/$name.trn" 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Host "  Ship-Log $name 失败于：docker cp A→宿主" -ForegroundColor Yellow; return $false }
    docker cp "$tmp/$name.trn" "${b}:$bkdir/$name.trn" 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Host "  Ship-Log $name 失败于：docker cp 宿主→B" -ForegroundColor Yellow; return $false }
    $r = Q $b "RESTORE LOG hotha_demo FROM DISK='$bkdir/$name.trn' WITH NORECOVERY"
    if ($LASTEXITCODE -ne 0) { Write-Host "  Ship-Log $name 失败于：B RESTORE LOG，输出：$($r -join ' ')" -ForegroundColor Yellow; return $false }
    return $true
}
Check '日志链 t1 备份→推送→重放' (Ship-Log 't1-before-marker')
Check '日志链 t2 备份→推送→重放' (Ship-Log 't2-before-marker')

# 4) 4326 幂等：重复重放已应用过的 t1 → 真实引擎应报 4326（Provider 的跳过分支建立在真实行为上）
$null = Q $a "INSERT INTO hotha_demo.dbo.orders(item) VALUES(N'no-op')" 2>$null # 保证时间推移
$dupErr = QErr $b "RESTORE LOG hotha_demo FROM DISK='$bkdir/t1-before-marker.trn' WITH NORECOVERY"
Check '重复应用返回 4326（Provider 幂等跳过的引擎依据）' ($dupErr -match '4326') "错误摘要: $($dupErr -replace '\s+',' ' | ForEach-Object { $_.Substring(0, [Math]::Min(120, $_.Length)) })"

# 5) 尾日志受控降级语义（对齐 Provider DemoteAsync 顺序：先取尾日志、推到 B、B 补齐后才能 RECOVERY）
#    顺序铁律：WITH RECOVERY 会关闭 B 的恢复链——尾日志必须在此之前应用，否则 RESTORE LOG 必败
Q $a "INSERT INTO hotha_demo.dbo.orders(item) VALUES(N'tail-final-marker')" | Out-Null
$countBeforeTail = Q $a 'SELECT COUNT(*) FROM hotha_demo.dbo.orders' | Where-Object { $_ -match '^\d+$' }
Q $a "BACKUP LOG hotha_demo TO DISK='$bkdir/tail.trn' WITH INIT, NORECOVERY, NO_TRUNCATE" | Out-Null
$tailOk = ($LASTEXITCODE -eq 0)
docker cp "${a}:$bkdir/tail.trn" "$tmp/tail.trn" 2>$null | Out-Null
docker cp "$tmp/tail.trn" "${b}:$bkdir/tail.trn" 2>$null | Out-Null
Q $b "RESTORE LOG hotha_demo FROM DISK='$bkdir/tail.trn' WITH NORECOVERY" | Out-Null
$aState = Q $a "SELECT state_desc FROM sys.databases WHERE name='hotha_demo'" | Where-Object { $_ -match '^[A-Z]+$' } | Select-Object -First 1
Check '尾日志取走后 A=RESTORING（NORECOVERY 防双写）' ($tailOk -and $aState -eq 'RESTORING')

# 6) 接管：所有日志（含尾日志）补齐后才 WITH RECOVERY → 数据一致
Q $b 'RESTORE DATABASE hotha_demo WITH RECOVERY' | Out-Null
Start-Sleep 2
$countB = Q $b 'SELECT COUNT(*) FROM hotha_demo.dbo.orders' | Where-Object { $_ -match '^\d+$' }
Check "B 接管后行数补齐（A 终态=$countBeforeTail，B=$countB）" ($countB -eq ([int]$countBeforeTail))
$markerB = Q $b "SELECT COUNT(*) FROM hotha_demo.dbo.orders WHERE item=N't2-before-marker'" | Where-Object { $_ -match '^\d+$' }
Check 't2 标记行已到达 B' ($markerB -eq '1')
$tailRow = Q $b "SELECT COUNT(*) FROM hotha_demo.dbo.orders WHERE item=N'tail-final-marker'" | Where-Object { $_ -match '^\d+$' }
Check '尾日志事务已补齐到 B（切换点不丢数据）' ($tailRow -eq '1')

# 7) C17 登录名脚本化同步的引擎行为验证（SQL 与 LoginSync.cs 同源；Provider 编排逻辑由
#    Ha.Tests SqlServerInitialSyncScenarioTests 覆盖）：A 建真实 SQL 登录名 → 同款 SELECT 取 SID+密码哈希
#    → 同款 CREATE LOGIN …HASHED,SID 语法在 B 重建 → SID 一致 + 原密码可登录（哈希保真）
$lgName = 'hotha_lg1'; $lgPass = 'HothaLogin-2026!'
Q $b "IF EXISTS (SELECT 1 FROM sys.sql_logins WHERE name='$lgName') DROP LOGIN [$lgName]" | Out-Null
$mkLogin = Q $a "CREATE LOGIN [$lgName] WITH PASSWORD='$lgPass', CHECK_POLICY=OFF"
Check 'C17 A 创建真实 SQL 登录名' ($LASTEXITCODE -eq 0) "$mkLogin"
# LoginSync.SelectLoginsSql 同款查询（sys.server_principals + sys.sql_logins，CONVERT(…,2) 取 hex）
$lgRow = Q $a "SELECT p.name, CONVERT(varchar(256), p.sid, 2) AS sid_hex, ISNULL(CONVERT(varchar(512), sl.password_hash, 2), '') AS password_hash_hex FROM sys.server_principals p LEFT JOIN sys.sql_logins sl ON sl.principal_id = p.principal_id WHERE p.type IN ('S','U','G') AND p.name NOT LIKE '##%##' AND p.name='$lgName'" | Where-Object { $_ -match '\|' } | Select-Object -First 1
Check 'C17 同款 SELECT 取到 SID+密码哈希' ($null -ne $lgRow -and $lgRow -match '^[^\|]+\|[0-9A-Fa-f]+\|[0-9A-Fa-f]+$') "行: $lgRow"
if ($lgRow -match '^[^\|]+\|([0-9A-Fa-f]+)\|([0-9A-Fa-f]+)$') {
    $sidHex = $Matches[1]; $hashHex = $Matches[2]
    # LoginSync.BuildCreateLoginSql 同款语法（HASHED+SID+CHECK_POLICY/EXPIRATION OFF——HASHED 导入的引擎要求）
    $mk2 = QErr $b "CREATE LOGIN [$lgName] WITH PASSWORD = 0x$hashHex HASHED, SID = 0x$sidHex, CHECK_POLICY = OFF, CHECK_EXPIRATION = OFF"
    Check 'C17 B 用同款 CREATE LOGIN …HASHED,SID 重建' ($mk2 -notmatch 'Error|错误') "$($mk2 -replace '\s+',' ')"
    $sidB = Q $b "SELECT CONVERT(varchar(256), sid, 2) FROM sys.sql_logins WHERE name='$lgName'" | Where-Object { $_ -match '^[0-9A-Fa-f]+$' } | Select-Object -First 1
    Check 'C17 B 上 SID 与 A 完全一致（库用户免孤儿修复）' ($sidB -eq $sidHex) "A=$sidHex B=$sidB"
    # 哈希保真的最终证据：用 A 侧的原始密码登录 B
    $loginOk = docker exec $b $sqlcmd -S localhost -U $lgName -P $lgPass -C -l 5 -h -1 -Q 'SELECT 1' 2>$null | Out-String
    Check 'C17 B 上用 A 的原始密码可登录（接管后应用可用的最终证据）' ($LASTEXITCODE -eq 0)
    Q $b "DROP LOGIN [$lgName]" | Out-Null
}

Write-Host ''
if ($failCount -eq 0) {
    Write-Host "========== SQL Server $Year Docker 日志传送链路验证：全部通过 ==========" -ForegroundColor Green
    exit 0
} else {
    Write-Host "========== SQL Server $Year Docker 验证失败 $failCount 项 ==========" -ForegroundColor Red
    exit 1
}
