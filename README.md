# HotHA 双机热备

[English](README.en.md) | **简体中文**

Windows 双机热备（高可用）软件：**虚拟 IP 高可用 + 数据库同步 + 文件同步**，无共享存储（两机各自独立硬盘）。两台服务器组成主备集群，主机故障时虚拟 IP 与受保护的业务在秒级切到备机，数据库与文件持续保持同步。

## 功能特性

- **虚拟 IP 漂移**：UDP 心跳判活，主机故障后备机自动接管虚拟 IP，客户端访问地址不变。
- **防脑裂**：心跳丢失 + 见证可达 + 对端不通三个条件同时成立才切换，缺一不切。
- **数据库同步**：MySQL（5.7 / 8.0）、SQL Server（2012 ~ 2022）、PostgreSQL（10 ~ 17），走数据库自身的复制机制，不锁表、不拖慢业务。
- **文件实时同步**：主到备实时推送，周期全量比对兜底，覆盖初始全量、增量、断线补同步、删除与重命名。
- **图形管理控制台 + 命令行**：全中文向导，一次性配对码两步建集群；`hotha` 命令行便于自动化。
- **单一安装包**：一个 EXE 适配 Windows Server 2008 R2 SP1 ~ Server 2025、Win7 SP1 ~ Win11，内嵌 .NET Framework 4.8 离线安装器。

## 系统要求

| 项目 | 要求 |
| --- | --- |
| 操作系统 | 64 位 Windows Server 2008 R2 SP1 ~ Server 2025、Windows 7 SP1 ~ Windows 11 |
| 运行时 | .NET Framework 4.8（安装包可自动安装） |
| 节点数 | 2 台（一主一备），同一网段 |
| 其他 | 两台机器各自独立硬盘，无需共享存储 |

明确不支持：Windows 8（非 8.1）、Windows 10 1507 / 1511、Server 2008（非 R2）、Windows Vista、全部 32 位系统——这些系统装不上 .NET Framework 4.8，安装器会在预检时说明原因并拒绝安装。

## 快速开始

### 1. 下载安装

