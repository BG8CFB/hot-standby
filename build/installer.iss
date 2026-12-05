; HotHA 双机热备 安装脚本（Inno Setup 6 中文安装器）
; 构建: build\publish-all.cmd（自动读 Directory.Build.props 版本并传 /DMyAppVersion）→  dist\HotHA-Setup-<版本>.exe
; 版本唯一事实源 = Directory.Build.props。本文件不设任何回退版本号（审计缺陷 C21：
; 回退值会随事实源升版而静默漂移，重回 1.3.0/1.2.1/1.0.0 三重漂移老路）——缺参直接
; 编译报错，强制显式传参:  iscc /DMyAppVersion=x.y.z build\installer.iss
; 编译器下限 6.3.0（下方 #if VER 闸门）：用到 6.3.0 新增的 MinVersion 默认 6.1sp1 语义、
; [Setup] 的 UninstallLogging、[Run]/[UninstallRun] 的 logoutput 标志与 Pascal 的
; ExecAndLogOutput（本机 whatsnew.htm 逐条核对；6.3.0 是 whatsnew 记载的最老版本段）。

#ifndef MyAppVersion
  #error 缺少版本参数：请用 build\publish-all.cmd 构建，或显式传 iscc /DMyAppVersion=<与 Directory.Build.props 一致的 x.y.z>
#endif
#if VER < EncodeVer(6, 3, 0)
  #error 本安装脚本需要 Inno Setup 6.3.0 或更高版本编译（用到 UninstallLogging/logoutput/ExecAndLogOutput，且随包 .isl 无 BOM 亦要求 6.3+）
#endif

#define MyAppName "HotHA 双机热备"
#define MyAppNameEn "HotHA"
#define MyAppPublisher "HotHA Project"
#define MyAppExeName "HotHA.Gui.exe"
#define RedistName "NDP48-x86-x64-AllOS-ENU.exe"

; .NET 4.8 离线包为编译期可选内嵌（决策 1）：build\redist\ 下有文件就打进安装包（缺运行时的
; 机器由 PrepareToInstall 解压静默安装）；没有则跳过该 [Files] 条目，安装包照常编出，
; 缺运行时的机器退回「提示去微软官网下载」行为。取货：build\get-redist.ps1。
#if FileExists(AddBackslash(SourcePath) + "redist\" + RedistName)
  #define HasNdp48
#endif

