# CLAUDE.md

**简体中文** | [English](CLAUDE.en.md)

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## 项目概览

HotHA：Windows 双机热备软件，虚拟 IP 高可用 + 数据库同步（MySQL 5.7/8.0 原生复制、SQL Server 2012~2022 日志传送、PostgreSQL 10~17 流复制）+ 文件实时同步，无共享存储。产品形态 = 单个 Inno Setup 中文安装包（后台服务 HotHA + 管理控制台 GUI + CLI `hotha`）。仓库已按 GPL-3.0 公开开源；面向用户的文档是中英双语的 [README.md](README.md) / [README.en.md](README.en.md) 与 [docs/TESTING.md](docs/TESTING.md) / [docs/TESTING.en.md](docs/TESTING.en.md)；开发向说明 [tools/UxShots/README.md](tools/UxShots/README.md)、[refs/README.md](refs/README.md) 同样各有英文版。改动其一须同步另一语言版本。

- [1.md](1.md)：原始需求任务书，最高纪律在第四章「实现真实性」：**禁止任何假实现**（空方法、占位代码、只搭界面不接逻辑均不算完成）；标记「已完成」必须附实测证据；交付汇报逐条区分「已实现并验证 / 部分实现 / 未实现」。
- 测试层级与验证结论见 [docs/TESTING.md](docs/TESTING.md)（中英双语，面向公开仓库的读者）。

## 常用命令

```powershell
# 构建（三轨全编译；注意 Ha.Gui.Tests 不在 slnx 内，需单独 test 时自行构建）
dotnet build HotHA.slnx

# 单元/集成测试（Ha.Tests 双轨：net10 全量 + net48 验证 Fx 兼容层）。
# 两条轨必须串行、各自带 -f：不带 -f 会并行起两个 testhost 抢固定端口（见下方「本机测试前置」）
dotnet test tests/Ha.Tests -f net10.0-windows
dotnet test tests/Ha.Tests -f net48                                  # 仅 .NET Framework 轨
dotnet test tests/Ha.Tests -f net10.0-windows --filter "FullyQualifiedName~VipManagerTests"   # 单个测试类

# WPF 冒烟测试（net10、SelfContained win-x64，STA）
dotnet test tests/Ha.Gui.Tests

# 发布（net10 开发产物 + net48 安装包目录）并打包单一安装器（需 Inno Setup 6 的 ISCC）
build\publish-all.cmd
```

e2e 与基准脚本在 `build/` 的三个子目录（PowerShell 5.1 兼容，多数依赖 `dist/agent` 已发布、多数需提权）。会改动系统状态的脚本接了宿主机保护 [host-guard.ps1](build/host-guard.ps1)：本机装有真实 HotHA 服务或配置时默认拒跑，须显式 `-Force`。

- 单机双进程模拟双机（`build/e2e/`）：[e2e-test.ps1](build/e2e/e2e-test.ps1)（杀主→备接管）、[e2e-matrix-s245.ps1](build/e2e/e2e-matrix-s245.ps1)（S2 心跳阻断 / S4 断电 / S5 双主收敛）、[e2e-failback-test.ps1](build/e2e/e2e-failback-test.ps1)、[e2e-quorum-test.ps1](build/e2e/e2e-quorum-test.ps1)、[e2e-files-test.ps1](build/e2e/e2e-files-test.ps1)、[e2e-ops-test.ps1](build/e2e/e2e-ops-test.ps1)、[bench-impact.ps1](build/e2e/bench-impact.ps1)（业务影响基准）
- 数据库真实引擎（Docker）：`build/dbtest/*-docker.ps1` 起容器 → `build/dbtest/dbtest-verify-*.ps1` / [e2e-db-pg.ps1](build/e2e/e2e-db-pg.ps1) / [e2e-db-mysql.ps1](build/e2e/e2e-db-mysql.ps1)
- 安装器 e2e（静默装/卸载/覆盖升级，须提权）：[e2e-installer-test.ps1](build/e2e/e2e-installer-test.ps1)
- Hyper-V 双 VM 故障注入矩阵（`build/hyperv/`）：先 [hyperv-provision.ps1](build/hyperv/hyperv-provision.ps1) 供应，再 [e2e-hyperv-matrix.ps1](build/hyperv/e2e-hyperv-matrix.ps1)

GUI 视觉验收用 [tools/UxShots](tools/UxShots/README.md)（进程内离屏渲染出 PNG；屏幕捕获对 WPF 不可靠，只信这一条通道）。

## 本机测试前置（重要坑）

跑 `Ha.Tests` 前先停真实服务：`Stop-Service HotHA`（或 `sc stop HotHA`）。原因：真实服务的控制管道 `hotha-control` 同名抢占连接，且管道 DACL 拒绝非提权 testhost，否则约 9 个管道用例必红（失败形态：`NamedPipeClientStream.ConnectInternal` 抛 UnauthorizedAccessException——连接层即失败，与被测逻辑无关）。

