# 生成并核对随包的第三方组件声明 THIRD-PARTY-NOTICES.txt（安装器把它装进 {app}，见 installer.iss 的 [Files] 段）。
# 用法：
#   powershell -ExecutionPolicy Bypass -File build\third-party-notices.ps1           按发布产物重新生成仓库根的 THIRD-PARTY-NOTICES.txt
#   powershell -ExecutionPolicy Bypass -File build\third-party-notices.ps1 -Check    只核对：文件与发布产物不一致时 exit 1
# 依赖变更后的流程：先跑 build\publish-all.cmd（它收尾时调用本脚本的 -Check，会报出差异）→ 跑本脚本重新生成并提交 →
#   再跑 publish-all.cmd。
# 数据来源：dist\legacy48\{agent,cli,gui}\*.deps.json（发布产物，列出安装包实际携带的 NuGet 包，所以要先发布）；
#   版权行、许可证表达式与源码仓库取自 NuGet 缓存里的 nuspec（缓存位置：设了 NUGET_PACKAGES 环境变量用它的值，否则
#   %USERPROFILE%\.nuget\packages；其下 <包>\<版本>\<包>.nuspec，restore 之后就有）。
# 为什么用脚本：随包的包几乎都是 MIT 许可证，分发二进制时须保留各自的版权声明与许可文本；手工维护清单，
#   依赖一升级就会漏。
# 退出码：0 已生成或核对一致；1 无法生成或核对不一致（找不到 deps.json 或 nuspec、遇到下方 $LicenseTexts
#   未收录的许可证、文件过期）。
# 兼容 Windows PowerShell 5.1；本文件须保存为 UTF-8 带 BOM。
param([switch]$Check)

$ErrorActionPreference = 'Stop'
$root      = Split-Path $PSScriptRoot -Parent          # 本脚本在 build\ 下，仓库根是上一级
$outFile   = Join-Path $root 'THIRD-PARTY-NOTICES.txt'
$nugetRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }   # NuGet 全局包缓存的位置

# 许可证表达式 → 标题、出处与全文（正文取自出处页面）。声明文件里每种许可证附一份全文，各包的版权行逐个列在清单里。
# 遇到表外的表达式时脚本直接失败——先把那种许可证加进这张表，再重新生成。
$LicenseTexts = [ordered]@{
    'MIT' = @{
        Title  = 'MIT License'
        Source = 'https://licenses.nuget.org/MIT'
        Text   = @'
MIT License

Copyright (c) <year> <copyright holders>

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and
associated documentation files (the "Software"), to deal in the Software without restriction,
including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense,
and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so,
subject to the following conditions:

The above copyright notice and this permission notice (including the next paragraph)
shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT
LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.
IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY,
WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE
SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
'@
    }
    'PostgreSQL' = @{
        Title  = 'PostgreSQL License'
        Source = 'https://licenses.nuget.org/PostgreSQL'
        Text   = @'
PostgreSQL Database Management System
(formerly known as Postgres, then as Postgres95)

Portions Copyright (c) 1996-2010, The PostgreSQL Global Development Group
Portions Copyright (c) 1994, The Regents of the University of California

Permission to use, copy, modify, and distribute this software and its documentation for any purpose,
without fee, and without a written agreement is hereby granted, provided that the above copyright
notice and this paragraph and the following two paragraphs appear in all copies.

IN NO EVENT SHALL THE UNIVERSITY OF CALIFORNIA BE LIABLE TO ANY PARTY FOR DIRECT, INDIRECT, SPECIAL,
INCIDENTAL, OR CONSEQUENTIAL DAMAGES, INCLUDING LOST PROFITS, ARISING OUT OF THE USE OF THIS SOFTWARE
AND ITS DOCUMENTATION, EVEN IF THE UNIVERSITY OF CALIFORNIA HAS BEEN ADVISED OF THE POSSIBILITY OF
SUCH DAMAGE.

THE UNIVERSITY OF CALIFORNIA SPECIFICALLY DISCLAIMS ANY WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE. THE SOFTWARE PROVIDED
HEREUNDER IS ON AN "AS IS" BASIS, AND THE UNIVERSITY OF CALIFORNIA HAS NO OBLIGATIONS TO PROVIDE
MAINTENANCE, SUPPORT, UPDATES, ENHANCEMENTS, OR MODIFICATIONS.
'@
    }
}

