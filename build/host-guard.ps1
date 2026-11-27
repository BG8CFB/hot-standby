# HotHA e2e / 基准脚本的「宿主机保护」前置片段（被各脚本 dot-source；Windows PowerShell 5.1 兼容）。
#
# 为什么需要：build\e2e\ 下起 dist\agent\Ha.Agent.exe 的脚本都用 HOTHA_CONFIG_DIR 把配置落盘指到了临时目录，
# 但有两样东西全机唯一、不受配置目录约束——
#   ① 控制管道名 hotha-control：本机装有真实 HotHA 服务时，CLI / 脚本的管道调用会被真实服务抢走，
#      测试命令（维护模式、暂停、倒换……）可能落到真实集群上；
#   ② 防火墙规则名 HotHA-Heartbeat / HotHA-Transfer：提权运行时 Agent 启动会把这两条规则的端口改成本次
#      e2e 的端口，脚本结束不恢复——真实产品重启后端口不再放行。
# 所以「本机装有产品或有真实配置」时默认拒跑，必须显式 -Force。
# 数据库种子同理不得碰 %ProgramData%\HotHA 下的真实种子（真实集群正在同步时被清掉即断种子）：
# 清残留一律用下面的 Remove-HotHaSeedDirs，它只作用于本次运行给 Agent 用的临时配置目录。
#
# 用法（放在参数块之后、任何改动系统状态的动作之前；本文件在 build\ 根，调用它的脚本在 build\<子目录>\，
# 所以要到上一级目录取；仓库根同理是 $PSScriptRoot 再上两级）：
#   . (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')
#   Assert-HotHaE2EHost -Force:$Force                   # 干净宿主机返回 $true；否则打印原因，无 -Force 时 exit 2
#   Remove-HotHaSeedDirs "$dirA\HotHA", "$dirB\HotHA"   # 只清本次运行所用配置目录下的种子目录，不碰 %ProgramData%
# 退出码约定：2 = 被宿主机保护拒绝（脚本未做任何改动）。

function Get-HotHaRealInstallSignals {
    # 逐项输出「真实产品 / 真实配置」信号；无输出 = 干净的宿主机。调用方用 @(Get-HotHaRealInstallSignals) 收集成数组。
    # 配置目录里 cluster.json / token.txt / node-state.json 任一存在即算：脚本无法区分「真实集群」与
    # 「历史测试残留」，一律按真实对待（保守方向；确认是残留的操作者自行加 -Force）。
    $svc = Get-Service -Name 'HotHA' -ErrorAction SilentlyContinue
    if ($svc) { "HotHA 服务已安装（状态 $($svc.Status)）" }
    $realCfg = Join-Path $env:ProgramData 'HotHA'
    foreach ($f in 'cluster.json', 'token.txt', 'node-state.json') {
        $p = Join-Path $realCfg $f
        if (Test-Path -LiteralPath $p -PathType Leaf) { $p }
    }
}

function Assert-HotHaE2EHost {
    # 会启动 Ha.Agent 或调用控制管道的脚本，在动任何系统状态之前调用。干净的宿主机直接返回 $true。
    param([switch]$Force)
    $signals = @(Get-HotHaRealInstallSignals)
    if ($signals.Count -eq 0) { return $true }
    Write-Host ''
    Write-Host '[宿主机保护] 本机检测到真实 HotHA 产品或配置：' -f Yellow
    foreach ($s in $signals) { Write-Host "    - $s" -f Yellow }
    Write-Host '    本脚本启动的 Agent 与真实服务共用控制管道 hotha-control 和防火墙规则 HotHA-Heartbeat/HotHA-Transfer：' -f Yellow
    Write-Host '    测试命令可能落到真实集群；提权运行时这两条规则的端口会被改成 e2e 端口且脚本结束不恢复。' -f Yellow
    if (-not $Force) {
        Write-Host '[宿主机保护] 已拒绝运行（未做任何改动）。确认无碍后加 -Force 显式继续。' -f Red
        exit 2
    }
    Write-Host '[宿主机保护] -Force：继续运行。请确认真实 HotHA 服务已停止，并在结束后核对上述防火墙规则的端口。' -f Red
    return $true
}

function Remove-HotHaSeedDirs {
    # 只清「本次运行给 Agent 用的配置目录」下的数据库种子目录（pg-seed / mysql-seed）：种子目录由 Agent 按
    # 其 HOTHA_CONFIG_DIR 解析，脚本已把它指到临时目录。%ProgramData%\HotHA 下的真实种子不归测试脚本管。
    # 硬闸：只删 %TEMP% 之下的路径——防止以后有人把真实配置目录传进来。
    param([Parameter(Mandatory = $true)][string[]]$ConfigDirs)
    $tempRoot = [System.IO.Path]::GetFullPath($env:TEMP).TrimEnd('\') + '\'
    foreach ($dir in $ConfigDirs) {
        foreach ($name in 'pg-seed', 'mysql-seed') {
            $p = [System.IO.Path]::GetFullPath((Join-Path $dir $name))
            if (-not $p.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase)) {
                Write-Host "[宿主机保护] 拒绝删除 %TEMP% 之外的种子路径：$p" -f Red
                continue
            }
            if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force -ErrorAction SilentlyContinue }
        }
    }
}