另有四个测试编写约定（2026-10 实测踩坑）：

1. **双轨勿并发跑**：`dotnet test tests/Ha.Tests`（无 -f）会并行起 net10/net48 两个 testhost 抢固定 UDP 心跳端口（25390+ 系）。验证须分轨串行：先 `-f net10.0-windows` 再 `-f net48`。
2. **新测试类碰 `SyncRuntime`/`NodeStateStore`/固定端口/Provider 的静态 `EventSink`，或 `new ClusterEngine`，必须挂 `[Collection("EnvSensitive")]`，并在 `InitializeAsync` 里把 `HOTHA_CONFIG_DIR` 指到自己的临时目录、`DisposeAsync` 原样恢复（不得置 null，见 `TestEnv`）**：这些都是进程级状态，不挂集合的类会与 EnvSensitive 里的类并行并互相污染——SyncRuntime 被清空造成对方假失败（如 Watcher 增量用例 15s 超时红）；真引擎经 `HOTHA_CONFIG_DIR` 写 node-state，会写进当时正独占配置目录的别的类里（2026-11-28 实测：SQL Server 备机启动读到别的类写的 `LastRole=Primary`，游标标记被静默清掉）。另外 xunit 集合内的执行顺序跟着程序集的类型顺序走，挪动测试文件会改变调度，会把这类问题从偶发变成必发。排查偶发失败：带 `--logger trx` 跑，按开始时间找出与失败用例时间段重叠的其它用例。
3. **引擎类新测试用独立端口段**（25440/25450/25460/25470-25471/25477/25490-25496 已占用），协商等待预算 ≥20s（net48 满载并行时 15s 偶发不够）。
4. **测试文件按被测模块放子目录**：`tests/Ha.Tests/` 下为 `Support`（测试基础设施）、`Core`、`Cli`、`Control`、`Engine`、`Net`、`Files`、`MySql`、`PostgreSql`、`SqlServer`。新测试按主被测对象归位，命名空间统一仍是 `Ha.Tests`（`--filter` 按类名即可）。

## 架构

运行时通道与依赖方向（跨多文件才能看出的全景）：

```
GUI (HotHA.Gui.exe) ─┐
CLI (hotha)         ─┼─ 命名管道 hotha-control（JSON 行）→ Ha.Agent ControlServer（Windows 服务 HotHA）
                     │        UDP 5390 心跳（双向 1s，5 次丢失判死）
Ha.Agent ────────────┼─        TCP 5391 跨节点数据传输（Token 鉴权）
  ├─ ClusterEngine   │   状态机 Init→Negotiate→Primary|Standby；按职责拆成 EngineObservation（观测）/
  │                  │   RolePlanner（判定）/ TransitionExecutor（串行执行）/ TransitionJournal（变更日志）
  ├─ SyncProviderHost│   防脑裂三条件：心跳丢失 + ping 见证可达 + ping 对端 IP 不通，缺一不切
  ├─ ControlServer   │   （无仲裁降级：宁可不接管也不脑裂）
  └─ CompositeProviderFactory
```

