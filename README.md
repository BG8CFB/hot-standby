# HotHA 双机热备

Windows 双机热备软件：**虚拟 IP 高可用 + 数据库同步 + 文件同步**，无共享存储（两机独立硬盘）。

## 架构（模块化）

```
src/
├── Ha.Core              契约层：配置模型 / ISyncProvider / ISyncTransfer / 控制协议
├── Ha.Net               网络：UDP 心跳通道 / VIP 管理(netsh+免费ARP) / 控制管道客户端
├── Ha.Agent             Windows 服务：集群引擎(状态机/仲裁/VIP漂移) / Provider托管 / 控制服务端 / 跨节点传输(HTTP)
├── Ha.Sync.Files        文件同步 Provider（FileSystemWatcher + 周期全量比对）
├── Ha.Sync.MySql        MySQL 同步 Provider（5.7/8.0 原生复制托管，GTID 优先）
├── Ha.Sync.SqlServer    SQL Server 同步 Provider（2012~2022 日志传送托管）
├── Ha.Sync.PostgreSql   PostgreSQL 同步 Provider（10~17 流复制托管）
├── Ha.Gui               WPF 中文管理控制台（概览 / 任务 / 事件 / 设置四页 + 创建与加入向导 + 一次性配对码）
└── Ha.Cli               命令行工具（install/uninstall/status/failover/selftest/vip/tls12）
tests/Ha.Tests           xUnit 测试，按被测模块分目录（Core / Cli / Control / Engine / Net / Files / MySql / PostgreSql / SqlServer）
tests/Ha.Gui.Tests       WPF 冒烟测试
build/                   publish-all.cmd + Inno Setup 中文安装器；e2e/、dbtest/、hyperv/ 三个目录放测试脚本
tools/UxShots            管理控制台离屏截图工具（仅开发与视觉验收用）
```

## 核心逻辑（行业标准）

- **心跳**：UDP 1s 间隔双向对发，连续 5 次丢失判死。
- **仲裁**：网关见证（ping 网关连续 3 次）+ 对端 IP 不通 → 才接管；无仲裁不切，杜绝脑裂。
- **VIP 漂移**：netsh 附加地址绑定 + SendArp 免费广播，秒级生效。
- **双主防护**：Epoch 代次 + 节点名字典序仲裁，后启动者收敛让位。
- **数据库同步**（三大数据库全版本适配）：
  - MySQL：原生异步复制（GTID 优先，5.7/8.0 语法自动适配）。
  - SQL Server：日志传送（BACKUP LOG → RESTORE WITH NORECOVERY），2012~2022 全版本兼容。
  - PostgreSQL：原生流复制（pg_basebackup 种子 + 流式增量 + pg_promote 接管），10~17 全版本。
- **文件同步**：主→备实时推送（Watcher + 防抖批处理），周期全量比对兜底。

## 快速开始

```powershell
# 构建
dotnet build HotHA.slnx

# 测试：两条目标轨必须串行（并跑会抢固定心跳端口），另有一组 WPF 冒烟测试
dotnet test tests/Ha.Tests -f net10.0-windows
dotnet test tests/Ha.Tests -f net48
dotnet test tests/Ha.Gui.Tests

# 一键发布 + 打包安装器（单一安装包）
build\publish-all.cmd
```

发布产物为**单一安装包**（同一份源码多目标编译，安装器统一打包 net48 轨，一个包适配全部目标系统）：

| 目标框架 | 适用系统 | 产物 |
| --- | --- | --- |
| net48 目录发布（AnyCPU，需 .NET Fx 4.8+） | Server 2008 R2 SP1 ~ Server 2025 / Win7 SP1 ~ Win11 | `dist\HotHA-Setup-<版本>.exe` |