从 [Releases](https://github.com/BG8CFB/hot-standby/releases) 下载 `HotHA-Setup-x.y.z.exe`，两台服务器各安装一份（需要管理员权限）。安装完成后后台服务 `HotHA` 自动启动。

### 2. 创建与加入集群

1. 第一台服务器打开管理控制台，运行「配置集群」向导（菜单「更多 ▸ 配置集群」），第一步选「本机做主节点」：选择心跳网卡、填写见证地址（通常是网关）、设置虚拟 IP 及绑定网卡、添加要保护的数据库与文件目录。向导只配置本机，不需要预先知道对端地址。
2. 向导的最后一步会显示**一次性配对码**（8 位，30 分钟内有效，单次使用）。对端加入之前，配对码过期或丢失时，可以在主窗口上方的提示条里点「出示配对码」重新签发，不必重跑向导。
3. 第二台服务器运行向导，选择「加入现有集群」，填入第一台的 IP 与配对码。心跳、虚拟 IP、同步任务、集群 Token 全部自动对齐，无需手工复制文件。
4. 把业务访问地址改为虚拟 IP，保护即生效。

### 3. 无人值守安装（运维）

```bat
HotHA-Setup-x.y.z.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG /DIR="C:\Program Files\HotHA"
```

- `/SUPPRESSMSGBOXES` 必带：`/VERYSILENT` 仍会弹出安装 / 卸载期的错误框（如文件被占用），不带会一直挂起等待点击。
- `/NORESTART` 必带：需要重启时（如刚装完内嵌的 .NET 4.8），不带 `/NORESTART` 的 `/VERYSILENT` 会直接重启机器。
- 开机自启控制台与启用 TLS 1.2 两项任务默认不勾，桌面快捷方式任务默认勾选。要开机自启加 `/MERGETASKS="guiautostart"`；Win7 / 2008 R2 自动启用 TLS 1.2 加 `/MERGETASKS="tls12"`（可逗号并列）。不要用 `/TASKS=` 做这两件事：它只选中列出的任务、其余全部取消，桌面快捷方式也不会再创建。
- 退出码：`0` 成功；`1` 初始化失败（系统不支持、降级防护等预检不过）；`5` 安装中取消或中止；`7` 准备阶段失败（.NET 4.8 装不上等）；`8` 需重启后重跑。
- 退出码 0 不代表服务已就位（服务安装失败时退出码仍为 0），部署脚本应以 `sc query HotHA` 显示 `Running` 作为最终验收。
- 静默卸载：`unins000.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART`。集群数据默认保留；要删除数据须手动执行 `hotha purge-data`。

## 核心机制

- **心跳**：UDP 1 秒间隔双向发送，连续 5 次丢失判定对端失效。
- **仲裁**：ping 见证地址（如网关）连续 3 次可达，且 ping 对端 IP 不通，才执行接管；没有仲裁就不切换，杜绝脑裂。
- **VIP 漂移**：netsh 附加地址 + SendArp 免费广播，秒级生效。
- **双主防护**：Epoch 代次 + 节点名字典序，后启动者收敛让位。
- **数据库同步**：
  - MySQL：原生异步复制，GTID 优先，5.7 / 8.0 语法自动适配。
  - SQL Server：日志传送（BACKUP LOG → RESTORE WITH NORECOVERY）。
  - PostgreSQL：原生流复制（pg_basebackup 种子 + 流式增量 + pg_promote 接管）。
- **文件同步**：FileSystemWatcher + 防抖批处理实时推送，周期全量比对兜底。
- **业务影响控制**：同步的带宽、磁盘 IO、CPU 均可设上限；初始全量同步支持限速与分批；同步滞后如实显示并告警。

## 切换与回切

- **切换归因**：每次角色切换都留下结构化原因（启动协商 / 心跳超时 / 见证仲裁 / 手动切换 / 强制接管 / 自动回切 / 对端指令 / 双主收敛），界面与日志均可查。
- **回切默认手动**：接管后反向同步立即建立，数据从新主机自动追平到原主机；`Failback.Policy=Auto` 才自动回切（前提：对端稳定 + 数据追平 + 偏差校验通过）。
- **回切偏差校验**：`Failback.VerifyBeforeSwitch=true`（默认）时，回切前检测被动侧是否存在权威侧没有的多余或更新文件；超过 `Failback.DeviationFiles`（默认 0，零容忍）即阻断并列出差异，人工对齐后自动放行。`hotha failover --force` 可越过，数据面风险由操作者承担。
- **多见证仲裁**：`Heartbeat.WitnessAddresses`（附加见证列表，任一可达即视为有仲裁）、`Heartbeat.ProbeTimeoutMs`（探测超时，默认 2000 ms）。
- **隔离检测（可选）**：`Heartbeat.StopAppsWhenIsolated=true` 时，主机在「对端与见证都不可达」的情况下主动停止受控服务并释放虚拟 IP——宁可停机也不脑裂；网络恢复后自动还原。默认关闭。
- **受控服务三段式停止**：依赖闭包逆序停止 → 优雅停止 → 超时强杀进程树；启动时对称恢复被停止的依赖服务。
- **校验日志**：文件任务每次全量比对在 `logs\verify-{任务}.log` 落一条结构化记录。
- **配置版本迁移**：cluster.json 带 `Version` 字段，读取时自动迁移到当前版本，覆盖升级无需手工处理。

## 双机配对（Token 同步）

两个节点靠同一个**集群 Token** 互相认证（256 位随机数，以 64 个十六进制字符表示，存于 `%ProgramData%\HotHA\token.txt`，可用 `HOTHA_TOKEN` 环境变量覆盖）。两台机器各自安装后 Token 是随机的、互不相同，必须配对，否则会出现 401、心跳互拒、同步与对端命令全部失败。

1. **在线配对码（推荐）**：即上文「创建与加入集群」的流程。配置与 Token 经传输端口（TCP 5391）下发，全程无需拷文件。
2. **离线配置文件**（对端网络暂不可达时）：在「出示配对码」窗口点「两台服务器连不通？」后面的「导出对端配置文件…」，或在第一台执行 `hotha pair export`。把导出的文件拷到第二台后二选一：
   - 覆盖到第二台的 `%ProgramData%\HotHA\cluster.json`，然后执行 `hotha stop && hotha start`，服务启动时自动采纳 Token；
   - 或在第二台执行 `hotha pair import <文件>`，立即采纳并写入配置。

安全提示：导出的配置文件**含 Token**（等同于集群通信凭据），请用安全途径拷贝、不要放在共享目录；导入后 Token 字段即清除，只保留在 `token.txt`。节点间的传输通道是明文 HTTP，只做鉴权（集群 Token；配对时为一次性配对码）、不做传输加密，两台服务器请部署在可信的网络里（例如独立的直连网）。

## 端口与防火墙

安装器自动创建入站规则（重复安装时自愈）。跨节点之间有硬件防火墙或网段隔离时，按下表人工放行：

| 端口 / 协议 | 方向 | 用途 |
| --- | --- | --- |
| UDP 5390（可配） | 双向 | 集群心跳（附加链路各有自己的端口） |
| TCP 5391（可配） | 双向 | 跨节点数据传输与协调命令（Token 鉴权） |
| ICMP Echo | 本机 → 见证 / 对端 | 仲裁探测（禁 ICMP 的环境可用 `WitnessProbeMode=Tcp` 替代） |
| 命名管道 hotha-control | 本机 | 控制台 / 命令行 ↔ 后台服务（无网络暴露面） |

## 网络冗余与仲裁配置

- **心跳双链路**（`Heartbeat.ExtraLinks`）：附加独立收发链路（如业务网与直连网各一条），任一链路收到心跳即判定对端在线——单网卡或单交换机故障不会误判。
- **传输多地址换路**（`TransferAddresses`）：主地址连接失败时自动按序切换到备选地址（如直连网卡 IP），同步不因单网卡故障而中断。
- **VIP 备用网卡**（`Vip.FailoverAdapterName`）：主网卡断开、缺失或 DHCP 时，虚拟 IP 改挂到备用网卡。
- **TCP 见证探活**（`Heartbeat.WitnessProbeMode=Tcp` + `WitnessTcpPort`）：禁 ICMP 的虚拟化或云环境用 TCP 连接探测见证，连接被拒也算可达。
- **心跳集群名校验**：心跳报文的集群名与本地配置不符时直接拒收，防止两套集群配线错接或同网段互扰。

## 架构

```text
src/
├── Ha.Core              契约层：配置模型 / ISyncProvider / ISyncTransfer / 控制协议
├── Ha.Net               网络：UDP 心跳通道 / VIP 管理（netsh + 免费 ARP）/ 控制管道客户端
├── Ha.Agent             Windows 服务：集群引擎（状态机 / 仲裁 / VIP 漂移）/ Provider 托管 / 控制服务端 / 跨节点传输
├── Ha.Sync.Files        文件同步 Provider
├── Ha.Sync.MySql        MySQL 同步 Provider
├── Ha.Sync.SqlServer    SQL Server 同步 Provider
├── Ha.Sync.PostgreSql   PostgreSQL 同步 Provider
├── Ha.Gui               WPF 管理控制台（概览 / 同步任务 / 事件 / 设置 + 配置集群向导 + 配对码）
└── Ha.Cli               命令行工具 hotha
tests/Ha.Tests           xUnit 测试，按被测模块分目录
tests/Ha.Gui.Tests       WPF 冒烟测试
build/                   publish-all.cmd + Inno Setup 安装器；e2e/、dbtest/、hyperv/ 放测试脚本
tools/UxShots            控制台离屏截图工具（开发与视觉验收用）
```

跨模块只经公开接口交互：`Ha.Gui` / `Ha.Cli` 只依赖 `Ha.Core` + `Ha.Net`，集群引擎不引用任何具体数据库适配器。新增一种数据库只需新建 `Ha.Sync.X` 项目实现 `ISyncProvider`，不改引擎代码（同时把程序集名加入 [CompositeProviderFactory.cs](src/Ha.Agent/Composition/CompositeProviderFactory.cs) 的名单，否则单文件发布后不会被发现）。

## 从源码构建

```powershell
dotnet build HotHA.slnx

# 单元 / 集成测试：两条目标轨必须串行（并行会争抢固定心跳端口）
dotnet test tests/Ha.Tests -f net10.0-windows
dotnet test tests/Ha.Tests -f net48
dotnet test tests/Ha.Gui.Tests

# 发布并打包安装器（需要 Inno Setup 6 的 ISCC）
build\publish-all.cmd
```

- 源码三轨多目标编译：net10.0-windows、net48、net462。安装包统一打包 net48 轨；`dist\agent|gui|cli`（net10 单文件）仅供开发与本机 e2e 使用，不进安装包。
- 安装包内嵌的 .NET Framework 4.8 离线安装器需先在仓库执行一次 `powershell -ExecutionPolicy Bypass -File build\get-redist.ps1` 下载（约 116 MB）；未下载时编出的安装包改为「提示去微软官网下载」。
- 随包的第三方组件声明 `THIRD-PARTY-NOTICES.txt` 由 `build\third-party-notices.ps1` 按发布产物生成；升级依赖后先运行 `build\publish-all.cmd`，再运行该脚本重新生成并提交，然后重跑 `build\publish-all.cmd`（它收尾时会核对这份声明，核对不过即构建失败）。
- 运行 `Ha.Tests` 前先停止本机正在运行的真实服务（`Stop-Service HotHA`）：服务的控制管道与测试用例同名，会抢占连接。
- 测试结果与验证记录见 [测试与验证](docs/TESTING.md)。
- 语言：管理控制台、安装向导与命令行输出只有简体中文；开发笔记（`1.md`、`CLAUDE.md`、`AGENTS.md`）同为中文，英文概览见 [README.en.md](README.en.md)、[CLAUDE.en.md](CLAUDE.en.md) 与[测试与验证（英文）](docs/TESTING.en.md)。

## 许可证

[GPL-3.0](LICENSE)。许可证全文随安装包附送（安装目录下的 `LICENSE.txt`）；本仓库是 HotHA 的对应源码，Releases 里的安装包由对应标签下的源码构建。

安装包随附的第三方 NuGet 组件（MIT 与 PostgreSQL 许可证）的版权声明与许可全文列在 [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)，该文件随安装包装入安装目录。安装器内嵌的 .NET Framework 4.8 离线安装器是微软官方可再分发组件；安装器中文语言文件（`build/ChineseSimplified.isl`）来自 [kira-96/Inno-Setup-Chinese-Simplified-Translation](https://github.com/kira-96/Inno-Setup-Chinese-Simplified-Translation)。
