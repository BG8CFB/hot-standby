# HotHA 安装包验收：静默安装 → 服务 Running → 覆盖升级（配置保留 + 开机自启任务）→ 静默卸载
# 用法（必须提权）：powershell -ExecutionPolicy Bypass -File build\e2e\e2e-installer-test.ps1 [-InstallDir 目录] [-Force] [-DryRun]
#   -InstallDir  安装目录，缺省 %TEMP%\hotha insttest（目录名带空格：路径带空格才测得出命令行的引号问题）
#   -Force       本机检测到真实 HotHA 产品/配置时仍然运行（默认拒绝，exit 2）
#   -DryRun      只做前置检查并打印计划：不安装、不卸载、不备份、不改任何文件
#
# 对宿主机的影响与保护：
#   - 拒绝条件：HotHA 服务已注册，或 %ProgramData%\HotHA 下有 cluster.json / token.txt / node-state.json，
#     且该目录里没有本脚本上次留下的运行标记（.hotha-insttest.own，中断后重跑据此按自己的沙箱继续）。
#     被拒绝时 exit 2，未做任何改动；未提权同样 exit 2。
#   - -Force 的边界：已装的真实产品会被停止、卸载并换成测试包，结束时再卸载——程序文件无法备份恢复，
#     防火墙规则 HotHA-* 也随卸载删除；只有配置目录受下面这条保护。
#   - 配置目录：运行前把 %ProgramData%\HotHA 整目录（含 ACL）备份到 %TEMP%\hotha-insttest-backup-<时间戳>\，
#     不论成败都在 finally 里删掉测试产生的目录并原样恢复（运行前不存在则恢复到不存在）。
#     恢复失败时保留备份目录并打印路径，exit 3。运行被中断（Ctrl+C / 崩溃）时恢复不会执行，
#     备份目录留在 %TEMP% 下，须手工恢复到 %ProgramData%\HotHA。
# 退出码：0 全部通过；1 有断言失败或脚本异常；2 被前置检查拒绝；3 配置目录恢复失败。
param(
    [string]$InstallDir = (Join-Path $env:TEMP 'hotha insttest'),
    [switch]$Force,
    [switch]$DryRun
)
$ErrorActionPreference = 'Continue'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')
$cfgDir = Join-Path $env:ProgramData 'HotHA'
$MarkerName = '.hotha-insttest.own'
$cli = Join-Path $root 'dist\cli\hotha.exe'
$fail = 0
function Check($n,$ok,$d=''){ if($ok){Write-Host "[PASS] $n" -f Green}else{Write-Host "[FAIL] $n $d" -f Red;$script:fail++} }

# 整树连 ACL 复制。robocopy /COPYALL = 数据+属性+时间戳+NTFS ACL+所有者+审计，/B 备份模式（已提权）；
# 退出码 < 8 均为成功（0=无差异，1=有文件被复制）
function Copy-TreeWithAcl([string]$src, [string]$dst, [string]$what) {
    & robocopy.exe $src $dst /E /COPYALL /B /R:2 /W:1 /NFL /NDL /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "$what 失败（robocopy 退出码 $LASTEXITCODE）：$src -> $dst" }
}

# 递归删除，占用未释放时重试到超时（卸载后残留的 Ha.Agent 进程可能还握着日志文件）
function Remove-TreeWithRetry([string]$path, [int]$seconds = 20) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ($true) {
        try {
            if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction Stop }
            return
        } catch {
            if ((Get-Date) -gt $deadline) { throw }
            Start-Sleep -Milliseconds 500
        }
    }
}

# 卸载后等 Ha.Agent 真正退出：只动从安装目录启动的进程，真实产品（装在别处）的进程不碰
function Stop-TestAgentProcesses {
    try { (Get-Service HotHA -ErrorAction SilentlyContinue).WaitForStatus('Stopped', (New-TimeSpan -Seconds 30)) } catch { }
    Get-Process Ha.Agent -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith($InstallDir, [StringComparison]::OrdinalIgnoreCase) } |
        Stop-Process -Force -ErrorAction SilentlyContinue
}