出厂自带 .NET Framework 4.8 的系统：客户端 Win10 1903 起、服务器 Server 2022 起（Server 2019 出厂为
4.7.2）；其余系统无需手工预装——安装包内嵌
NDP48 离线安装器（构建前在仓库执行一次 `powershell -ExecutionPolicy Bypass -File build\get-redist.ps1` 下载，
约 116MB），缺运行时的机器在安装过程中自动静默安装，需要重启时会提示、重启后重跑安装包继续；
未内嵌时编出的安装包退回「提示去微软官网下载」行为。**明确不支持**（.NET Framework 4.8 装不上，
安装器会在预检说明原因后拒绝）：Windows 8（非 8.1）、Windows 10 1507/1511、Server 2008（非 R2）、
Vista、全部 32 位。`dist\agent|gui|cli`（net10 单文件）仅供开发与本机 e2e 脚本使用，不进安装器。
源码仍三轨多目标编译（net10/net48/net462；Ha.Tests 只跑前两轨，net462 仅作 Fx 兼容层的编译期回归），
不再按系统出多份安装器。Server 2008 R2 / Win7 默认未启用 TLS 1.2：安装时可在「附加任务」勾选自动启用，
或装好第一台后执行一次 `hotha tls12 enable`（改的是全机注册表，`hotha tls12 disable` 可撤销）。

### 无人值守安装（运维）

```bat
HotHA-Setup-x.y.z.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG /DIR="C:\Program Files\HotHA"
```

- `/SUPPRESSMSGBOXES` 必带：`/VERYSILENT` 仍会显示安装/卸载期错误框（如文件被占用），不带会挂起等待点击
- `/NORESTART` 必带：需要重启时（如刚装完内嵌 .NET 4.8），不带 `/NORESTART` 的 `/VERYSILENT` 会直接重启机器
- 可选任务默认全不勾：开机自启控制台加 `/TASKS="guiautostart"`；Win7/2008R2 自动开 TLS 1.2 加 `/TASKS="tls12"`（可逗号并列）
- 常见退出码：`0` 成功；`1` 初始化失败（系统不支持/降级防护等预检不过）；`5` 安装中取消/中止；`7` 准备阶段失败（.NET 4.8 装不上等）；`8` 需重启后重跑（典型：刚静默装完 .NET 4.8）
- 退出码 0 不代表服务已就位（服务安装失败时安装退出码仍为 0），部署脚本应以 `sc query HotHA` 显示 Running 为最终验收
- 静默卸载：`unins000.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART`（集群数据默认保留；卸载器在静默模式下不询问删除数据，要删数据须装前/卸后手动执行 `hotha purge-data`）

两台服务器各装一份 → 第一台（主节点）跑向导建集群（**向导只配置本机**：心跳 IP/端口、见证、VIP、同步任务——
不询问对端地址）→ 完成时弹**一次性配对码**（之后也可在主页「对端节点」卡片点「添加对端」随时签码）→ 第二台向导
选「加入现有集群」填第一台 IP + 配对码即可（心跳/VIP/同步任务/Token 全部自动对齐；第一台无需预知第二台地址——
**对端地址在加入时刻自动获取并回写**）→ 业务改用
虚拟 IP 访问。

## 双机配对（Token 同步）

两节点互相认证靠同一个**集群 Token**（64 位随机值，存于 `%ProgramData%\HotHA\token.txt`，可用 `HOTHA_TOKEN` 环境变量覆盖）。
两台机器各自装完软件后 Token 是**随机不一致**的，不做配对会出现互 401、心跳互拒、同步与对端命令全部失败。
配对按 Token 从一台机传到另一台完成，推荐路径：

1. **在线配对码（推荐，向导内置）**：主节点向导完成时自动弹一次性配对码（8 位，30 分钟内有效、单次使用、
   错 5 次作废）；对端机器向导第二步选「加入现有集群」，填主节点 IP + 配对码点「连接并获取配置」——
   镜像配置（视角互换、角色取反）与 Token 经传输端口安全下发，本机自动采纳并热加载，全程无需拷文件。
2. **离线配置文件（对端网络暂不可达时）**：配对码弹窗内「改用离线方式：导出配置文件…」，或第一台完成向导后
   `hotha pair export` 导出（文件已自动注入本机 Token、视角互换、角色取反）。拷到第二台后二选一：
   - 拷到第二台 `%ProgramData%\HotHA\cluster.json`（覆盖），随后 `hotha stop && hotha start` —— 服务启动时自动采纳 Token；
   - 或在第二台执行 `hotha pair import <该文件>`（立即采纳并写入配置）。

手工兜底：直接拷贝 `token.txt` 到对端同路径，或两机设置相同的 `HOTHA_TOKEN` 环境变量。
安全提示：配对码只在传输端点校验换取配置（换取成功即作废）；导出的配置文件**含 Token（等于集群通信凭据）**，
用安全途径拷贝、勿放共享目录；导入后 Token 字段即清，只保留在 `token.txt`，不随配置文件扩散。