# 声明文件里不随 NuGet 包清单变化的固定段落：内嵌组件（不来自 deps.json）的来源与许可
$EmbeddedSection = @'
三、安装器内嵌的其它组件

    1. Microsoft .NET Framework 4.8 离线安装器（NDP48-x86-x64-AllOS-ENU.exe，取自微软官方下载页）
       微软的官方说明："These installers are redistributable, so you can include them in the setup program
       for your app."（https://learn.microsoft.com/dotnet/framework/install/guide-for-developers）。
       它不装入 HotHA 的安装目录，只在目标机缺少 .NET Framework 4.8 时由安装器解压到临时目录执行，
       使用条款以该安装器自带的微软许可条款为准。

    2. Inno Setup 简体中文语言文件（build\ChineseSimplified.isl）
       取自 https://github.com/kira-96/Inno-Setup-Chinese-Simplified-Translation ，MIT 许可证。
       它只用来生成安装器的界面文案，不作为独立文件分发。许可全文（取自上游仓库的 LICENSE 文件）：

           MIT License

           Copyright (c) 2019 - 2020 kirakira

           Permission is hereby granted, free of charge, to any person obtaining a copy
           of this software and associated documentation files (the "Software"), to deal
           in the Software without restriction, including without limitation the rights
           to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
           copies of the Software, and to permit persons to whom the Software is
           furnished to do so, subject to the following conditions:

           The above copyright notice and this permission notice shall be included in all
           copies or substantial portions of the Software.

           THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
           IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
           FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
           AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
           LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
           OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
           SOFTWARE.
'@

# 取 nuspec 里某个元素的内容；没有该元素时返回空串。nuspec 带默认命名空间，正则比 XmlDocument 加命名空间管理器省事
function Get-XmlElement([string]$Xml, [string]$Tag) {
    if ($Xml -match "(?s)<$Tag(?:\s[^>]*)?>(.*?)</$Tag>") { [System.Net.WebUtility]::HtmlDecode($Matches[1].Trim()) } else { '' }
}

# 读一个包在声明里要用到的要素。许可证字段可能是表达式、文件名或缺失，原样返回，由调用方判定
function Read-Package([string]$NuspecPath) {
    $xml = Get-Content -LiteralPath $NuspecPath -Raw -Encoding UTF8
    $licenseType = ''
    if ($xml -match '<license\s+type="([^"]*)"') { $licenseType = $Matches[1] }
    $repository = ''
    if ($xml -match '<repository\b[^>]*\burl="([^"]+)"') { $repository = $Matches[1] }
    [pscustomobject]@{
        Id          = Get-XmlElement $xml 'id'
        Version     = Get-XmlElement $xml 'version'
        Copyright   = Get-XmlElement $xml 'copyright'
        License     = Get-XmlElement $xml 'license'
        LicenseType = $licenseType
        Repository  = $repository
        ProjectUrl  = Get-XmlElement $xml 'projectUrl'
    }
}

# ---- 汇总发布产物携带的包（名称/版本 → NuGet 缓存里的相对路径） ----

$depsFiles = @('agent', 'cli', 'gui') |
    Where-Object { Test-Path -LiteralPath (Join-Path $root "dist\legacy48\$_") -PathType Container } |
    ForEach-Object { Get-ChildItem -LiteralPath (Join-Path $root "dist\legacy48\$_") -Filter '*.deps.json' -File }
if (@($depsFiles).Count -eq 0) {
    Write-Host '[错误] dist\legacy48 下没有找到 *.deps.json：先运行 build\publish-all.cmd 生成发布产物。' -f Red
    exit 1
}
$packages = @{}
foreach ($file in $depsFiles) {
    $deps = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($lib in $deps.libraries.PSObject.Properties) {
        # type=project 是本仓库自己的程序集，不属于第三方声明
        if ($lib.Value.type -ne 'package') { continue }
        if (-not $lib.Value.path) {
            Write-Host "[错误] $($file.Name) 的条目 $($lib.Name) 缺少 path：无法在 NuGet 缓存里定位它的 nuspec。" -f Red
            exit 1
        }
        $packages[$lib.Name] = [string]$lib.Value.path
    }
}
$keys = [string[]]$packages.Keys
[Array]::Sort($keys, [StringComparer]::Ordinal)

# ---- 逐包读 nuspec，拼出清单 ----