# 接管配置目录：运行前整目录备份（含 ACL）→ 写运行标记，返回运行前目录是否存在。
# 备份失败在此抛出（标记不会写出），真实目录不会被改动；标记是收尾时恢复/删除的唯一凭据。
function Enter-HotHaConfigSandbox([string]$cfgDir, [string]$backupRoot) {
    $existed = Test-Path -LiteralPath $cfgDir
    if ($existed) {
        Copy-TreeWithAcl $cfgDir (Join-Path $backupRoot 'HotHA') '配置目录备份'
        # robocopy 是否把源根目录自身的安全描述符带到目标根随版本而异：SDDL 另存一份，恢复时显式套回
        $sddl = (Get-Acl -LiteralPath $cfgDir).Sddl
        [System.IO.File]::WriteAllText((Join-Path $backupRoot 'root-acl.sddl'), $sddl, (New-Object System.Text.UTF8Encoding($false)))
    } else {
        New-Item -ItemType Directory -Force -Path $cfgDir | Out-Null
    }
    New-Item -ItemType File -Force -Path (Join-Path $cfgDir $MarkerName) | Out-Null
    return $existed
}

# 收尾：删掉测试产生的配置目录并恢复成运行前的样子——原本存在则从备份整树放回并套回根目录 ACL，
# 原本不存在则删除到不存在——最后删备份目录。目录里没有运行标记（接管前的备份即失败）时不动它。
# 任何一步失败都抛出，调用方据此保留备份。
function Exit-HotHaConfigSandbox([string]$cfgDir, [string]$backupRoot, [bool]$existedBefore) {
    $marker = Join-Path $cfgDir $MarkerName
    if (-not (Test-Path -LiteralPath $marker -PathType Leaf)) {
        Write-Host "[恢复] $cfgDir 内没有本脚本的运行标记（接管前的备份即失败），未改动该目录" -f Yellow
        return
    }
    $deleted = $true
    try { Remove-TreeWithRetry $cfgDir } catch { $deleted = $false; Write-Host "[恢复] $cfgDir 删除未完成：$($_.Exception.Message)" -f Red }
    if ($existedBefore) {
        Copy-TreeWithAcl (Join-Path $backupRoot 'HotHA') $cfgDir '配置目录恢复'
        # 只套回 访问/所有者/组 三段（SDDL 里存的就是这三段）。不用 Set-Acl：它在部分 ACL 形态下会连审计段
        # 一起持久化，要求 SeSecurityPrivilege，实测即使对用户自己的目录也会 PrivilegeNotHeld
        $rootAcl = New-Object Security.AccessControl.DirectorySecurity
        $sections = [Security.AccessControl.AccessControlSections]::Access -bor [Security.AccessControl.AccessControlSections]::Owner -bor [Security.AccessControl.AccessControlSections]::Group
        $rootAcl.SetSecurityDescriptorSddlForm([System.IO.File]::ReadAllText((Join-Path $backupRoot 'root-acl.sddl')), $sections)
        [System.IO.Directory]::SetAccessControl($cfgDir, $rootAcl)
    }
    Remove-Item -LiteralPath $marker -Force -ErrorAction SilentlyContinue
    if (-not $deleted) { throw "$cfgDir 仍有文件被占用，未能全部删除" }
    Remove-Item -LiteralPath $backupRoot -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host "[恢复] $cfgDir 已恢复为运行前状态$(if ($existedBefore) { '' } else { '（删除到不存在）' })" -f Green
}

