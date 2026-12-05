# 下载并校验 .NET Framework 4.8 离线安装包（安装器内嵌前置依赖的取货脚本，决策 1）。
# 用法：
#   powershell -ExecutionPolicy Bypass -File build\get-redist.ps1           下载（已存在且校验通过则跳过）
#   powershell -ExecutionPolicy Bypass -File build\get-redist.ps1 -Check    只校验不下载
# 产物：build\redist\NDP48-x86-x64-AllOS-ENU.exe（已 .gitignore；installer.iss 编译期检测到
# 该文件即内嵌进安装包，缺失则编出「提示去官网下载」的退回版）。
# 校验三道：Authenticode 签名有效且签发主体为 Microsoft；大小在预期区间；SHA-256 与钉死值一致
# （首次下载后用 Get-FileHash 实测记录——微软直链内容不变则哈希稳定，换发布须同步更新）。
param([switch]$Check)

$ErrorActionPreference = 'Stop'
# fwlink 2088631 = 微软永久直链（.NET Fx 4.8 Web/离线分发页指向的 x86/x64 AllOS 英文离线包）
$url  = 'https://go.microsoft.com/fwlink/?linkid=2088631'
$name = 'NDP48-x86-x64-AllOS-ENU.exe'
$dir  = Join-Path $PSScriptRoot 'redist'
$exe  = Join-Path $dir $name

# 2026-11-29 首次下载实测记录（换版本须同步更新这三项）
$expectedSha256 = '0A3A390C47E639D0F7FC65B21195FEE6B7F65B066F80F70C60FAB191D14B7E40'
$expectedBytes  = 121346568
$minBytes = 100MB   # 官方离线包约 116MB；区间校验拦截截断下载与投毒替换
$maxBytes = 130MB

# PS 5.1 在未开 TLS 1.2 的老系统上下载会失败：显式开启（只影响本进程）
try { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12 } catch { }

function Test-Redist([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { Write-Host "[缺失] $Path" -f Red; return $false }
    $item = Get-Item -LiteralPath $Path
    $sig  = Get-AuthenticodeSignature -LiteralPath $Path
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'Microsoft') {
        Write-Host "[签名] 无效：Status=$($sig.Status) Subject=$($sig.SignerCertificate.Subject)" -f Red; return $false
    }
    Write-Host "[签名] Valid，主体含 Microsoft（$($sig.SignerCertificate.Subject)）" -f Green
    $sizeOk = if ($expectedBytes -gt 0) { $item.Length -eq $expectedBytes } else { ($item.Length -ge $minBytes -and $item.Length -le $maxBytes) }
    if (-not $sizeOk) {
        Write-Host "[大小] 异常：$($item.Length) 字节（预期 $expectedBytes，区间 $minBytes ~ $maxBytes）" -f Red; return $false
    }
    Write-Host ("[大小] {0:N0} 字节（区间内）" -f $item.Length) -f Green
    if ($expectedSha256 -ne 'SHA256-PLACEHOLDER') {
        $hash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
        if ($hash -ne $expectedSha256) { Write-Host "[SHA-256] 不符：$hash（钉死值 $expectedSha256）" -f Red; return $false }
        Write-Host "[SHA-256] 与钉死值一致（$hash）" -f Green
    } else {
        Write-Host "[SHA-256] 尚未钉死，本次值：$((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash)" -f Yellow
    }
    return $true
}

if ($Check) {
    if (Test-Redist $exe) { exit 0 } else { exit 1 }
}

if (Test-Redist $exe) { Write-Host "离线包已就位且校验通过：$exe"; exit 0 }

Write-Host "下载 $url -> $exe（约 116 MB）..."
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$tmp = "$exe.partial"
# 关闭进度条（PS 5.1 的 IWR 进度渲染会把大文件下载拖慢一个数量级）
$ProgressPreference = 'SilentlyContinue'
Invoke-WebRequest -Uri $url -OutFile $tmp -UseBasicParsing
Move-Item -LiteralPath $tmp -Destination $exe -Force

if (Test-Redist $exe) {
    Write-Host ''
    Write-Host '完成。重新运行 build\publish-all.cmd 即可打出内嵌 .NET 4.8 的安装包。'
    Write-Host "如为首次下载，请把上面打印的 SHA-256 与字节数钉死进本脚本（`$expectedSha256 / `$expectedBytes）。"
    exit 0
} else {
    Write-Host '[失败] 下载后的文件未通过校验（保留在原位供排查，删除后可重试）。' -f Red
    exit 1
}