[Setup]
; R3I-07（登记，暂不动）：AppId 含非十六进制字符（H、T），不是合法 GUID。Inno 只把它当字符串用，
; 功能无碍；但按 GUID 解析 Uninstall 键名的资产/部署工具可能识别失败。换成真 GUID 会让旧安装被
; 识别成另一产品而叠加安装，只能在明确的版本断代时做（发布说明须写明先卸载旧版）。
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
; 支持地板 = Win7 SP1 / Server 2008 R2 SP1（决策 2）。6.3.0 起 MinVersion 默认即 6.1sp1，此处
; 显式声明：Vista / Server 2008（6.0，含 SP2）与未打 SP1 的 6.1 在进 [Code] 之前就被拦下，
; 提示文案用下方 [Messages] 覆盖成带原因说明的版本（R3I-01：默认文案不说原因）。
MinVersion=6.1sp1
; 32 位系统由 Inno 在进 [Code] 之前直接拒绝（INS-18；与 ArchitecturesInstallIn64BitMode 同值）
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; 产物文件属性里的版本号与 ARP 一致（INS-18；此前资源里无版本号）
VersionInfoVersion={#MyAppVersion}
VersionInfoProductVersion={#MyAppVersion}
; 始终落安装/卸载日志（INS-16：等同 /LOG，排障不再依赖用户记得带参）
SetupLogging=yes
UninstallLogging=yes
; 2026-10-24 P3 交互升级实测：默认 CloseApplications=yes 让重启管理器在「正在准备安装」页
; 拦下整个向导——看门狗（sc failure 5s 重启）与 net stop 存在竞态，RM 扫描时服务可能已被
; 拉起，弹「文件正在使用」页等用户选。HotHA 组件的停启由 PrepareToInstall 显式接管（先于
; RM 的占用检查执行，见官方 Scripting Events 文档），此处维持关闭。
CloseApplications=no
LanguageDetectionMethod=locale
ShowLanguageDialog=no

[Messages]
; MinVersion 拦截用的文案（进 [Code] 之前显示，只能在这里定制）。两键分别对应
; 版本过低（Vista/2008，含 Server 2008 SP2）与版本够但缺 SP1（Win7/2008 R2 RTM）。
chinesesimp.WindowsVersionNotSupported=HotHA 需要 Windows 7 SP1 / Server 2008 R2 SP1 或更高版本（64 位）。%nServer 2008（非 R2）与 Vista 不在支持范围：.NET Framework 4.8 无法安装。
chinesesimp.WindowsServicePackRequired=HotHA 需要 %1 的 Service Pack %2 或更高版本。请先通过 Windows Update 安装最新 Service Pack，然后重新运行本安装程序。

[Languages]
; 简中语言包随仓库自带（与本脚本同目录）：官方 Inno Setup 分发不含简中（属社区维护的
; Unofficial 翻译），按用户安装（winget 默认）更没有 Languages\Unofficial 可引用
Name: "chinesesimp"; MessagesFile: "ChineseSimplified.isl"

[CustomMessages]
chinesesimp.CreateDesktopIcon=创建桌面快捷方式(&D)
chinesesimp.LaunchGui=运行 HotHA 管理控制台(&L)
chinesesimp.ViewReadme=查看快速上手文档(&R)

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "附加任务:"
; 开机自启（2026-10-24 需求：托盘常驻）：默认不勾 opt-in；静默安装用 /MERGETASKS="guiautostart" 在默认勾选之外追加
; （/TASKS= 是整体替换默认勾选集，带上它连桌面快捷方式也不建）。随包 README 的无人值守一节与此同口径。
; 计划任务 ONLOGON + /RL HIGHEST + /IT 免密免 UAC（GUI 为 requireAdministrator，Run 键方案每次登录弹 UAC 不可用）
Name: "guiautostart"; Description: "开机自动运行管理控制台（最小化到托盘）(&A)"; GroupDescription: "附加任务:"; Flags: unchecked
; TLS 1.2（决策 4）：只做检测与建议，不自动改全机注册表——仅当用户显式勾选才执行
; hotha tls12 enable（该任务只在 Win7/2008 R2 且未启用时出现）。静默安装用 /MERGETASKS="tls12" 追加。
Name: "tls12"; Description: "启用 TLS 1.2（Win7 / Server 2008 R2 默认未开启，影响数据库加密连接与启用 SSL 的 SMTP 告警邮件）(&T)"; GroupDescription: "附加任务:"; Flags: unchecked; Check: IsTls12Needed

[Files]
; 单包统一 net48 轨（framework-dependent，一个安装包适配 Server 2008 R2 SP1 ~ Server 2025 全部目标系统）：
; agent 目录=全量依赖，cli/gui 的 hotha.exe / HotHA.Gui.exe 平铺装 {app}（同名依赖 DLL 同构建同版本，ignoreversion 覆盖）
Source: "..\dist\legacy48\agent\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\dist\legacy48\cli\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\dist\legacy48\gui\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
#ifdef HasNdp48
; .NET 4.8 离线包：压缩进安装包但不装进 {app}（dontcopy），缺运行时的机器在 PrepareToInstall
; 里 ExtractTemporaryFile 解压到临时目录静默安装（决策 1；+~116 MB 体积属预期）
Source: "redist\{#RedistName}"; Flags: dontcopy
#endif
Source: "README.txt"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
; 许可证随包（GPL-3.0 §4/§6：随程序给接收者一份许可证；第三方库的许可证要求保留版权声明与许可文本）。
; 不加 skipifsourcedoesntexist：文件缺失时让编译报错，不静默缺席
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion

[InstallDelete]
; 安装第一步执行（官方 [InstallDelete] 文档），清理旧版遗留：
; 1) CLI 已改名 hotha.exe——清掉旧产物 Ha.Cli.exe 及其绑定重定向配置（卸载日志里同 RunOnceId
;    的条目会被本次安装的条目替换，最终卸载走 hotha.exe，不受影响）
Type: files; Name: "{app}\Ha.Cli.exe"
Type: files; Name: "{app}\Ha.Cli.exe.config"
; 旧开始菜单「命令行工具 (hotha)」指向已删的 Ha.Cli.exe——Inno 覆盖升级不执行旧卸载器，
; 不再发布的 [Icons] 条目只能在这里清（R3IN-03），否则留死链、且组目录因非空不随卸载删除
Type: files; Name: "{group}\命令行工具 (hotha).lnk"
; 2) 发布物里的非必要产物（INS-22/BLD-08：pdb / 异架构 SNI / 开发配置）——发布物瘦身（需改
;    Directory.Build.props，另行跟进）落地前，这里删除后 [Files] 会原样装回、无副作用；
;    瘦身落地后升级机器即被真正清干净（R3I-06）
Type: files; Name: "{app}\*.pdb"
Type: files; Name: "{app}\Microsoft.Data.SqlClient.SNI.x86.dll"
Type: files; Name: "{app}\Microsoft.Data.SqlClient.SNI.arm64.dll"
Type: files; Name: "{app}\appsettings.Development.json"
; SqlClient 卫星语言目录（dist\legacy48\agent 实查 14 个；BLD-08 瘦身落地前删后装回、无副作用）
Type: filesandordirs; Name: "{app}\cs"
Type: filesandordirs; Name: "{app}\de"
Type: filesandordirs; Name: "{app}\es"
Type: filesandordirs; Name: "{app}\fr"
Type: filesandordirs; Name: "{app}\it"
Type: filesandordirs; Name: "{app}\ja"
Type: filesandordirs; Name: "{app}\ko"
Type: filesandordirs; Name: "{app}\pl"
Type: filesandordirs; Name: "{app}\pt-BR"
Type: filesandordirs; Name: "{app}\ru"
Type: filesandordirs; Name: "{app}\tr"
Type: filesandordirs; Name: "{app}\zh-Hans"
Type: filesandordirs; Name: "{app}\zh-Hant"

