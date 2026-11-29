# Hyper-V 双 VM 供应（双轨，单包化后两轨同走 net48 静默安装包）：-Track 2025（Server 2025）/ 2012R2（Server 2012 R2 + 预装 .NET 4.8）。
# 流程：挂载 eval ISO -> 解析 Standard GUI wim index -> 建 Internal 双 vSwitch（宿主 vNIC 充网关+见证）
# -> 双 VM 各自 New-VHD+DISM apply+bcdboot -> Panther 注入 unattend（计算机名/密码/按 MAC 重命名网卡+静态 IP/
# 关防火墙+开 WinRM）-> Gen2 VM 双 NIC 挂双交换机 -> 启动等 WinRM -> 部署 HotHA -> 断言服务 Running。
# 两轨 IP/MAC/交换机全隔离，可并存：2025 轨 192.168.50/60，2012R2 轨 192.168.52/62。
# 用法（须提权 PowerShell）：
#   powershell -ExecutionPolicy Bypass -File build\hyperv\hyperv-provision.ps1 -Track 2025
#   powershell -ExecutionPolicy Bypass -File build\hyperv\hyperv-provision.ps1 -Track 2012R2
# 幂等：vSwitch/VM 已存在则跳过创建；-Clean 先删除两 VM 与 VHDX 再重来。
param(
    [ValidateSet('2025','2012R2')][string]$Track = '2025',
    [string]$IsoPath = '',
    [string]$VmDir = '',
    [string]$SetupExe = '',
    [string]$Net48Exe = 'E:\ISO\NDP48-x86-x64-AllOS-ENU.exe',
    [switch]$Clean
)
$ErrorActionPreference = 'Continue'
$root  = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
if (-not $SetupExe) { $SetupExe = (Get-ChildItem "$root\dist\HotHA-Setup-*.exe" | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName }

$tracks = @{
    '2025'   = @{ Iso='E:\ISO\WS2025_EVAL_x64_en.iso';    VmPrefix='HA25'; BizSub='50'; HbSub='60';
                  SwBiz='HA-Biz';  SwHb='HA-HB';
                  # 完整 12 位 MAC（曾用基址+'1'/'2' 拼接出 13 位 → Set/Add-VMNetworkAdapter 静态 MAC
                  # 全部失败、Hyper-V 动态 MAC 兜底 → unattend 按 MAC 重命名网卡落空 → 无静态 IP，WinRM 永等）
                  MacBizA='00155DAAB011'; MacBizB='00155DAAB012'; MacHbA='00155DAA6011'; MacHbB='00155DAA6012';
                  VmDir='E:\HyperV\HotHA-2025';   SecureBoot=$true;  NeedsNet48=$false }
    '2012R2' = @{ Iso='E:\ISO\WS2012R2_EVAL_x64_en.iso';  VmPrefix='HA12'; BizSub='52'; HbSub='62';
                  SwBiz='HA-Biz2'; SwHb='HA-HB2';
                  MacBizA='00155DAAB021'; MacBizB='00155DAAB022'; MacHbA='00155DAA6021'; MacHbB='00155DAA6022';
                  VmDir='E:\HyperV\HotHA-2012R2'; SecureBoot=$false; NeedsNet48=$true }
}
$t = $tracks[$Track]
if (-not $IsoPath) { $IsoPath = $t.Iso }
if (-not $VmDir)   { $VmDir = $t.VmDir }
$bizNet = "192.168.$($t.BizSub)."; $hbNet = "192.168.$($t.HbSub)."
$witness = "${bizNet}1"

$fail = 0
function Check($n,$ok,$d=''){ if($ok){Write-Host "[PASS] $n" -f Green}else{Write-Host "[FAIL] $n $d" -f Red;$script:fail++} }
function WStep($m){ Write-Host "`n=== $m ===" -f Cyan }

WStep "0) 前置检查（轨道 $Track，统一单包部署 HotHA-Setup）"
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
Check '管理员权限' $isAdmin
Check "ISO $IsoPath" (Test-Path $IsoPath)
Check "安装包 $SetupExe" (Test-Path $SetupExe)
if ($t.NeedsNet48) { Check ".NET 4.8 离线包（2012R2 出厂 4.5.1）" (Test-Path $Net48Exe) }
# 自愈：hypervisor 已激活但管理栈（vmms）缺失时补装完整角色。实测教训：hypervisor 在跑
# ≠ 补装管理组件免重启——角色装完处于 pending，vmms 服务/Get-VM 要等下次开机才注册
# （自愈曾假设装完即生效，空等 5 分钟后失败）。装完等不到 vmms 就明确提示重启宿主机。
if (-not (Get-Service vmms -ErrorAction SilentlyContinue)) {
    Write-Host '  vmms 缺失（只启用了 Hyper-V 平台组件），补装 Microsoft-Hyper-V-All ...' -f Yellow
    Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart | Out-Null
    $deadline = (Get-Date).AddMinutes(5)
    do { Start-Sleep 10 } until ((Get-Service vmms -ErrorAction SilentlyContinue) -or ((Get-Date) -gt $deadline))
    if (-not (Get-Service vmms -ErrorAction SilentlyContinue)) {
        Write-Host '  [FAIL] Hyper-V 管理栈待重启生效：角色已装好，重启宿主机后重跑 hyperv-runall.ps1 即可' -f Red
    }
}
try { $null = Get-VMSwitch -ErrorAction Stop; Check 'Hyper-V 管理可用（vmms 就绪）' $true } catch { Check 'Hyper-V 管理可用（vmms 就绪）' $false $_.Exception.Message }
if ($fail) { Write-Host '前置检查未通过（Hyper-V 未生效=重启宿主机后再跑本脚本）' -f Red; exit 1 }

# 双 VM 角色参数（MAC 静态指定：来宾按 MAC 重命名网卡，规避名称不确定；00-15-5D 为 Hyper-V 静态合法段）
$vms = @(
    @{ Name="$($t.VmPrefix)-A"; MacBiz=$t.MacBizA; MacHb=$t.MacHbA; BizIp=$bizNet+'11'; HbIp=$hbNet+'11' }
    @{ Name="$($t.VmPrefix)-B"; MacBiz=$t.MacBizB; MacHb=$t.MacHbB; BizIp=$bizNet+'12'; HbIp=$hbNet+'12' }
)
# -Clean：先删 VM（释放 VHDX 文件锁）再由下方分支删 VHDX 重建（原实现只删文件不删 VM，VM 在则
# 文件被锁删除失败、且 step 4 跳过创建 → 坏配置的 VM 永远复用）
if ($Clean) {
    foreach ($vm in $vms) {
        $ex = Get-VM -Name $vm.Name -ErrorAction SilentlyContinue
        if ($ex) {
            if ($ex.State -eq 'Running') { Stop-VM -Name $vm.Name -Force }
            Remove-VM -Name $vm.Name -Force
            Write-Host "  Clean：已删除 VM $($vm.Name)" -f DarkGray
        }
    }
}

WStep '1) vSwitch（Internal）+ 宿主 vNIC 网关'
foreach ($sw in $t.SwBiz,$t.SwHb) {
    if (-not (Get-VMSwitch -Name $sw -ErrorAction SilentlyContinue)) { New-VMSwitch -Name $sw -SwitchType Internal | Out-Null }
    $nic = Get-NetAdapter | Where-Object Name -eq "vEthernet ($sw)"
    $ip  = if ($sw -eq $t.SwBiz) { $witness } else { $hbNet+'1' }
    if (-not (Get-NetIPAddress -IPAddress $ip -ErrorAction SilentlyContinue)) { New-NetIPAddress -IPAddress $ip -PrefixLength 24 -InterfaceIndex $nic.ifIndex | Out-Null }
    Check "$sw 就绪（宿主 vNIC=$ip）" ((Get-VMSwitch -Name $sw) -and (Get-NetIPAddress -IPAddress $ip -ErrorAction SilentlyContinue))
}

WStep '2) ISO 挂载 + Standard GUI wim 索引解析'
$isoImg = Mount-DiskImage -ImagePath $IsoPath -PassThru
$isoLtr = ($isoImg | Get-Volume).DriveLetter
$wim = [string]::Format('{0}:\sources\install.wim', $isoLtr)
Check 'install.wim 存在' (Test-Path $wim)
# dism /Get-WimInfo 的 Name 与 Index 是相邻两行；取 Standard Evaluation 的 GUI 版（2012R2 名字带 GUI 字样，
# 2025/2012R2 的 Core 版名字带 Core 字样，须排除）
$lines = ((dism /English /Get-WimInfo /WimFile:$wim) -join "`n") -split "`n"
$wimIndex = 0; $wimName = ''
for ($i=0; $i -lt $lines.Count -and $wimIndex -eq 0; $i++) {
    # $Matches 会被每一条 -match 覆写：链式 $Matches[1] -match '...' 后 $Matches[1] 已是第二次匹配的
    # 结果（无捕获组=null，.Trim() 即炸）。先落地到局部变量再匹配
    if ($lines[$i] -match '^\s*Name\s*:\s*(.+)$') {
        $n = $Matches[1].Trim()
        if ($n -match 'Standard Evaluation' -and $n -notmatch 'Core') {
            $wimName = $n
            for ($j=$i; $j -ge 0; $j--) { if ($lines[$j] -match '^\s*Index\s*:\s*(\d+)') { $wimIndex = [int]$Matches[1]; break } }
        }
    }
}
Check "wim index=$wimIndex [$wimName]" ($wimIndex -ge 1)
if ($fail) { Dismount-DiskImage -ImagePath $IsoPath | Out-Null; exit 1 }

# unattend（specialize+oobe 两个 pass，windowsPE 免——盘已分好）：机器名/密码/AutoLogon/
# 按 MAC 重命名 BIZ/HB 网卡+静态 IP/关防火墙（内网测试网无外联）/开 WinRM。注入位置 VHDX 内 Windows\Panther。
function MkUnattend([string]$vmName,[string]$macBiz,[string]$macHb,[string]$bizIp,[string]$hbIp,[string]$gw) {
# Get-NetAdapter 的 MacAddress 是连字符格式（00-15-5D-..），裸 12 位 hex 直接 -eq 永不匹配
$macBizD = ($macBiz -replace '(.{2})(?!$)','$1-')
$macHbD  = ($macHb  -replace '(.{2})(?!$)','$1-')
@"
<?xml version="1.0" encoding="utf-8"?>
<unattend xmlns="urn:schemas-microsoft-com:unattend">
  <settings pass="specialize">
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <ComputerName>$vmName</ComputerName>
    </component>
  </settings>
  <settings pass="oobeSystem">
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <UserAccounts>
        <AdministratorPassword><Value>HotHA-Lab#2026</Value><PlainText>true</PlainText></AdministratorPassword>
      </UserAccounts>
      <AutoLogon>
        <Enabled>true</Enabled><LogonCount>2</LogonCount><Username>Administrator</Username>
        <Password><Value>HotHA-Lab#2026</Value><PlainText>true</PlainText></Password>
      </AutoLogon>
      <FirstLogonCommands>
        <SynchronousCommand wcm:action="add" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
          <Order>1</Order>
          <CommandLine>powershell -NoProfile -Command "Get-NetAdapter | Where-Object MacAddress -eq '$macBizD' | Rename-NetAdapter -NewName BIZ; Get-NetAdapter | Where-Object MacAddress -eq '$macHbD' | Rename-NetAdapter -NewName HB"</CommandLine>
        </SynchronousCommand>
        <SynchronousCommand wcm:action="add" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
          <Order>2</Order>
          <CommandLine>netsh interface ipv4 set address name=BIZ static $bizIp 255.255.255.0 $gw</CommandLine>
        </SynchronousCommand>
        <SynchronousCommand wcm:action="add" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
          <Order>3</Order>
          <CommandLine>netsh interface ipv4 set address name=HB static $hbIp 255.255.255.0</CommandLine>
        </SynchronousCommand>
        <SynchronousCommand wcm:action="add" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
          <Order>4</Order>
          <CommandLine>winrm quickconfig -q</CommandLine>
        </SynchronousCommand>
        <SynchronousCommand wcm:action="add" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
          <Order>5</Order>
          <CommandLine>netsh advfirewall firewall add rule name=WinRM-HTTP dir=in action=allow protocol=TCP localport=5985</CommandLine>
        </SynchronousCommand>
        <SynchronousCommand wcm:action="add" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
          <Order>6</Order>
          <CommandLine>netsh advfirewall set allprofiles state off</CommandLine>
        </SynchronousCommand>
      </FirstLogonCommands>
    </component>
  </settings>
</unattend>
"@
}

foreach ($vm in $vms) {
    WStep "3) $($vm.Name)：VHDX 直装（apply + Panther unattend + bcdboot）"
    $vhdx = Join-Path $VmDir "$($vm.Name).vhdx"
    if (-not (Test-Path $vhdx) -or $Clean) {
        New-Item -ItemType Directory -Force -Path $VmDir | Out-Null
        Remove-Item $vhdx -Force -ErrorAction SilentlyContinue
        New-VHD -Path $vhdx -SizeBytes 40GB -Dynamic | Out-Null
        Mount-VHD -Path $vhdx
        $disk = (Get-VHD -Path $vhdx).DiskNumber
        Initialize-Disk -Number $disk -PartitionStyle GPT
        $efi = New-Partition -DiskNumber $disk -Size 300MB -GptType '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'
        Add-PartitionAccessPath -DiskNumber $disk -PartitionNumber $efi.PartitionNumber -AssignDriveLetter
        $msr = New-Partition -DiskNumber $disk -Size 128MB -GptType '{e3c9e316-0b5c-3db9-816d-b6f8e288c729}'
        $win = New-Partition -DiskNumber $disk -UseMaximumSize -AssignDriveLetter
        Format-Volume -Partition $efi -FileSystem FAT32 -NewFileSystemLabel 'EFI' | Out-Null
        Format-Volume -Partition $win -FileSystem NTFS -NewFileSystemLabel 'Windows' | Out-Null
        $v = (Get-Partition -DiskNumber $disk -PartitionNumber $win.PartitionNumber).DriveLetter
        $s = (Get-Partition -DiskNumber $disk -PartitionNumber $efi.PartitionNumber).DriveLetter
        Check "$($vm.Name) 分区就绪（win=$v efi=$s）" ($v -and $s)
        $null = dism /English /Apply-Image /ImageFile:$wim /Index:$wimIndex /ApplyDir:"$($v):\"
        Check "$($vm.Name) DISM apply" ($LASTEXITCODE -eq 0) "exit=$LASTEXITCODE"
        $panther = "$($v):\Windows\Panther"
        New-Item -ItemType Directory -Force -Path $panther | Out-Null
        MkUnattend $vm.Name $vm.MacBiz $vm.MacHb $vm.BizIp $vm.HbIp $witness | Out-File -FilePath (Join-Path $panther 'unattend.xml') -Encoding utf8
        $null = bcdboot "$($v):\Windows" /s "$($s):" /f UEFI
        Check "$($vm.Name) bcdboot" ($LASTEXITCODE -eq 0) "exit=$LASTEXITCODE"
        Remove-PartitionAccessPath -DiskNumber $disk -PartitionNumber $efi.PartitionNumber -AccessPath "$($s):\" -ErrorAction SilentlyContinue
        Remove-PartitionAccessPath -DiskNumber $disk -PartitionNumber $win.PartitionNumber -AccessPath "$($v):\" -ErrorAction SilentlyContinue
        Dismount-VHD -Path $vhdx
    } else { Write-Host "  （$($vm.Name).vhdx 已存在，跳过直装）" -f DarkGray }

    WStep "4) $($vm.Name)：Gen2 VM（双 NIC 静态 MAC）"
    if (-not (Get-VM -Name $vm.Name -ErrorAction SilentlyContinue)) {
        New-VM -Name $vm.Name -Generation 2 -MemoryStartupBytes 4GB -VHDPath $vhdx -Path $VmDir -SwitchName $t.SwBiz | Out-Null
        Set-VM -Name $vm.Name -ProcessorCount 2 -StaticMemory -CheckpointType Disabled -AutomaticStartAction Start -AutomaticStopAction ShutDown
        # 2012R2 关安全启动（跨代引导签名兼容零风险路径）
        if (-not $t.SecureBoot) { Set-VMFirmware -VMName $vm.Name -EnableSecureBoot Off }
        # Set-VMNetworkAdapter 的 -Name 是「选择目标网卡」不是改名（改名在 Rename-VMNetworkAdapter）：
        # 管道传默认网卡 + -Name BIZ 冲突报「指定的通道模式无效」，BIZ 网卡静态 MAC 落空。
        # 默认网卡名是本地化串（中文=网络适配器/英文=Network Adapter），不可按名选，走管道对象。
        $nic = Get-VMNetworkAdapter -VMName $vm.Name | Select-Object -First 1
        $nic | Rename-VMNetworkAdapter -NewName BIZ
        $nic | Set-VMNetworkAdapter -StaticMacAddress $vm.MacBiz
        Add-VMNetworkAdapter -VMName $vm.Name -SwitchName $t.SwHb -Name HB -StaticMacAddress $vm.MacHb
        # 真断言（曾硬编码 $true 蒙混：MAC 落空照样绿灯）：Get-VMNetworkAdapter 返回连字符格式
        $ad = Get-VMNetworkAdapter -VMName $vm.Name
        $bizMac = $ad | Where-Object Name -eq BIZ
        $hbMac  = $ad | Where-Object Name -eq HB
        Check "$($vm.Name) BIZ 网卡静态 MAC" ($bizMac -and $bizMac.MacAddress -eq ($vm.MacBiz -replace '(.{2})(?!$)','$1-')) "实际=$($bizMac.MacAddress)"
        Check "$($vm.Name) HB 网卡静态 MAC" ($hbMac -and $hbMac.MacAddress -eq ($vm.MacHb -replace '(.{2})(?!$)','$1-')) "实际=$($hbMac.MacAddress)"
    } else { Write-Host "  （VM $($vm.Name) 已存在，跳过创建）" -f DarkGray }
}
Dismount-DiskImage -ImagePath $IsoPath | Out-Null

WStep '5) 启动 VM 并等待 WinRM 5985（上限 60 分钟；apply 装机首启约 3~8 分钟）'
foreach ($vm in $vms) { if ((Get-VM -Name $vm.Name).State -ne 'Running') { Start-VM -Name $vm.Name } }
$deadline = (Get-Date).AddMinutes(60)
do {
    Start-Sleep 30
    $states = $vms | ForEach-Object { '{0}:{1}' -f $_.Name, (Test-NetConnection -ComputerName $_.BizIp -Port 5985 -WarningAction SilentlyContinue).TcpTestSucceeded }
    Write-Host ('  WinRM 等待中 ' + ($states -join ' '))
    $ok = ($states -notmatch ':False')
} until ($ok -or (Get-Date) -gt $deadline)
foreach ($vm in $vms) { Check "$($vm.Name) WinRM 就绪" (Test-NetConnection -ComputerName $_.BizIp -Port 5985 -WarningAction SilentlyContinue).TcpTestSucceeded }
if ($fail) { exit 1 }

$th = (Get-Item WSMan:\localhost\Client\TrustedHosts).Value
$bizEsc = $bizNet -replace '\.','\.'
if ($th -notmatch ($bizEsc + '1[12]')) { Set-Item WSMan:\localhost\Client\TrustedHosts -Value ($bizNet + '11,' + $bizNet + '12') -Concatenate -Force }
$pw = ConvertTo-SecureString 'HotHA-Lab#2026' -AsPlainText -Force
$cred = New-Object System.Management.Automation.PSCredential('Administrator', $pw)

if ($t.NeedsNet48) {
    WStep '6) 部署 .NET 4.8（2012R2 出厂 4.5.1，单包 net48 轨的前置；装完需重启一次）'
    foreach ($vm in $vms) {
        $s = New-PSSession -ComputerName $vm.BizIp -Credential $cred
        $fx = Invoke-Command $s { [int]((Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -ErrorAction SilentlyContinue).Release) }
        if ($fx -lt 528040) { # 4.8 Release=528040+
            Copy-Item $Net48Exe -Destination 'C:\' -ToSession $s -Force
            $name = Split-Path $Net48Exe -Leaf
            # 退出码表（微软部署指南 guide-for-administrators）：0=成功，3010=成功待重启；
            # 1602=取消，1603=致命错误，5100=不满足要求——坏退出码当场记 FAIL，不再带着
            # 坏前置重启两台 VM、把失败迟到暴露到末尾的「服务未 Running」
            $fxrc = Invoke-Command $s { param($n) (Start-Process "C:\$n" -ArgumentList '/q','/norestart' -Wait -PassThru).ExitCode } -ArgumentList $name
            Check "$($vm.Name) .NET 4.8 静默安装（exit 0/3010）" ($fxrc -eq 0 -or $fxrc -eq 3010) "exit=$fxrc"
        } else { Write-Host "  （$($vm.Name) 已有 .NET 4.8+，Release=$fx 跳过）" -f DarkGray }
        Remove-PSSession $s
    }
    WStep '7) 重启两 VM 使 .NET 4.8 生效，再等 WinRM（上限 10 分钟）'
    foreach ($vm in $vms) { Restart-VM -Name $vm.Name -Force }
    Start-Sleep 60
    $deadline = (Get-Date).AddMinutes(10)
    do {
        Start-Sleep 30
        $states = $vms | ForEach-Object { '{0}:{1}' -f $_.Name, (Test-NetConnection -ComputerName $_.BizIp -Port 5985 -WarningAction SilentlyContinue).TcpTestSucceeded }
        # -notmatch 对数组返回“不匹配的元素集合”：任一台 True 即非空恒真 → 单台慢启动被提前判死。
        # 改为 -match 找失败者，取反：全 True 才算就绪
        $ok = -not ($states -match ':False')
    } until ($ok -or (Get-Date) -gt $deadline)
}

WStep '8) 部署 HotHA（拷贝单一安装包 + 静默装 + 断言服务 Running；两轨同一路径）'
foreach ($vm in $vms) {
    $s = New-PSSession -ComputerName $vm.BizIp -Credential $cred
    # 目标必须写全文件名：Destination 'C:\' 会保留源名（HotHA-Setup-<版本>.exe），
    # 来宾侧固定按 C:\HotHA-Setup.exe 启动——版本化文件名与固定启动名不一致（实测教训）
    Copy-Item $SetupExe -Destination 'C:\HotHA-Setup.exe' -ToSession $s -Force
    Invoke-Command $s { Start-Process 'C:\HotHA-Setup.exe' -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -Wait } | Out-Null
    $svc = Invoke-Command $s { Get-Service HotHA -ErrorAction SilentlyContinue }
    Check "$($vm.Name) HotHA 服务 Running" ($svc -and $svc.Status -eq 'Running') "status=$($svc.Status)"
    Remove-PSSession $s
}
Write-Host ''
if ($fail -eq 0) { Write-Host "========== 轨道 $Track 双 VM 供应完成，接下来：hyperv-deploy-db.ps1 -Track $Track -> e2e-hyperv-matrix.ps1 -Track $Track ==========" -f Green; exit 0 }
else { Write-Host "========== 失败 $fail 项 ==========" -f Red; exit 1 }