- 分层：`Ha.Core`（契约 ISyncProvider/ISyncTransfer/控制协议、配置模型、支撑件）← `Ha.Net`（HeartbeatChannel/VipManager/TransferChannel/ControlClient）← `Ha.Sync.*`（Provider）与 `Ha.Agent`（服务宿主）。`Ha.Gui`/`Ha.Cli` 只依赖 Core+Net；引擎不引用具体 Provider。
- **新增数据库适配器**：新建 `src/Ha.Sync.X` 项目（含 Provider+Factory+AdminClient+SqlText+EventSink），被 `Ha.Agent.csproj` 引用即被 `CompositeProviderFactory` 反射发现——但单文件 bundle 名单（[CompositeProviderFactory.cs](src/Ha.Agent/Composition/CompositeProviderFactory.cs) 中硬编码的 `Ha.Sync.*` 程序集名数组）**须同步添加**，否则单文件发布后该 Provider 不被发现。
- Provider 的 `EventSink` 是 internal：只允许 Provider 内部发布事件（限频防刷），仓库级 `InternalsVisibleTo Ha.Tests` 供测试断言。
- 运行时数据：`%ProgramData%\HotHA\`（cluster.json 配置、token.txt 集群 Token、logs\）；`HOTHA_TOKEN` 环境变量可覆盖。双机配对：向导里的一次性配对码（在线，推荐），或 `hotha pair export/import`（离线；导出文件含 Token，视角互换角色取反）。
- VIP：netsh 附加地址 + SendArp 免费广播；双主防护：Epoch 代次 + 节点名字典序。
- 安装器：Inno Setup 6（[installer.iss](build/installer.iss)），`PrivilegesRequired=admin`；预检 64 位 + .NET Fx 4.8（Release≥528040）；postinstall 用 `runascurrentuser`（提权令牌直接启动 GUI，修复过 740 错误）。

## 三轨多目标（构建体系关键约定）

三轨 = `net10.0-windows`（现代轨）/ `net48`（Win7~8.1、Server 2008 R2+）/ `net462`（Server 2008 SP2 地板）。所有 `src/` 项目三轨同源编译。

- **版本唯一事实源** = [Directory.Build.props](Directory.Build.props) 的 `<Version>`；`publish-all.cmd` 读它传 `/DMyAppVersion`。禁止在 csproj/installer/README 重复硬编码版本。该文件必须保存为 **UTF-8 带 BOM**（供 cmd 内 PowerShell XML 解析按 UTF-8 读）。
- [Directory.Build.targets](Directory.Build.targets)：net4x 兼容补给层（ReferenceAssemblies、Bcl.AsyncInterfaces、System.Text.Json 等），放 targets 而非 props 是因为 props 先于 csproj 求值、读不到 TargetFramework。
- PolySharp 仅在 `Ha.Core` 生成且 public，其余项目经 ProjectReference 消费同一份 polyfill 类型——若各库各嵌副本，`InternalsVisibleTo` 的 Ha.Tests 会见到多份 Index/Range 触发 CS8356。
- net10/net4x 分轨引用模式：net10 用 NuGet 包（EventLog/ServiceController/System.Management），net4x 用框架程序集 `<Reference>`；Npgsql 按 TFM 分版本（10.x 仅 net10；net4x 锁 8.0.8，最后一个支持 .NET Fx 的版本线）。改包版本时注意注释里的 NU1605 传递依赖下限。
- 单文件/SelfContained/RID 属性只在 `publish-all.cmd` 按轨传入，不常驻 csproj（否则连带 net4x 轨强制 RID）。
- 产物（2026-10 起单包化，用户决定）：**交付 = 单一 `dist/HotHA-Setup-x.y.z.exe`**（统一打包 net48 轨，一个包适配 Server 2008 R2 SP1 ~ Server 2025，目标机需 .NET Fx 4.8+，安装器内置预检与引导）；`dist/agent|gui|cli`（net10 单文件）仅开发/本机 e2e 用，不进安装器；net462 轨仍可编译（csproj 三轨保留供 Ha.Tests 覆盖 Fx 兼容层）但不再发布。
- 随包许可证文件：安装器把仓库根的 `LICENSE`（装为 `LICENSE.txt`）与 `THIRD-PARTY-NOTICES.txt` 装进 `{app}`（[installer.iss](build/installer.iss) 的 [Files] 段）。第三方声明由 [third-party-notices.ps1](build/third-party-notices.ps1) 按 `dist/legacy48/*/*.deps.json` 与 NuGet 缓存里的 nuspec 生成，`publish-all.cmd` 收尾时以 `-Check` 核对，不一致即构建失败；依赖变更后先发布、再重新生成并提交。遇到脚本 `$LicenseTexts` 表外的许可证时它会报错，须先把该许可证的全文加进表里。

## 编码与脚本约定

- `build/` 下 PowerShell 脚本须兼容 Windows PowerShell 5.1（无 `Start-Process -Environment` 等）；`publish-all.cmd` 保持纯 ASCII（cmd 按 OEM 936 代码页解析，非 ASCII 会乱码）。PS 5.1 把无 BOM 的 UTF-8 当 ANSI 读（中文全乱码、正则失配）——`build/` 脚本须保存为 UTF-8 **带 BOM**，读 Agent 日志（UTF-8 无 BOM 落盘）须显式 `-Encoding UTF8`。
- `build/` 的布局：安装器输入与 `publish-all.cmd`、`host-guard.ps1` 在根；测试脚本按用途在 `e2e/`、`dbtest/`、`hyperv/`。子目录里的脚本求仓库根要上两级 `$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent`，引宿主机保护写 `. (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')`，互调别的脚本走 `$root\build\<子目录>\<脚本>.ps1`。
- 源码注释为中文，风格重「为什么」：大量记录实测教训（如 NU1605 探测、单文件 bundle 反射发现、CS0104 撞名），改动前先读所在文件头注释，不要与已踩过的坑对抗。
- 部分注释按章节号或条目号引用开发期的内部工作文档：两份界面设计规格（「规格 1/2」「规格 2/2」）、引擎设计说明（「DESIGN §x」）、代码审计的缺陷编号（「审计缺陷 Cn」）、评审轮次的条目编号（「GUI-nn」「R3G-nn」）。这些文档只在开发期内部使用，不随仓库发布；引用处的编号只作维护者索引，不是缺失的文件。
- 临时验证脚本放 `.ai_temp/`（已 gitignore），用完删除；`dist/`、`TestResults/` 均不入库。
- WPF：`GridViewColumn` 不支持 `Width="*"`（启动即崩）；带初值的控件事件可能在 `InitializeComponent` 内触发（末段字段尚 null，需 guard）。