[Dirs]
; 只建目录，不追加任何授权（R3I-03 / AGT-01 / SEC-01：users-full 会把 cluster.json（含数据库
; 密码）与 token.txt（集群凭据）在「安装完成 → 服务首次启动」窗口期对全部本地用户可读写）。
; [Dirs] 的 Permissions 参数只能追加授权（官方 [Dirs] 文档），收紧必须由服务侧做：Ha.Agent
; 每次启动经 SecureDirectory.Ensure 把目录 DACL 重建为受保护、仅 SYSTEM 与 Administrators
; （升级旧装同样被覆盖收紧）。Inno 不会撤销旧版已授予的 users-full，靠服务启动兜底。
Name: "{commonappdata}\HotHA"

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
; 命令行入口：不直接指向 hotha.exe（双击控制台程序只打印帮助即退出），改为在安装目录打开
; 命令提示符——敲 hotha 即可用，不污染系统 PATH（hotha.exe 改名的配套决策）
Name: "{group}\HotHA 命令提示符"; Filename: "{cmd}"; WorkingDir: "{app}"; Parameters: "/K cd /d ""{app}"""
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
; 服务安装/升级不在此段（[Run] 无法检查退出码，INS-05）——移入 [Code] 的 CurStepChanged(ssPostInstall)，
; 失败时弹窗且不写版本登记。开机自启与 TLS 1.2 失败无碍主流程，保留在此：
; /TR 的值是任务要执行的整条命令。程序路径带空格（默认安装目录就带），路径自身的引号必须以 \" 写进命令行，
; schtasks 才会把 "C:\Program Files\HotHA\HotHA.Gui.exe" --tray 收成一个参数（任务里 Command 带引号、Arguments 为 --tray）；
; 用 "" 转义或把路径裸着放进外层引号，路径都会在空格处被拆开，schtasks 报「无效参数/选项」，任务建不出来。
; 对安装时所用的管理员账户生效（换账户登录请在控制台「设置」页的「控制台」分组里重新勾选开机自启，随包 README 有说明）
Filename: "{sys}\schtasks.exe"; Parameters: "/Create /F /TN HotHA.GuiAutostart /TR ""\""{app}\{#MyAppExeName}\"" --tray"" /SC ONLOGON /RL HIGHEST /IT"; Flags: runhidden logoutput; Tasks: guiautostart
; TLS 1.2 开启（决策 4：仅用户勾选 tls12 任务时执行；输出进安装日志便于核对改了哪些开关）
Filename: "{app}\hotha.exe"; Parameters: "tls12 enable"; Flags: runhidden logoutput; Tasks: tls12
; C28 修复：postinstall 条目默认 runasoriginaluser——以安装器提权前的「原始用户」非提升令牌
; 走 CreateProcess，对 requireAdministrator 的 GUI 必然报 740「请求的操作需要提升」。
; 改用 runascurrentuser：以安装器自身的提升令牌启动，点完「完成」直接出控制台，无需二次 UAC。
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchGui}"; Flags: nowait postinstall skipifsilent runascurrentuser
; 完成页「查看快速上手文档」复选框：默认不勾；
; 静默安装（skipifsilent）时整个条目不出现。README.txt 随包必装（build\README.txt 在仓库内）
Filename: "{app}\README.txt"; Description: "{cm:ViewReadme}"; Flags: shellexec nowait postinstall skipifsilent unchecked

[UninstallRun]
; 先杀管理控制台 GUI（含子进程树：自启任务拉起的 GUI 可能带子进程，不带 /T 偶发杀不死 →
; 文件锁静默跳过 → 残留半套文件，R3I-08 补 /T 与升级路径对齐）。taskkill 对不存在的进程
; 返回 128，无碍。数据在 ProgramData，不在安装目录——默认保留（防误删用户集群配置），
; InitializeUninstall 里另有显式确认后的 purge-data 入口。RunOnceId 与旧版保持一致：
; 覆盖升级时旧条目被本版同名条目替换（旧版引用 Ha.Cli.exe 的卸载钩子不会残留到最终卸载）。
Filename: "{sys}\taskkill.exe"; Parameters: "/F /T /IM HotHA.Gui.exe"; Flags: runhidden logoutput; RunOnceId: "KillGui"
; 移除开机自启任务（无条件：任务不存在时 schtasks 返回非零无害，防勾过自启的机器卸载后 GUI 复活）
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /F /TN HotHA.GuiAutostart"; Flags: runhidden logoutput; RunOnceId: "DelAutoTask"
Filename: "{app}\hotha.exe"; Parameters: "uninstall"; RunOnceId: "DelSvc"; Flags: runhidden logoutput

[UninstallDelete]
Type: files; Name: "{app}\*.log"

[Registry]
; 只建键（ValueType 缺省 none：创建键、不建值；卸载时整个键随 uninsdeletekey 删除）。
; Version 值改由 [Code] 在服务确认装好后写入（INS-05：原先 [Registry] 在 [Run] 之前写 Version，
; 服务没起来也记成新版本，降级防护会误判「已装到新版」）
Root: HKLM; Subkey: "Software\HotHA"; Flags: uninsdeletekey

[Code]
const
  // VER_NT_WORKSTATION 等产品类型常量是 Inno 内建标识符（官方 GetWindowsVersionEx 示例直接使用）
  SERVICE_STOPPED = 1;         // QueryServiceStatus 的 dwCurrentState
  SC_MANAGER_CONNECT = $0001;
  SERVICE_QUERY_STATUS = $0004;

type
  // advapi32!QueryServiceStatus 的载体（全 DWORD 字段，Longint 等宽；SC_HANDLE 按内核保证
  // 仅 32 位有效，Longint 装载安全）
  TServiceStatus = record
    dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode,
    dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint: Longint;
  end;

function OpenSCManagerW(lpMachineName, lpDatabaseName: String; dwDesiredAccess: Longint): Longint;
  external 'OpenSCManagerW@advapi32.dll stdcall';
function OpenServiceW(hSCManager: Longint; lpServiceName: String; dwDesiredAccess: Longint): Longint;
  external 'OpenServiceW@advapi32.dll stdcall';
function QueryServiceStatus(hService: Longint; var lpServiceStatus: TServiceStatus): Boolean;
  external 'QueryServiceStatus@advapi32.dll stdcall';
procedure CloseServiceHandle(hSCObject: Longint);
  external 'CloseServiceHandle@advapi32.dll stdcall';

var
  // PrepareToInstall 停掉的服务由安装负责兜底：安装未走到 ssPostInstall 就终止（失败/取消/
  // 需重启）时，在 DeinitializeSetup 里尝试拉回，节点不因升级中断裸奔（INS-06）。
  ServiceStoppedBySetup: Boolean;
  InstallCompleted: Boolean;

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

// ---- 系统与补丁探测（预检/摘要页共用） ----

function IsWin61(): Boolean;
var
  ver: TWindowsVersion;