# ---------- 前置检查：只读，不改动任何东西 ----------
$setup = Get-ChildItem "$root\dist\HotHA-Setup-*.exe" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $setup) { Write-Host '[FAIL] 未找到安装包' -f Red; exit 1 }
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
$signals = @(Get-HotHaRealInstallSignals)
if (Test-Path -LiteralPath (Join-Path $cfgDir $MarkerName) -PathType Leaf) {
    # 上次运行被中断、恢复没执行到：目录里的文件与服务都是本脚本装的测试产物，按自己的沙箱继续
    Write-Host "[提示] $cfgDir 内有本脚本上次留下的运行标记，按自己的沙箱继续。上次若被中断，其备份仍在 $env:TEMP\hotha-insttest-backup-*，请自行核对后恢复或删除。" -f Yellow
    $signals = @()
}
if ($signals.Count -gt 0) {
    Write-Host ''
    Write-Host '[宿主机保护] 本机检测到真实 HotHA 产品或配置：' -f Yellow
    foreach ($s in $signals) { Write-Host "    - $s" -f Yellow }
    Write-Host '    本脚本会停止并卸载已有的 HotHA 服务、安装测试包、改写 %ProgramData%\HotHA。' -f Yellow
    if ($Force) {
        Write-Host '[宿主机保护] -Force：继续运行。已装产品会被卸载且不会装回（程序文件与防火墙规则无法备份），只有配置目录会被备份/恢复。' -f Red
    } elseif (-not $DryRun) {
        Write-Host '[宿主机保护] 已拒绝运行（未做任何改动）。确认无碍后加 -Force 显式继续。' -f Red
        exit 2
    }
}
if ($DryRun) {
    Write-Host ''
    Write-Host "[DryRun] 安装包: $($setup.Name)（$([math]::Round($setup.Length/1MB,1))MB）" -f Cyan
    Write-Host "[DryRun] 安装目录: $InstallDir"
    $cfgState = if (Test-Path -LiteralPath $cfgDir) {
        "存在（$((Get-ChildItem -LiteralPath $cfgDir -Recurse -File -ErrorAction SilentlyContinue | Measure-Object).Count) 个文件）：运行前整目录备份、结束后恢复"
    } else { '不存在：结束后删除到不存在' }
    Write-Host "[DryRun] 配置目录: $cfgDir $cfgState"
    Write-Host "[DryRun] 提权: $isAdmin$(if (-not $isAdmin) { '（正式运行到此会被拒绝）' })"
    $sigText = if ($signals.Count) { $signals -join '; ' } else { '无' }
    $verdict = if ($signals.Count -and -not $Force) { ' → 正式运行会被拒绝（exit 2）' } elseif ($signals.Count) { ' → -Force：继续运行' } else { '' }
    Write-Host "[DryRun] 真实产品/配置信号: $sigText$verdict"
    Write-Host '[DryRun] 未安装、未卸载、未备份、未改动任何文件。'
    exit 0
}
if (-not $isAdmin) {
    Write-Host '[前置检查] 当前未提权：安装包需要管理员权限，退出（未做任何改动）。' -f Red
    exit 2
}

Write-Host "=== 安装包: $($setup.Name)（$([math]::Round($setup.Length/1MB,1))MB）===" -f Cyan

