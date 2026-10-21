; HotHA 双机热备 安装脚本（Inno Setup 6 中文安装器 · M5 交付版）
; 构建: build\publish-all.cmd（自动读 Directory.Build.props 版本并传 /DMyAppVersion）→  dist\HotHA-Setup-<版本>.exe
; 版本唯一事实源 = Directory.Build.props。本文件不设任何回退版本号（审计缺陷 C21：
; 回退值会随事实源升版而静默漂移，重回 1.3.0/1.2.1/1.0.0 三重漂移老路）——缺参直接
; 编译报错，强制显式传参:  iscc /DMyAppVersion=x.y.z build\installer.iss

#ifndef MyAppVersion
  #error 缺少版本参数：请用 build\publish-all.cmd 构建，或显式传 iscc /DMyAppVersion=<与 Directory.Build.props 一致的 x.y.z>
#endif

#define MyAppName "HotHA 双机热备"
#define MyAppNameEn "HotHA"
#define MyAppPublisher "HotHA Project"
#define MyAppExeName "HotHA.Gui.exe"

[Setup]
AppId={{8E4A2C1B-9F3D-4A7E-B6C2-2H0T5H9A0001}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppNameEn}
DefaultGroupName={#MyAppName}
UninstallDisplayName={#MyAppName}
OutputDir=..\dist
OutputBaseFilename=HotHA-Setup-{#MyAppVersion}
SetupIconFile=hotha.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesInstallIn64BitMode=x64compatible
LanguageDetectionMethod=locale
ShowLanguageDialog=no

[Languages]
; 简中语言包随仓库自带（与本脚本同目录）：官方 Inno Setup 分发不含简中（属社区维护的
; Unofficial 翻译），按用户安装（winget 默认）更没有 Languages\Unofficial 可引用
Name: "chinesesimp"; MessagesFile: "ChineseSimplified.isl"

[CustomMessages]
chinesesimp.CreateDesktopIcon=创建桌面快捷方式(&D)
chinesesimp.InstallService=安装并启动 HotHA 后台服务(推荐)(&S)
chinesesimp.LaunchGui=运行 HotHA 管理控制台(&L)
chinesesimp.ViewReadme=查看快速上手文档(&R)

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "附加任务:"
; C20 修复：不再设 installservice 可选任务。服务安装经 [Run] 无条件执行（CLI install 已幂等：
; 覆盖升级时停服→刷新 binPath→重启），避免 checkedonce 在升级时默认不勾导致新文件装完服务不重启。

[Files]
; 单包统一 net48 轨（framework-dependent，一个安装包适配 Server 2008 R2 SP1 ~ Server 2025 全部目标系统）：
; agent 目录=全量依赖，cli/gui 的 Ha.Cli.exe / HotHA.Gui.exe 平铺装 {app}（同名依赖 DLL 同构建同版本，ignoreversion 覆盖）
Source: "..\dist\legacy48\agent\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\dist\legacy48\cli\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\dist\legacy48\gui\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "README.txt"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist

[Dirs]
Name: "{commonappdata}\HotHA"; Permissions: users-full

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\命令行工具 (hotha)"; Filename: "{app}\Ha.Cli.exe"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
; C20 修复：服务安装/升级无条件执行（全新安装=创建服务；覆盖升级=CLI install 幂等：停服→sc config 刷新
; binPath→重设看门狗/防火墙→重启，确保服务总是以本次安装的新二进制运行）。不再挂 Tasks 条件。
Filename: "{app}\Ha.Cli.exe"; Parameters: "install ""{app}\Ha.Agent.exe"""; Description: "{cm:InstallService}"; Flags: runhidden
; C28 修复：postinstall 条目默认 runasoriginaluser——以安装器提权前的「原始用户」非提升令牌
; 走 CreateProcess，对 requireAdministrator 的 GUI 必然报 740「请求的操作需要提升」。
; 改用 runascurrentuser：以安装器自身的提升令牌启动，点完「完成」直接出控制台，无需二次 UAC。
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchGui}"; Flags: nowait postinstall skipifsilent runascurrentuser
; 完成页「查看快速上手文档」复选框：默认不勾；
; 静默安装（skipifsilent）时整个条目不出现。README.txt 随包必装（build\README.txt 在仓库内）
Filename: "{app}\README.txt"; Description: "{cm:ViewReadme}"; Flags: shellexec nowait postinstall skipifsilent unchecked

[UninstallRun]
; 先停服卸载。数据在 ProgramData，不在安装目录——默认保留（防误删用户集群配置）。
; 彻底清除：卸载前在命令行执行 "{app}\Ha.Cli.exe" purge-data --yes（已实现的真实命令，删 ProgramData\HotHA 配置与状态）。
; 不在卸载流程自动 purge：集群配置属用户数据，自动删除属不可逆破坏性操作。
Filename: "{app}\Ha.Cli.exe"; Parameters: "uninstall"; RunOnceId: "DelSvc"; Flags: runhidden

[UninstallDelete]
Type: files; Name: "{app}\*.log"

[Registry]
; 版本登记（升级链路与用户侧信息）
Root: HKLM; Subkey: "Software\HotHA"; ValueType: string; ValueName: "Version"; ValueData: "{#MyAppVersion}"; Flags: uninsdeletekey

[Code]
// 取版本串第 idx 段（0 起）的数值（"1.2.3.4" 第 2 段=3）；缺段/非数值按 0 计。
// Inno Pascal 无 Split/TArray<string>，逐段剥前缀实现。
function VerSeg(const v: String; idx: Integer): Integer;
var
  s: String;
  i, p: Integer;
begin
  s := v;
  Result := 0;
  for i := 0 to idx do
  begin
    p := Pos('.', s);
    if p <= 0 then
    begin
      if i = idx then Result := StrToIntDef(s, 0);
      Exit;
    end;
    if i = idx then
    begin
      Result := StrToIntDef(Copy(s, 1, p - 1), 0);
      Exit;
    end;
    s := Copy(s, p + 1, Length(s) - p);
  end;
end;

// 四段数值版本比较：>0 = a 更新，<0 = a 更旧，0 = 相同。
function CompareVersion4(const a, b: String): Integer;
var
  i, d: Integer;
begin
  Result := 0;
  for i := 0 to 3 do
  begin
    d := VerSeg(a, i) - VerSeg(b, i);
    if d <> 0 then
    begin
      Result := d;
      Exit;
    end;
  end;
end;

function InitializeSetup(): Boolean;
var
  release: Cardinal;
  installed: String;
begin
  Result := True;

  // 预检①：OS ≥ Win7 SP1 / Server 2008 R2 SP1（net48 地板；主版本 6.1+。net48 轨单包后
  // 不再是 net10 的 Server 2016 闸——一个安装包适配全部目标系统）
  if (GetWindowsVersion shr 24) < 6 then
  begin
    MsgBox('HotHA 需要 Windows 7 SP1 / Server 2008 R2 SP1 或更高版本。' + #13#10 + '当前系统版本过低，安装已停止。', mbError, MB_OK);
    Result := False;
    Exit;
  end;

  // 预检②：64 位
  if not IsWin64 then
  begin
    MsgBox('HotHA 仅支持 64 位 Windows。', mbError, MB_OK);
    Result := False;
    Exit;
  end;

  // 预检③：.NET Framework 4.8+（Release ≥ 528040）。新系统（Win10 2019+/Server 2019+）出厂自带；
  // 老系统（Server 2012/2012 R2 等）需先装 NDP48 离线包（不内嵌：+111MB 换体积不划算，服务器场景自备）
  if RegQueryDWordValue(HKEY_LOCAL_MACHINE, 'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full', 'Release', release) then
  begin
    if release < 528040 then
    begin
      MsgBox('HotHA 需要 Microsoft .NET Framework 4.8 或更高版本。' + #13#10 + #13#10 +
             '请先安装 .NET Framework 4.8 离线包（NDP48-x86-x64-AllOS-ENU.exe，微软官网可下载），完成后重新运行本安装程序。',
             mbError, MB_OK);
      Result := False;
      Exit;
    end;
  end
  else
  begin
    MsgBox('未检测到 .NET Framework 4.x 运行库。' + #13#10 + '请先安装 .NET Framework 4.8 离线包后重试。', mbError, MB_OK);
    Result := False;
    Exit;
  end;

  // 预检④：磁盘空间由 Inno [Setup] 内置 SpaceRequired 自动校验（目标盘不足会在选目录页红字提示）

  // 预检⑤：降级防护：已装版本高于本包时拒绝——
  // 降级会引入已修复缺陷并有配置版本回退风险。已装版本登记于 [Registry] 段 HKLM\Software\HotHA\Version。
  installed := '';
  if RegQueryStringValue(HKEY_LOCAL_MACHINE, 'Software\HotHA', 'Version', installed) then
  begin
    if CompareVersion4(installed, '{#MyAppVersion}') > 0 then
    begin
      MsgBox('检测到已安装 HotHA ' + installed + '，版本高于本安装包 {#MyAppVersion}。' + #13#10 + #13#10 +
             '降级安装可能引入已修复的缺陷并导致配置回退，已停止。' + #13#10 +
             '如确需降级，请先卸载当前版本（集群配置目录默认保留）后再运行本安装包。', mbError, MB_OK);
      Result := False;
      Exit;
    end;
  end;
end;

// 确认页安装摘要：
// 开始安装前列出将创建的服务/监听端口/配置目录——用户点「安装」前知道系统会动什么（端口冲突
// 是热备软件最常见安装故障，提前露出端口面便于自查）
function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := MemoDirInfo + NewLine +
            MemoGroupInfo + NewLine +
            MemoTasksInfo + NewLine + NewLine +
            '即将执行的系统变更:' + NewLine +
            '  · 创建 Windows 服务: HotHA（开机自启，运行 Ha.Agent.exe）' + NewLine +
            '  · 监听端口: UDP 5390（心跳）/ TCP 5391（跨节点数据，Token 鉴权）' + NewLine +
            '  · 防火墙: 自动放行上述端口（幂等，已放行则跳过）' + NewLine +
            '  · 配置目录: ' + ExpandConstant('{commonappdata}') + '\HotHA（卸载默认保留）';
end;

// 升级保护：覆盖前停服务（文件锁 → exit 5 的根因）+ 备份 cluster.json（.bak-prev + 三代轮换）
procedure CurStepChanged(CurStep: TSetupStep);
var
  cfg: string;
  resCode: Integer;
begin
  if CurStep = ssInstall then
  begin
    // 先停 HotHA 服务（服务未装/未跑时 net stop 返回非零，无害）
    Exec(ExpandConstant('{cmd}'), '/C net stop HotHA', '', SW_HIDE, ewWaitUntilTerminated, resCode);
    Sleep(1500);

    cfg := ExpandConstant('{commonappdata}\HotHA\cluster.json');
    if FileExists(cfg) then
    begin
      DeleteFile(cfg + '.bak-old1');
      RenameFile(cfg + '.bak-old2', cfg + '.bak-old1');
      RenameFile(cfg + '.bak-old3', cfg + '.bak-old2');
      RenameFile(cfg + '.bak-prev', cfg + '.bak-old3');
      CopyFile(cfg, cfg + '.bak-prev', False);
      Log('cluster.json 已备份为 .bak-prev（升级保护，配置保留）');
    end;
  end;
end;