begin
  GetWindowsVersionEx(ver);
  Result := (ver.Major = 6) and (ver.Minor = 1);
end;

// 注册表里的真实 build 号（Win10 1507/1511 识别用）。CurrentBuildNumber 自 Win10 起必存在，
// 比 GetWindowsVersion 更权威（后者官方文档示例在 1507 上返回真实 build 10240，两者互为佐证）。
function GetRegBuildNumber(): Integer;
var
  s: String;
begin
  Result := 0;
  if RegQueryStringValue(HKEY_LOCAL_MACHINE, 'SOFTWARE\Microsoft\Windows NT\CurrentVersion', 'CurrentBuildNumber', s) then
    Result := StrToIntDef(s, 0);
end;

function GetRegMajorVersion(): Integer;
var
  v: Cardinal;
begin
  Result := 0;
  if RegQueryDWordValue(HKEY_LOCAL_MACHINE, 'SOFTWARE\Microsoft\Windows NT\CurrentVersion', 'CurrentMajorVersionNumber', v) then
    Result := v;
end;

// 不支持的系统及原因（R3I-01：把「装不上 .NET 4.8」的系统在预检就拒绝并说明，不再引向
// 「去装 4.8」的死路）。空串 = 支持。MinVersion 已拦 Vista/2008/未打 SP1 的 6.1，这里只补：
//  · Windows 8（6.2.9200 工作站；同为 6.2.9200 的 Server 2012 受支持，用 ProductType 区分）
//  · Windows 10 1507（10240）/ 1511（10586）
function UnsupportedOsReason(): String;
var
  ver: TWindowsVersion;
  build: Integer;
begin
  Result := '';
  GetWindowsVersionEx(ver);
  if (ver.Major = 6) and (ver.Minor = 2) and (ver.ProductType = VER_NT_WORKSTATION) then
    Result := '检测到 Windows 8：HotHA 不支持 Windows 8（.NET Framework 4.8 无法安装，最高只能装到 4.6.1）。' + #13#10 +
              '请升级到 Windows 8.1 / Windows 10 1607 及以后，或改用受支持的服务器系统（Server 2012 起）。'
  else if (ver.Major = 10) or (GetRegMajorVersion() = 10) then
  begin
    build := GetRegBuildNumber();
    if build = 0 then
      build := ver.Build;
    if build = 10240 then
      Result := '检测到 Windows 10 1507（build 10240）：.NET Framework 4.8 无法安装（最高只能装到 4.6.2）。' + #13#10 +
                '请升级到 Windows 10 1607 及以后。'
    else if build = 10586 then
      Result := '检测到 Windows 10 1511（build 10586）：.NET Framework 4.8 无法安装（最高只能装到 4.6.2）。' + #13#10 +
                '请升级到 Windows 10 1607 及以后。';
  end;
end;

// TLS 1.2 需求判定（决策 4）：仅 6.1 系统检测——SCHANNEL 的 TLS 1.2 Client 显式 Enabled=1
// 才算已启用；键不存在即 OS 默认（Win7/2008 R2 默认关闭）。Win8/Server 2012 起默认开启。
function IsTls12Needed(): Boolean;
var
  enabled: Cardinal;
begin
  Result := IsWin61() and
    not (RegQueryDWordValue(HKEY_LOCAL_MACHINE,
      'SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS 1.2\Client',
      'Enabled', enabled) and (enabled = 1));
end;

// SHA-2 代码签名补丁 KB4474419 是否缺失（仅 6.1 有意义）：未打时 NDP48 的签名链验证会失败
// （通常退出码 1603）。CBS Packages 枚举失败按「未知」处理，不告警。
function IsSha2PatchMissing(): Boolean;
var
  packages: TArrayOfString;
  i: Integer;
begin
  Result := False;
  if not IsWin61() then Exit;
  if not RegGetSubkeyNames(HKEY_LOCAL_MACHINE,
    'SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\Packages', packages) then
    Exit;
  for i := 0 to GetArrayLength(packages) - 1 do
    if Pos('KB4474419', packages[i]) > 0 then
      Exit;
  Result := True;
end;

// .NET Framework 4.8 的 Release 值（0 = 无 4.x）。528040 = 4.8 RTM。
function GetNetFxRelease(): Cardinal;
var
  v: Cardinal;
begin
  Result := 0;
  if RegQueryDWordValue(HKEY_LOCAL_MACHINE, 'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full', 'Release', v) then
    Result := v;
end;

// ---- 安装期步骤（PrepareToInstall 的三个子步骤） ----

// 查 HotHA 服务状态码（locale 无关：不走 sc.exe 文本输出——中文系统上状态词被本地化，
// 2026-10-14 实测「重启动」假阴性）。-1 = 服务未装或查询失败，视同无须等待。
function QueryHotHaServiceState(): Integer;
var
  mgr, svc: Longint;
  st: TServiceStatus;
begin
  Result := -1;
  mgr := OpenSCManagerW('', 'ServicesActive', SC_MANAGER_CONNECT);
  if mgr = 0 then Exit;
  svc := OpenServiceW(mgr, 'HotHA', SERVICE_QUERY_STATUS);
  CloseServiceHandle(mgr);
  if svc = 0 then Exit;
  if QueryServiceStatus(svc, st) then
    Result := st.dwCurrentState;
  CloseServiceHandle(svc);
end;

// 停掉会锁待更新文件的 HotHA 组件（INS-06：须在 Inno 的文件占用检查之前——PrepareToInstall
// 先于 CloseApplications 的占用检查被调用，官方 Scripting Events 文档）。返回非空串 = 中止安装
// （此时服务仍在运行，节点不裸奔）。全新安装时服务未装，各步无副作用。
function StopHotHaForUpgrade(): String;
var
  rc, i, state: Integer;
