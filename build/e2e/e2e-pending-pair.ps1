# 待配对形态端到端回归（向导「对端 IP 可留空」重构轮，2026-10-15）：
#   A 以「对端 IP 留空」配置启动 → 引擎 PendingPair（不绑心跳/VIP、不协商、仍可签码）
#   → 管道 pair.code 签码 → POST /hotha/pair 模拟 B 侧向导「加入现有集群」
#   → A 侧对端地址按加入来源(127.0.0.1)自动回写三地址+影子名 + 热重载（cluster.json 断言）
#   → B 落地 grant（token.txt + 本机化配置，等价向导 FinishJoinAsync）启动
#   → 双机协商 A=Primary / B=Standby + 心跳互通；同码二次 403（一次性不因待配对形态放宽）
# 兼容 Windows PowerShell 5.1；单机端口错开模拟双机（同 e2e-test.ps1 约定）。
# 参数：-BinDir 指定 Ha.Agent.exe 目录（默认 dist\agent，需先 build\publish-all.cmd；
#   本轮首次验证用 src\Ha.Agent\bin\Debug\net10.0-windows 产物）。
#   -Force：本机装有真实 HotHA 产品/配置时仍然运行（默认拒跑，见 host-guard.ps1）。
param([string]$BinDir, [switch]$Force)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path | Split-Path -Parent | Split-Path -Parent
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')   # 宿主机保护：本机装有真实 HotHA 产品/配置时默认拒跑（-Force 才继续）
Assert-HotHaE2EHost -Force:$Force
if (-not $BinDir) { $BinDir = Join-Path $root 'dist\agent' }
if (-not (Test-Path (Join-Path $BinDir 'Ha.Agent.exe'))) {
    Write-Host "未找到 $BinDir\Ha.Agent.exe——先运行 build\publish-all.cmd，或用 -BinDir 指定产物目录" -ForegroundColor Red
    exit 1
}
$e2eDir = Join-Path $env:TEMP ("hotha-pp-e2e-" + [guid]::NewGuid().ToString('N').Substring(0,8))
$dirA = Join-Path $e2eDir 'A'; $dirB = Join-Path $e2eDir 'B'
New-Item -ItemType Directory -Force -Path "$dirA\HotHA", "$dirB\HotHA" | Out-Null
Remove-Item Env:HOTHA_TOKEN -ErrorAction SilentlyContinue   # 本轮验证的正是 Token 经 grant 自动统一，不得预置

function Write-Step($m) { Write-Host "`n=== $m ===" -ForegroundColor Cyan }
function Fail($m) { Write-Host "FAIL: $m" -ForegroundColor Red; exit 1 }
$failures = @()
function Check($cond, $m) {
    if ($cond) { Write-Host "  PASS: $m" -ForegroundColor Green }
    else { Write-Host "  FAIL: $m" -ForegroundColor Red; $script:failures += $m }
}

# 控制管道帧：4 字节小端长度 + JSON（camelCase）。返回反序列化后的响应对象。
function Invoke-PipeOp([string]$json) {
    $pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'hotha-control', [System.IO.Pipes.PipeDirection]::InOut)
    $pipe.Connect(8000)
    try {
        $body = [System.Text.Encoding]::UTF8.GetBytes($json)
        $pipe.Write([BitConverter]::GetBytes([int]$body.Length), 0, 4)
        $pipe.Write($body, 0, $body.Length); $pipe.Flush()
        $lb = New-Object byte[] 4; $off = 0
        while ($off -lt 4) { $r = $pipe.Read($lb, $off, 4 - $off); if ($r -le 0) { throw '管道帧头读取中断' }; $off += $r }
        $n = [BitConverter]::ToInt32($lb, 0)
        $rb = New-Object byte[] $n; $off = 0
        while ($off -lt $n) { $r = $pipe.Read($rb, $off, $n - $off); if ($r -le 0) { throw '管道响应读取中断' }; $off += $r }
        return ([System.Text.Encoding]::UTF8.GetString($rb) | ConvertFrom-Json)
    } finally { $pipe.Dispose() }
}
function Get-Status([string]$token) {
    Invoke-PipeOp ('{"op":"status","token":"' + $token + '"}')
}

