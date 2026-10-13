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
├── Ha.Gui               WPF 中文管理控制台（仪表盘 + 四步向导 + 事件日志）
└── Ha.Cli               命令行工具（install/uninstall/status/failover/selftest/vip）
tests/Ha.Tests           xUnit 测试
build/                   发布脚本 + Inno Setup 中文安装器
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

# 测试
dotnet test tests/Ha.Tests

# 发布（单文件 EXE）
build\publish-all.cmd

# 打包安装器（需 Inno Setup 6）
iscc build\installer.iss
```

两台服务器各装一份 → 打开管理控制台 → 四步向导（一台选「做主」、另一台选「做备」）→ 业务改用虚拟 IP 访问。

## 端口

| 端口 | 用途 |
|---|---|
| UDP 5390 | 心跳 |
| TCP 5391 | 跨节点数据传输（Token 鉴权） |
| 命名管道 hotha-control | GUI/CLI ↔ 服务控制 |