## 切换与回切策略

- **切换归因**：每次角色切换在快照/事件留下结构化归因（启动协商 / 心跳超时 / 见证仲裁 / 弱仲裁 /
  手动倒换 / 强制接管 / 自动回切 / 对端指令 / 双主收敛），GUI 切换记录前缀显示、日志可检索。
- **回切默认手动 + 反向追平自动**：接管后反向同步立即建立（数据从新主→原主自动追平）；
  `Failback.Policy=Auto` 才自动回切（门控：对端稳定 + 数据追平 + 偏差校验）。
- **回切偏差校验（防数据丢失闸门）**：`Failback.VerifyBeforeSwitch=true`（默认）时，
  回切/倒换前检测被动侧相对权威侧的**多余/更新文件**（故障窗口的越权写入）——超过
  `Failback.DeviationFiles`（默认 0=零容忍）即阻断并输出差异清单，人工对齐后自动放行；
  `hotha failover --force` 可越过（操作者自担数据面风险）。
- **多见证仲裁**：`Heartbeat.WitnessAddresses`（附加见证列表，任一可达=有仲裁）+
  `Heartbeat.ProbeTimeoutMs`（探测超时，默认 2000ms）。
- **隔离检测（可选）**：`Heartbeat.StopAppsWhenIsolated=true` 时，主节点「对端+见证双不可达」
  （可能被隔离、对端正接管）→ 主动停受控服务并释放 VIP（宁停不脑裂
  ）；网络恢复自动还原。默认 false。
- **受控服务三段式停止**：依赖闭包逆序停 → 优雅停 → 超时强杀进程树（WMI 查 PID + 进程树击杀）；
  启动时对称恢复被停的依赖服务。
- **校验日志**：文件任务每次全量比对在 `logs\verify-{任务}.log` 落一条结构化记录
  （模式/耗时/两侧规模/推送/删除/SHA 复验不一致数）。
- **配置版本迁移**：cluster.json 带 `Version`，读取时自动迁移到当前版（v0 旧字段归一），
  保存时推进版本号——覆盖升级保留配置无需手工处理。

## 端口与防火墙清单

安装器自动创建入站规则（幂等自愈），跨节点有硬件防火墙/网段隔离时按此清单人工放行：

| 端口/协议 | 方向 | 用途 |
|---|---|---|
| UDP 5390（可配） | 双向 | 集群心跳（含附加链路各自端口） |
| TCP 5391（可配） | 双向 | 跨节点数据传输与协调命令（Token 鉴权） |
| ICMP Echo | 本机 → 见证/对端 | 仲裁探测（可用 `WitnessProbeMode=Tcp` 替代禁 ICMP 环境） |
| 命名管道 hotha-control | 本机 | GUI/CLI ↔ 服务控制（无网络面） |

## 网络冗余与仲裁配置

- **心跳双链路**（`Heartbeat.ExtraLinks`）：附加独立收发链路（业务网+直连网各一条），
  任一链路收到心跳即判对端在线——单网卡/单交换机故障不误判死亡。
- **传输多地址换路**（`TransferAddresses`）：数据传输主地址（对端 IP）连接失败时自动按序
  切换备选地址（如直连网卡 IP），同步不因单网卡故障中断。
- **VIP 备用网卡**（`Vip.FailoverAdapterName`）：主网卡 Down/缺失/DHCP 时 VIP 改挂备用网卡。
- **TCP 见证探活**（`Heartbeat.WitnessProbeMode=Tcp` + `WitnessTcpPort`）：禁 ICMP 的
  虚拟化/云环境用 TCP 连接探测判见证可达（连接被拒也算可达——RST 应答即证明路由与主机存活）。
- **心跳集群名校验**（报文 `Cluster` 字段 + 配置 `Name`）：两套集群配线错接/同广播域互扰时
  集群名不符的心跳直接拒收（HMAC 防伪造之外的第二道配线防护）。
- **丢包统计按链路分窗**：双链路下各自独立统计，界面显示最差链路丢包率（如实反映劣化面）。

## 端口

| 端口 | 用途 |
|---|---|
| UDP 5390 | 心跳 |
| TCP 5391 | 跨节点数据传输（Token 鉴权） |
| 命名管道 hotha-control | GUI/CLI ↔ 服务控制 |