$backupRoot = Join-Path $env:TEMP ("hotha-insttest-backup-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$existedBefore = $false
$restoreOk = $true
try {
    # 清场：先停服务再接管配置目录，避免备份期间服务继续往里写
    Get-Service HotHA -ErrorAction SilentlyContinue | Stop-Service -Force -ErrorAction SilentlyContinue
    & $cli uninstall 2>$null | Out-Null
    Remove-Item -LiteralPath $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
    $existedBefore = Enter-HotHaConfigSandbox $cfgDir $backupRoot

    # 1) 静默安装（含服务+快捷方式全默认）
    Write-Host "`n=== 1) 静默安装 /VERYSILENT ===" -f Cyan
    $p = Start-Process -FilePath $setup.FullName -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/DIR=`"$InstallDir`"" -Wait -PassThru
    Check "安装退出码 0" ($p.ExitCode -eq 0) "exit=$($p.ExitCode)"
    Check '安装目录存在' (Test-Path "$InstallDir\Ha.Agent.exe")
    Check 'GUI 主程序存在' (Test-Path "$InstallDir\HotHA.Gui.exe")
    Check 'CLI 存在' (Test-Path "$InstallDir\hotha.exe")

    # 2) 服务
    Start-Sleep 3
    $svc = Get-Service HotHA -ErrorAction SilentlyContinue
    Check 'HotHA 服务已安装' ($null -ne $svc)
    Check '服务 Running（安装后自启）' ($svc.Status -eq 'Running') "status=$($svc.Status)"

    # 3) 看门狗与防火墙（安装期应已配置）
    $qf = & sc.exe qfailure HotHA 2>&1 | Out-String
    # 断言用 locale 无关证据：重置周期 86400 + 三段重启延迟数字。
    # 不能匹配动作名——中文系统 sc.exe 输出「重启动」而非 "RESTART"（2026-10-14 实测假阴性）。
    Check '看门狗 sc failure 已配置（reset 86400 + 重启延迟 5s/10s/60s）' ($qf -match '86400' -and $qf -match '5000' -and $qf -match '10000' -and $qf -match '60000')
    $fw = & netsh advfirewall firewall show rule name=all 2>&1 | Out-String
    Check '防火墙规则 HotHA-Heartbeat/Transfer 已放行' ($fw -match 'HotHA-Heartbeat' -and $fw -match 'HotHA-Transfer')

    # 4) 升级保护预演：写入配置 → 重装（覆盖升级）→ 配置保留
    #    覆盖升级顺带选上「开机自动运行管理控制台」任务（/MERGETASKS= 在默认勾选之外追加）。安装目录带空格时
    #    schtasks 才会暴露 /TR 的引号问题：任务要真的建成，动作是带引号的完整程序路径 + --tray
    #    （路径没包住时任务照样建得出来，但程序会被拆成空格前的那半截）
    New-Item -ItemType Directory -Force -Path $cfgDir | Out-Null
    Set-Content "$cfgDir\cluster.json" -Value '{"version":1,"name":"upgrade-test","marker":"KEEP-ME"}' -Encoding UTF8
    $p2 = Start-Process -FilePath $setup.FullName -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/MERGETASKS=`"guiautostart`"","/DIR=`"$InstallDir`"" -Wait -PassThru
    Check '覆盖升级退出码 0' ($p2.ExitCode -eq 0) "exit=$($p2.ExitCode)"
    Start-Sleep 3
    $svc2 = Get-Service HotHA -ErrorAction SilentlyContinue
    Check '升级后服务 Running（C20：新二进制已重启）' ($svc2 -and $svc2.Status -eq 'Running') "status=$($svc2.Status)"
    $cfgAfter = Get-Content "$cfgDir\cluster.json" -Raw -ErrorAction SilentlyContinue
    Check '升级后配置保留（marker 存在）' ($cfgAfter -match 'KEEP-ME')
    Check '升级备份已生成（.bak-prev）' (Test-Path "$cfgDir\cluster.json.bak-prev")
    $taskXml = (& schtasks.exe /Query /TN HotHA.GuiAutostart /XML 2>&1 | Out-String)
    Check '开机自启任务已建成（程序 = 带引号的完整路径，参数 = --tray）' ($taskXml -match '<Command>"[^"]*\\HotHA\.Gui\.exe"</Command>' -and $taskXml -match '<Arguments>--tray</Arguments>')

    # 5) 静默卸载（数据默认保留）
    $uninst = Get-ChildItem "$InstallDir" -Filter 'unins*.exe' | Select-Object -First 1
    if ($uninst) {
        # /SUPPRESSMSGBOXES 必带：卸载器的 SuppressibleMsgBox（数据删除询问等）只被该参数抑制，
        # 裸 /VERYSILENT 不抑制，无人值守会挂在弹框上（R3IN-01；-Wait 无超时即永久挂死）
        $p3 = Start-Process -FilePath $uninst.FullName -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -Wait -PassThru
        Check '静默卸载退出码 0' ($p3.ExitCode -eq 0)
        Start-Sleep 2
        Check '服务已卸载' ($null -eq (Get-Service HotHA -ErrorAction SilentlyContinue))
        & schtasks.exe /Query /TN HotHA.GuiAutostart 2>&1 | Out-Null
        Check '卸载后开机自启任务已移除' ($LASTEXITCODE -ne 0) "exit=$LASTEXITCODE"
        Check '配置数据保留（卸载不清数据）' ((Test-Path "$cfgDir\cluster.json"))
    } else {
        Check '卸载程序存在' $false
    }
}
catch {
    Write-Host "[FAIL] 脚本异常：$($_.Exception.Message)" -f Red
    $fail++
}
finally {
    # 不论成败：卸掉测试装上的服务并等进程退出 → 把配置目录恢复成运行前的样子 → 删测试安装目录
    Get-Service HotHA -ErrorAction SilentlyContinue | Stop-Service -Force -ErrorAction SilentlyContinue
    if (Get-Service HotHA -ErrorAction SilentlyContinue) {
        $leftover = Get-ChildItem $InstallDir -Filter 'unins*.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($leftover) { Start-Process -FilePath $leftover.FullName -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -Wait -PassThru | Out-Null }
        elseif (Test-Path $cli) { & $cli uninstall 2>$null | Out-Null }
    }
    # 第 4 步建出的开机自启任务不随 CLI 卸载走（只有安装器的卸载器会删它）：失败路径上也不留在机器上
    & schtasks.exe /Delete /F /TN HotHA.GuiAutostart 2>&1 | Out-Null
    Stop-TestAgentProcesses
    try {
        Exit-HotHaConfigSandbox $cfgDir $backupRoot $existedBefore
    } catch {
        $restoreOk = $false
        Write-Host "[恢复失败] $($_.Exception.Message)。备份保留在：$backupRoot（请手工恢复到 $cfgDir）" -f Red
    }
    Remove-Item -LiteralPath $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ""
if (-not $restoreOk) { Write-Host '========== 配置目录恢复失败：备份已保留，见上方路径 ==========' -f Red; exit 3 }
if ($fail -eq 0) { Write-Host '========== 安装包验收：全部通过 ==========' -f Green; exit 0 }
else { Write-Host "========== 失败 $fail 项 ==========" -f Red; exit 1 }
