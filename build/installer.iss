; HotHA 双机热备 安装脚本（Inno Setup 6 中文安装器 · M5 交付版）
; 构建: build\publish-all.cmd（自动读 Directory.Build.props 版本并传 /DMyAppVersion）→  dist\HotHA-Setup-<版本>.exe
; 版本唯一事实源 = Directory.Build.props；本文件 #ifndef 仅为直编兜底，须与事实源同步维护

#ifndef MyAppVersion
; 兜底对齐 Directory.Build.props 的 1.3.0；正式构建由 publish-all.cmd 显式传参覆盖
#define MyAppVersion "1.3.0"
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
Name: "chinesesimp"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[CustomMessages]
chinesesimp.CreateDesktopIcon=创建桌面快捷方式(&D)
chinesesimp.InstallService=安装并启动 HotHA 后台服务(推荐)(&S)
chinesesimp.LaunchGui=运行 HotHA 管理控制台(&L)

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "附加任务:"
; C20 修复：不再设 installservice 可选任务。服务安装经 [Run] 无条件执行（CLI install 已幂等：
; 覆盖升级时停服→刷新 binPath→重启），避免 checkedonce 在升级时默认不勾导致新文件装完服务不重启。

[Files]
Source: "..\dist\agent\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\dist\cli\Ha.Cli.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\dist\gui\HotHA.Gui.exe"; DestDir: "{app}"; Flags: ignoreversion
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
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchGui}"; Flags: nowait postinstall skipifsilent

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
function InitializeSetup(): Boolean;
var
  freeMB: Integer;
begin
  Result := True;

  // 预检①：OS ≥ Win10/Server2016（打包版本号高 16 位=主版本）
  if (GetWindowsVersion shr 24) < 10 then
  begin
    MsgBox('HotHA 需要 Windows 10 1607 / Server 2016 或更高版本。' + #13#10 + '当前系统版本过低，安装已停止。', mbError, MB_OK);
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

  // 预检③：磁盘空间由 Inno [Setup] 内置 SpaceRequired 自动校验（目标盘不足会在选目录页红字提示）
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
      FileCopy(cfg, cfg + '.bak-prev', False);
      Log('cluster.json 已备份为 .bak-prev（升级保护，配置保留）');
    end;
  end;
end;