# A 初始配置：对端地址留空（向导「稍后添加对端」形态）
$cfgA = @{
    version = 1; name = 'pp-e2e'; preferPrimary = $true
    self  = @{ name = 'E2E-A'; localAddress = '127.0.0.1' }
    peer  = @{ name = ''; peerAddress = '' }
    heartbeat = @{ intervalMs = 500; deadThreshold = 4; port = 25400; peerPort = 25401; witnessAddress = $null; witnessConfirmCount = 3; failOnHeartbeatOnly = $true }
    vip = @{ ip = '203.0.113.99'; prefixLength = 24; adapterName = $null; gratuitousArpCount = 3; preventAutoFallback = $true }
    guardedServices = @(); syncJobs = @(); transferPort = 25410; peerTransferPort = 25411
} | ConvertTo-Json -Depth 6
[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", $cfgA, (New-Object System.Text.UTF8Encoding($false)))

$procA = $null; $procB = $null
try {
    Write-Step '启动 A（待配对形态）'
    $env:HOTHA_CONFIG_DIR = "$dirA\HotHA"
    $procA = Start-Process -FilePath (Join-Path $BinDir 'Ha.Agent.exe') -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
    Start-Sleep 4
    if ($procA.HasExited) { Fail "A 进程启动即退出（ExitCode=$($procA.ExitCode)）" }
    $tokenA = (Get-Content "$dirA\HotHA\token.txt" -Raw).Trim()

    $st = Get-Status $tokenA
    Check ($st.ok -eq $true) 'A 服务在线（控制管道应答）'
    Check ($st.status.engineState -eq 'PendingPair') "A 引擎进入待配对态（实际: $($st.status.engineState)）"
    Check ($st.status.engineRunning -eq $true) 'A 引擎运行中（PendingPair 仍算运行、可签码）'
    Check ($st.status.vipHeld -eq $false) 'PendingPair 不绑 VIP'

    Write-Step '签发配对码并模拟 B 侧向导加入（POST /hotha/pair）'
    $codeResp = Invoke-PipeOp ('{"op":"pair.code","token":"' + $tokenA + '"}')
    Check ($codeResp.ok -eq $true -and $codeResp.error.Length -ge 6) "配对码签发成功（$($codeResp.error)）"
    $code = $codeResp.error
    Start-Sleep 1
    $grant = Invoke-RestMethod -Uri 'http://127.0.0.1:25410/hotha/pair' -Method Post `
        -Body ([System.Text.Encoding]::UTF8.GetBytes('{"code":"' + $code + '"}')) -ContentType 'application/json'
    Check ($null -ne $grant.PairingToken -and $grant.PairingToken.Length -ge 32) 'grant 携带 Token（B 侧采纳后双机一致）'
    Check ($grant.PreferPrimary -eq $false) 'grant 角色镜像反演（B 做备）'
    Check ($grant.Peer.PeerAddress -eq '127.0.0.1') 'grant 的对端指向 A'

    Write-Step '断言 A 侧对端地址按加入来源自动回写（热重载）'
    $adopted = $false; $c = $null
    foreach ($i in 1..10) {
        Start-Sleep 1
        $c = Get-Content "$dirA\HotHA\cluster.json" -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($c.peer.peerAddress -eq '127.0.0.1') { $adopted = $true; break }
    }
    Check ($adopted -eq $true) "A cluster.json 对端地址回写为加入来源 127.0.0.1（实际: $($c.peer.peerAddress)）"
    Check ($c.self.peerAddress -eq '127.0.0.1') "A Self.PeerAddress 冗余副本同步（实际: $($c.self.peerAddress)）"
    Check ($c.peer.name -eq '127.0.0.1') 'A 对端影子名跟随地址（A 无从知道 B 机器名）'
    Check ((Test-NetConnection 127.0.0.1 -Port 25410 -InformationLevel Quiet -WarningAction SilentlyContinue) -eq $true) 'A 热重载后传输端点仍在（无重启）'

    Write-Step 'B 落地 grant（等价向导 FinishJoinAsync：token.txt + 本机化配置）并启动'
    [System.IO.File]::WriteAllText("$dirB\HotHA\token.txt", $grant.PairingToken, (New-Object System.Text.UTF8Encoding($false)))
    $cfgB = @{
        version = 1; name = $grant.Name; preferPrimary = $grant.PreferPrimary
        self  = @{ name = 'E2E-B'; localAddress = '127.0.0.1'; peerAddress = $grant.Self.PeerAddress }
        peer  = @{ name = $grant.Peer.Name; localAddress = $grant.Peer.LocalAddress; peerAddress = $grant.Peer.PeerAddress }
        # 单机双进程端口错开模拟双机（双机真实部署同端口不冲突；同 e2e-test.ps1 约定）
        heartbeat = @{ intervalMs = 500; deadThreshold = 4; port = 25401; peerPort = 25400; witnessAddress = $null; witnessConfirmCount = 3; failOnHeartbeatOnly = $true }
        vip = @{ ip = $grant.Vip.Ip; prefixLength = $grant.Vip.PrefixLength; adapterName = $null; gratuitousArpCount = 3; preventAutoFallback = $grant.Vip.PreventAutoFallback }
        guardedServices = @(); syncJobs = @(); transferPort = 25411; peerTransferPort = 25410
    } | ConvertTo-Json -Depth 6
    [System.IO.File]::WriteAllText("$dirB\HotHA\cluster.json", $cfgB, (New-Object System.Text.UTF8Encoding($false)))
    $env:HOTHA_CONFIG_DIR = "$dirB\HotHA"
    $procB = Start-Process -FilePath (Join-Path $BinDir 'Ha.Agent.exe') -WorkingDirectory $dirB -PassThru -WindowStyle Hidden
    Start-Sleep 3
    if ($procB.HasExited) { Fail "B 进程启动即退出（ExitCode=$($procB.ExitCode)）" }
    $tokenB = (Get-Content "$dirB\HotHA\token.txt" -Raw).Trim()
    Check ($tokenB -eq $grant.PairingToken) 'B 采纳 grant Token（未回退到随机生成）'

    Write-Step '等待双机协商 + 心跳互通（最多 30s）'
    $deadline = (Get-Date).AddSeconds(30)
    $stA = $null; $stB = $null
    while ((Get-Date) -lt $deadline) {
        Start-Sleep 1
        $stA = Get-Status $tokenA
        $stB = Get-Status $tokenB
        if ($stA.status.myRole -eq 1 -and $stB.status.myRole -eq 2 -and $stA.status.peerAlive -and $stB.status.peerAlive) { break }
    }
    Check ($stA.status.myRole -eq 1) "A 协商为主节点（myRole=$($stA.status.myRole)，engineState=$($stA.status.engineState)）"
    Check ($stB.status.myRole -eq 2) "B 协商为备节点（myRole=$($stB.status.myRole)，engineState=$($stB.status.engineState)）"
    Check ($stA.status.peerAlive -eq $true) 'A 视角对端心跳存活'
    Check ($stB.status.peerAlive -eq $true) 'B 视角对端心跳存活'
    Check ($stA.status.engineState -eq 'Primary') 'A 引擎状态已离开 PendingPair 进入 Primary'

    Write-Step '同一配对码二次使用必须拒绝（一次性语义不因待配对形态放宽）'
    $reject = $false
    try { Invoke-RestMethod -Uri 'http://127.0.0.1:25410/hotha/pair' -Method Post `
            -Body ([System.Text.Encoding]::UTF8.GetBytes('{"code":"' + $code + '"}')) -ContentType 'application/json' | Out-Null }
    catch { $reject = $true }
    Check ($reject -eq $true) '重复码 403 拒绝'
}
finally {
    if ($procB -and -not $procB.HasExited) { Stop-Process -Id $procB.Id -Force -ErrorAction SilentlyContinue }
    if ($procA -and -not $procA.HasExited) { Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue }
    Remove-Item Env:HOTHA_CONFIG_DIR -ErrorAction SilentlyContinue
}

if ($failures.Count -gt 0) { Write-Host "`n共 $($failures.Count) 项失败" -ForegroundColor Red; exit 1 }
Write-Host "`nE2E 验收通过：待配对 → 凭码加入 → 地址自愈 → 双机心跳建立" -ForegroundColor Green