begin
  Result := '';
  // 杀 GUI（/T 树杀：自启任务拉起的 GUI 可能带子进程，不带 /T 偶发杀不死 → 文件锁静默跳过 →
  // 版本混装半更新）。GUI 不存在时返回 128，无碍
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM HotHA.Gui.exe', '', SW_HIDE, ewWaitUntilTerminated, rc);
  Log(Format('PrepareToInstall: taskkill GUI rc=%d', [rc]));
  // 等进程真正消失（taskkill 为异步收尾；rc=128 = 已无该进程）。上限 10 秒
  for i := 1 to 20 do
  begin
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM HotHA.Gui.exe', '', SW_HIDE, ewWaitUntilTerminated, rc);
    if rc = 128 then
      break;
    Sleep(500);
  end;
  if rc <> 128 then
  begin
    Result := '管理控制台进程无法结束（文件被占用）。请手动关闭 HotHA 管理控制台后重新运行安装程序。';
    Exit;
  end;

  // 停服务：net.exe 全路径（R3I-08：与应用侧 ProcessCompat.SystemToolPath 同约定，不留 PATH 投毒面）
  Exec(ExpandConstant('{sys}\net.exe'), 'stop HotHA', '', SW_HIDE, ewWaitUntilTerminated, rc);
  Log(Format('PrepareToInstall: net stop HotHA rc=%d', [rc]));
  // net stop 同步等待完成，但看门狗（sc failure 5s 重启）与服务停止存在竞态：确认进入 STOPPED
  // 再放行，否则拷文件必然撞锁。上限 15 秒
  ServiceStoppedBySetup := True;
  for i := 1 to 30 do
  begin
    state := QueryHotHaServiceState();
    if (state = SERVICE_STOPPED) or (state < 0) then
      break;
    Sleep(500);
  end;
  if (state <> SERVICE_STOPPED) and (state >= 0) then
    Result := 'HotHA 服务未能停止（当前状态码 ' + IntToStr(state) + '）。' + #13#10 +
              '为避免文件占用导致版本混装，安装已中止——服务仍在运行，节点未受影响。' + #13#10 +
              '请检查服务状态（sc query HotHA）后重试。';
end;