$rows = New-Object System.Collections.Generic.List[string]
$used = New-Object System.Collections.Generic.List[string]
foreach ($key in $keys) {
    $rel = $packages[$key] -replace '/', '\'
    $idDir = Split-Path (Split-Path $rel -Parent) -Leaf
    $nuspec = Join-Path (Join-Path $nugetRoot $rel) "$idDir.nuspec"
    if (-not (Test-Path -LiteralPath $nuspec -PathType Leaf)) {
        Write-Host "[错误] NuGet 缓存里找不到 $nuspec（$key）：先 restore，再重新运行。" -f Red
        exit 1
    }
    $p = Read-Package $nuspec
    if ($p.LicenseType -ne 'expression' -or -not $LicenseTexts.Contains($p.License)) {
        Write-Host "[错误] $($p.Id) $($p.Version) 的许可证是 '$($p.License)'（license type=$($p.LicenseType)），本脚本还没有收录它：把该许可证加进 `$LicenseTexts 后重新生成。" -f Red
        exit 1
    }
    if (-not $used.Contains($p.License)) { $used.Add($p.License) }
    $copyright = if ($p.Copyright) { $p.Copyright } else { '（包元数据未提供版权行）' }
    $source = if ($p.Repository) { $p.Repository } else { $p.ProjectUrl }
    $rows.Add(('{0} {1} | {2} | {3} | {4}' -f $p.Id, $p.Version, $copyright, $p.License, $source))
}

# ---- 组装声明文件 ----

$nl = "`r`n"
$lines = New-Object System.Collections.Generic.List[string]
$lines.Add('HotHA 第三方组件声明')
$lines.Add('')
$lines.Add('HotHA 自身按 GNU General Public License v3.0（GPL-3.0）提供，许可证全文见同目录的 LICENSE.txt，')
$lines.Add('源码仓库：https://github.com/BG8CFB/hot-standby')
$lines.Add('')
$lines.Add('安装包随附下列第三方组件。各组件的版权归其作者所有，按各自的许可证提供；本文件按这些许可证的要求')
$lines.Add('保留每个组件的版权声明与许可文本。')
$lines.Add('')
$lines.Add("一、随包的 NuGet 组件（共 $($rows.Count) 个）")
$lines.Add('    格式：包名 版本 | 版权声明 | 许可证 | 上游源码仓库（均取自包的元数据）')
$lines.Add('')
foreach ($row in $rows) { $lines.Add("    $row") }
$lines.Add('')
$lines.Add('二、许可证全文')
foreach ($name in $used) {
    $entry = $LicenseTexts[$name]
    $lines.Add('')
    $lines.Add("    $($entry.Title)（$($entry.Source)）")
    $lines.Add('')
    foreach ($textLine in ($entry.Text -replace "`r`n", "`n" -split "`n")) {
        if ($textLine) { $lines.Add("        $textLine") } else { $lines.Add('') }
    }
}
$lines.Add('')
$lines.AddRange([string[]]($EmbeddedSection -replace "`r`n", "`n" -split "`n"))
$lines.Add('')
$lines.Add('本文件由 build\third-party-notices.ps1 按发布产物生成；依赖升级后重新生成并一并提交。')
$text = ($lines -join $nl) + $nl

if ($Check) {
    $actual = ''
    if (Test-Path -LiteralPath $outFile -PathType Leaf) { $actual = [System.IO.File]::ReadAllText($outFile) }
    if ($actual.Replace("`r`n", "`n").TrimEnd() -eq $text.Replace("`r`n", "`n").TrimEnd()) {
        Write-Host "[一致] THIRD-PARTY-NOTICES.txt 与发布产物相符（$($rows.Count) 个包，许可证：$($used -join '、')）" -f Green
        exit 0
    }
    # 报出清单层面的差异（缺了哪个包、多了哪个包）；清单之外的差异只提示重新生成
    $listed = New-Object System.Collections.Generic.List[string]
    $inList = $false
    foreach ($line in ($actual.Replace("`r`n", "`n") -split "`n")) {
        if ($line.StartsWith('一、')) { $inList = $true; continue }
        if ($line.StartsWith('二、')) { $inList = $false }
        if ($inList -and $line.Contains(' | ') -and -not $line.StartsWith('    格式：')) { $listed.Add($line.Substring(4)) }
    }
    $missing = @($rows | Where-Object { -not $listed.Contains($_) })
    $extra = @($listed | Where-Object { -not $rows.Contains($_) })
    foreach ($row in $missing) { Write-Host "[缺少] $($row.Split('|')[0].Trim())" -f Red }
    foreach ($row in $extra) { Write-Host "[多余] $($row.Split('|')[0].Trim())" -f Red }
    if ($missing.Count -eq 0 -and $extra.Count -eq 0) { Write-Host '[差异] 包清单相同，但文件其它内容与生成结果不一致。' -f Red }
    Write-Host '运行 powershell -ExecutionPolicy Bypass -File build\third-party-notices.ps1 重新生成并提交，然后重跑 publish-all.cmd。' -f Yellow
    exit 1
}

[System.IO.File]::WriteAllText($outFile, $text, (New-Object System.Text.UTF8Encoding($true)))
Write-Host "已生成 $outFile（$($rows.Count) 个包，许可证：$($used -join '、')）" -f Green
exit 0