// 去掉路径末尾反斜杠（'C:\' 收敛为 'C:'；Inno Pascal 无内建去尾反斜杠函数——AddBackslash/
// RemoveBackslashUnlessRoot 是 ISPP 预处理器函数，[Code] 里不可用）
function TrimDirSlash(const p: String): String;
begin
  Result := p;
  while (Length(Result) > 1) and (Copy(Result, Length(Result), 1) = '\') do
    Delete(Result, Length(Result), 1);
end;

// 目录是否为空（FindFirst 的 '.'/'..' 除外）。
function DirIsEmpty(const dir: String): Boolean;
var
  fr: TFindRec;
begin
  Result := True;
  if FindFirst(TrimDirSlash(dir) + '\*', fr) then
  begin
    repeat
      if (fr.Name <> '.') and (fr.Name <> '..') then
      begin
        Result := False;
        break;
      end;
    until not FindNext(fr);
    FindClose(fr);
  end;
end;

// 本产品旧安装位置判定：目录里有 Ha.Agent.exe 即视为旧安装（PrepareToInstall 先于
// [InstallDelete]/[Files] 执行，旧二进制尚未被替换）。不用 ARP 的 InstallLocation——
// 拼卸载键名依赖 AppId 的双大括号转义语义，返回值形态在文档层无保证。
function IsOurPreviousInstallDir(const dir: String): Boolean;
begin
  Result := FileExists(TrimDirSlash(dir) + '\Ha.Agent.exe');
end;

// {app} 显式 ACL（决策 3）：SYSTEM / Administrators 完全控制，Users 只读执行。
// 为什么不用 [Dirs] Permissions：它只能「追加」授权（官方 [Dirs] 文档），去不掉卷根继承来的
// Authenticated Users:(M) 之类条目；icacls /inheritance:r 才能重设。受托人用 SID 形式（*S-1-5-…）
// 不依赖系统语言。icacls 自 Server 2008 R2 起随系统自带；FAT32/exFAT/网络共享上会失败——
// 正是返回错误串中止的分支。返回非空串 = 中止。
function HardenAppDir(): String;
var
  appDir: String;
  rc: Integer;
begin
  Result := '';
  appDir := ExpandConstant('{app}');
  if Length(TrimDirSlash(appDir)) <= 3 then
  begin
    // 驱动器根目录（如 D:\）：/inheritance:r 会抹掉整盘 ACL，绝不套用
    Result := '安装目录不能是驱动器根目录（' + appDir + '）。请选择子目录。';
    Exit;
  end;
  if not DirExists(appDir) then
  begin
    // 全新目录：先建出来（PrepareToInstall 早于 Inno 建目录的阶段），Inno 后续照常使用
    if not ForceDirectories(appDir) then
    begin
      Result := '无法创建安装目录 ' + appDir + '（请检查权限与磁盘）。';
      Exit;
    end;
  end
  else
  begin
    // 已存在的目录：仅空目录或本产品旧安装位置才收紧——非空的用户自选目录套 /inheritance:r
    // 会抹掉其自定义 ACL（共享目录等），跳过并记日志（摘要页已告知默认目录的 ACL 策略）
    if (not DirIsEmpty(appDir)) and (not IsOurPreviousInstallDir(appDir)) then
    begin
      Log('HardenAppDir: 目录已存在且非空、非本产品旧安装位置，跳过 ACL 收紧: ' + appDir);
      Exit;
    end;
  end;
  if not Exec(ExpandConstant('{sys}\icacls.exe'),
    '"' + appDir + '" /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-32-545:(OI)(CI)RX"',
    '', SW_HIDE, ewWaitUntilTerminated, rc) or (rc <> 0) then
  begin
    Log(Format('HardenAppDir: icacls rc=%d', [rc]));
    Result := '收紧安装目录权限失败（退出码 ' + IntToStr(rc) + '）。' + #13#10 +
              '安装目录须位于本地 NTFS 分区（FAT32/exFAT/网络共享不支持 ACL），请换目录后重试。';
  end
  else
    Log('HardenAppDir: 已收紧 ' + appDir + '（SYSTEM/Administrators 完全控制，Users 只读执行）');
end;

#ifdef HasNdp48
// .NET Framework 4.8 保障（决策 1，内嵌离线包版）：缺运行时则解压静默安装。
// 退出码语义（微软部署指南 guide-for-administrators）：0 成功；3010/1641 成功待重启；
// 1602 用户取消；1603 致命错误（未打 SHA-2 补丁的 6.1 上签名链失败的典型码）；5100 不满足要求。
// 官方 PrepareToInstall 语义：返回非空串 = 在「准备安装」页停止并显示该串（exit 7）；
// NeedsRestart=True 必须同时返回非空串 → exit 8，由 Setup 按当前模式处理重启
// （/NORESTART 时不重启只退出；/VERYSILENT 不带 /NORESTART 会直接重启——无人值守文档已披露）。
function EnsureDotNet48(var NeedsRestart: Boolean): String;
var
  rc: Integer;
  release: Cardinal;
begin
  Result := '';
  if GetNetFxRelease() >= 528040 then
    Exit;
  ExtractTemporaryFile('{#RedistName}');
  Log('PrepareToInstall: .NET 4.8 缺失，运行内嵌离线安装器（静默模式 /q）');
  if not ExecAndLogOutput(ExpandConstant('{tmp}\{#RedistName}'), '/q /norestart', '',
    SW_SHOWNORMAL, ewWaitUntilTerminated, rc, nil) then
  begin
    Result := '.NET Framework 4.8 离线安装器启动失败。请查看安装日志：' + ExpandConstant('{log}');
    Exit;
  end;
  Log(Format('PrepareToInstall: NDP48 rc=%d', [rc]));
  if (rc = 3010) or (rc = 1641) then
  begin
    NeedsRestart := True;
    Result := '.NET Framework 4.8 已安装完成，需要重启 Windows。' + #13#10 + #13#10 +
              '重启后请重新运行本安装程序继续安装 HotHA。' + #13#10 +
              '（静默部署提示：携带 /NORESTART 时本安装包以退出码 8 结束，重启后重跑同一命令即可）';
    Exit;
  end;
  if rc <> 0 then
  begin
    Result := '.NET Framework 4.8 安装失败（退出码 ' + IntToStr(rc) + '）。' + #13#10 + #13#10 +
      'Win7 SP1 / Server 2008 R2 SP1 上的常见原因：' + #13#10 +
      '· 未装 SHA-2 代码签名补丁 KB4474419（签名链验证失败，通常是退出码 1603）——' + #13#10 +
      '  请先安装 KB4474419 与 KB4490628（SHA-2 支持与 servicing stack），再重新运行本安装包；' + #13#10 +
      '· 1602 = 安装被取消；5100 = 系统不满足要求。' + #13#10 + #13#10 +
      '安装日志：' + ExpandConstant('{log}');
    Exit;
  end;
  release := GetNetFxRelease();
  if release >= 528040 then
    Log('PrepareToInstall: .NET 4.8 已就绪 Release=' + IntToStr(release))
  else
    Result := '.NET Framework 4.8 安装程序返回成功，但运行库仍未就绪（Release=' + IntToStr(release) + '）。' + #13#10 +
              '请重启 Windows 后重新运行本安装程序。';
end;
#else
// 未内嵌离线包的构建（编译期可选）：缺运行时时给出明确的下载指引（旧行为，但从预检挪到
// 这里——预检失败 exit 1 与「准备阶段失败」exit 7 的语义分开，且此时已确认系统受支持、
// .NET 4.8 在该系统上可装，不会把 Win8/1507 引向死路，R3I-01）。
function EnsureDotNet48(var NeedsRestart: Boolean): String;
var
  dummy: Cardinal;
begin
  NeedsRestart := False;
  dummy := GetNetFxRelease();
  if dummy >= 528040 then
    Result := ''
  else
    Result := 'HotHA 需要 Microsoft .NET Framework 4.8 或更高版本，本安装包未内嵌其离线安装器。' + #13#10 + #13#10 +
      '请从微软官网下载 NDP48-x86-x64-AllOS-ENU.exe 安装（约 116 MB），完成后重新运行本安装程序。' + #13#10 + #13#10 +
      '构建侧：在仓库 build\ 目录执行 powershell -File build\get-redist.ps1 下载离线包后' + #13#10 +
      '重新运行 publish-all.cmd，即可打出内嵌 .NET 4.8 的安装包。';
end;
#endif

// 准备安装（官方语义：返回非空串 = 停止并显示，exit 7；NeedsRestart=True 且返回非空串 = exit 8）。
// 顺序：先停组件（失败则中止，服务未停、节点不裸奔）→ 收紧 {app} ACL（失败中止，未拷文件）→
// 保障 .NET 4.8。重启后续跑（NeedsRestart 路径）时各步幂等。
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := StopHotHaForUpgrade();
  if Result <> '' then Exit;
  Result := HardenAppDir();
  if Result <> '' then Exit;
  Result := EnsureDotNet48(NeedsRestart);
end;

// 预检（exit 1 语义：Setup failed to initialize）。汇总成一次弹窗（INS-10：逐项弹框即止
// 看不出全部不满足项）。MsgBox 一律 SuppressibleMsgBox（INS-04：[Code] 的 MsgBox 不受
// /SUPPRESSMSGBOXES 抑制，静默部署会挂在弹框上）且先 Log 原因。
function InitializeSetup(): Boolean;
var
  reasons, installed: String;
begin
  Result := True;
  reasons := '';

  // 64 位（ArchitecturesAllowed=x64compatible 已让 Inno 在进 [Code] 前拒绝 32 位，防御性复核）
  if not IsWin64 then
    reasons := reasons + '· 仅支持 64 位 Windows，当前系统是 32 位。' + #13#10;

  // 不支持的系统版本（Win8 / Win10 1507·1511；Vista/2008/未打 SP1 已被 MinVersion 先拦）
  if UnsupportedOsReason() <> '' then
    reasons := reasons + '· ' + UnsupportedOsReason() + #13#10;

  // 降级防护：已装版本高于本包时拒绝——降级会引入
  // 已修复缺陷并有配置版本回退风险。已装版本由 [Code] 在服务装好后写入 HKLM\Software\HotHA\Version。
  installed := '';
  if RegQueryStringValue(HKEY_LOCAL_MACHINE, 'Software\HotHA', 'Version', installed) then
    if CompareVersion4(installed, '{#MyAppVersion}') > 0 then
      reasons := reasons + '· 已安装 HotHA ' + installed + '，高于本安装包 {#MyAppVersion}。降级可能引入已修复的' + #13#10 +
        '  缺陷并导致配置回退。如确需降级，请先卸载当前版本（集群配置默认保留）。' + #13#10;

  if reasons <> '' then
  begin
    Log('InitializeSetup 拒绝安装：' + #13#10 + reasons);
    SuppressibleMsgBox('本机不满足 HotHA 的安装条件：' + #13#10 + #13#10 + reasons,
      mbError, MB_OK, IDOK);
    Result := False;
  end;
end;

// 确认页安装摘要：
// 开始安装前列出将创建的服务/监听端口/配置目录与已检出的环境告警（INS-10：静态文本
// 升级为带本机检测结果）。
function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := MemoDirInfo + NewLine +
            MemoGroupInfo + NewLine +
            MemoTasksInfo + NewLine + NewLine +
            '即将执行的系统变更:' + NewLine +
            '  · 创建 Windows 服务: HotHA（开机自启，运行 Ha.Agent.exe）' + NewLine +
            '  · 可选: 计划任务 HotHA.GuiAutostart（勾选时创建，管理控制台开机驻留托盘）' + NewLine +
            '  · 监听端口: UDP 5390（心跳）/ TCP 5391（跨节点数据，Token 鉴权）' + NewLine +
            '  · 防火墙: 自动放行上述端口（幂等，已放行则跳过）' + NewLine +
            '  · 安装目录 ACL: SYSTEM/Administrators 完全控制，Users 只读执行' + NewLine +
            '  · 配置目录: ' + ExpandConstant('{commonappdata}') + '\HotHA（卸载默认保留）';
  if GetNetFxRelease() < 528040 then
  begin
#ifdef HasNdp48
    Result := Result + NewLine + '  · .NET Framework 4.8: 缺失——安装过程中自动静默安装内嵌离线包（约 1-3 分钟）';
#else
    Result := Result + NewLine + '  · .NET Framework 4.8: 缺失且本包未内嵌离线安装器——安装将在准备阶段停止，须先手工安装';
#endif
  end;
  if IsTls12Needed() then
    Result := Result + NewLine + NewLine +
      '注意: 本机未启用 TLS 1.2（Win7 / Server 2008 R2 默认关闭）:' + NewLine +
      '  数据库加密连接与启用 SSL 的 SMTP 告警邮件会握手失败。建议勾选「启用 TLS 1.2」任务，' + NewLine +
      '  或安装后在命令提示符执行 hotha tls12 enable（修改全机注册表，可用 tls12 disable 撤销）。';
  if IsSha2PatchMissing() then
    Result := Result + NewLine + NewLine +
      '注意: 未检测到 SHA-2 补丁 KB4474419（Win7 / Server 2008 R2 SP1）:' + NewLine +
      '  若本机缺少 .NET Framework 4.8，其离线安装器可能因签名链验证失败（退出码 1603）。' + NewLine +
      '  建议先安装 KB4474419 / KB4490628 再继续。';
end;

// 服务安装/升级（INS-05：[Run] 段无法检查退出码，装失败也显示「完成」）。移到 ssPostInstall
// 以 ExecAndLogOutput 执行并检查退出码：失败时日志 + 非静默弹窗，且不写 HKLM 版本登记——
// 降级防护不会把「文件已拷入但服务未起」的失败安装记成新版本。静默模式的安装退出码仍为 0，
// 无人值守部署应以服务状态（sc query HotHA）为验收（README 无人值守小节已写明）。
procedure InstallServiceStep();
var
  rc: Integer;
begin
  if not ExecAndLogOutput(ExpandConstant('{app}\hotha.exe'),
    'install "' + ExpandConstant('{app}\Ha.Agent.exe') + '"', '',
    SW_SHOWNORMAL, ewWaitUntilTerminated, rc, nil) then
  begin
    Log('ssPostInstall: hotha.exe install 无法启动（文件缺失或被占用）');
    SuppressibleMsgBox('HotHA 后台服务安装程序无法启动（hotha.exe）。' + #13#10 +
      '文件已就位；请查看安装日志：' + ExpandConstant('{log}'), mbError, MB_OK, IDOK);
    Exit;
  end;
  if rc <> 0 then
  begin
    Log(Format('ssPostInstall: 服务安装失败 rc=%d', [rc]));
    SuppressibleMsgBox('HotHA 后台服务安装/升级失败（退出码 ' + IntToStr(rc) + '，输出已记入安装日志）。' + #13#10 + #13#10 +
      '文件已就位，可在排查后于安装目录执行:' + #13#10 +
      '  hotha install "' + ExpandConstant('{app}') + '\Ha.Agent.exe"' + #13#10 + #13#10 +
      '日志: ' + ExpandConstant('{log}') + ' 与 ' + ExpandConstant('{commonappdata}') + '\HotHA\logs\',
      mbError, MB_OK, IDOK);
    Exit;
  end;
  Log('ssPostInstall: 服务安装/升级成功');
  RegWriteStringValue(HKEY_LOCAL_MACHINE, 'Software\HotHA', 'Version', '{#MyAppVersion}');
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  cfg: string;
begin
  if CurStep = ssInstall then
  begin
    // cluster.json 备份轮换（此时服务已停：PrepareToInstall 已完成停机，静止态拷贝）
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
  end
  else if CurStep = ssPostInstall then
  begin
    InstallServiceStep();
    // 走到这里 = 文件已拷完、服务安装已处理：此后再终止不属「升级中断」，无须兜底拉服务
    InstallCompleted := True;
  end;
end;

// Setup 终止前必经（官方 Scripting Events 文档：即使用户中途退出也会调用）。
// 安装未走到 ssPostInstall 就终止（准备阶段失败/取消/需重启）且服务是被本安装停掉的：
// 二进制仍在就尝试拉回——节点不因升级中断裸奔（INS-06）。文件未就位时不硬启动
// （残留服务指向不存在文件只会刷 7000 错误）。失败只记日志。
procedure DeinitializeSetup();
var
  rc: Integer;
begin
  if ServiceStoppedBySetup and (not InstallCompleted) then
  begin
    if FileExists(ExpandConstant('{app}\Ha.Agent.exe')) then
    begin
      Exec(ExpandConstant('{sys}\net.exe'), 'start HotHA', '', SW_HIDE, ewWaitUntilTerminated, rc);
      Log(Format('DeinitializeSetup: 安装未完成，尝试恢复运行 HotHA 服务 rc=%d', [rc]));
    end
    else
      Log('DeinitializeSetup: 安装未完成且 Ha.Agent.exe 不存在，不尝试启动服务');
  end;
end;

// 卸载前询问是否同时清除集群数据（INS-12：此前 purge-data 只能卸载前手工执行，卸载器无入口）。
// 时机在文件删除之前（hotha.exe 仍在；本机 Inno 6.7.3 实测卸载顺序：InitializeUninstall →
// usAppMutexCheck → usUninstall → [UninstallRun] → 删文件 → usPostUninstall）。
// R3IN-01：SuppressibleMsgBox 只被 /SUPPRESSMSGBOXES 抑制、/VERYSILENT 不抑制——无人值守
// 卸载若漏带参数会挂在弹框上。UninstallSilent() 在 /SILENT 与 /VERYSILENT 下均为 True
// （实测），静默模式直接不询问，路径在机制上闭合；数据保留（不删）是安全默认。
// R3IN-02：purge-data 的自保护守卫拒绝在服务运行中清数据（运行中删除会让服务立即换用新的
// 随机 Token、与对端失去联系且无法自愈）——选「是」后先停服务并等到 STOPPED 再删，否则
// 用户选了「不可恢复删除」实际被 CLI 静默拒绝。停不下时如实告知，不静默跳过。
function InitializeUninstall(): Boolean;
var
  rc, i, state: Integer;
begin
  Result := True;
  if UninstallSilent() then
  begin
    Log('InitializeUninstall: 静默卸载，不询问数据删除（默认保留）');
    Exit;
  end;
  if SuppressibleMsgBox('是否同时删除 HotHA 的集群配置与状态数据？' + #13#10 + #13#10 +
      ExpandConstant('{commonappdata}\HotHA（含 cluster.json、token.txt、日志）') + #13#10 + #13#10 +
      '选「是」将不可恢复地删除上述数据（等价于先执行 hotha purge-data --yes）；' + #13#10 +
      '选「否」保留数据，重装/升级后可继续使用（默认）。',
      mbConfirmation, MB_YESNO, IDNO) = IDYES then
  begin
    Exec(ExpandConstant('{sys}\net.exe'), 'stop HotHA', '', SW_HIDE, ewWaitUntilTerminated, rc);
    Log(Format('InitializeUninstall: net stop HotHA rc=%d', [rc]));
    // net stop 同步返回，但看门狗（sc failure 5s 重启）与停止存在竞态：确认 STOPPED 再删。
    // 服务未装（state<0）也放行——已手工卸服的机器上 purge 不受守卫阻拦
    state := QueryHotHaServiceState();
    for i := 1 to 30 do
    begin
      if (state = SERVICE_STOPPED) or (state < 0) then
        break;
      Sleep(500);
      state := QueryHotHaServiceState();
    end;
    if (state = SERVICE_STOPPED) or (state < 0) then
    begin
      ExecAndLogOutput(ExpandConstant('{app}\hotha.exe'), 'purge-data --yes', '',
        SW_SHOWNORMAL, ewWaitUntilTerminated, rc, nil);
      Log(Format('InitializeUninstall: purge-data rc=%d', [rc]));
    end
    else
    begin
      Log(Format('InitializeUninstall: 服务未能停止（状态码 %d），跳过数据删除', [state]));
      SuppressibleMsgBox('HotHA 服务未能停止，集群数据未被删除（服务运行中删除配置会让本节点' + #13#10 +
        '立即失去与对端节点的联系）。数据保留在 ' + ExpandConstant('{commonappdata}') + '\HotHA，' + #13#10 +
        '可稍后手动执行: net stop HotHA 后运行 hotha purge-data --yes', mbError, MB_OK, IDOK);
    end;
  end;
end;
