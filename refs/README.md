# 参考项目（refs/）

[English](README.en.md) | **简体中文**

HotHA 开发期间参考过的同类开源仓库，均为浅克隆（`--depth 1`），**已 gitignore、不入库**。数据核实于 2026-10-19（GitHub API：star / 最近推送）。

以下按与 HotHA 架构的对应关系分四组；看代码时建议从「对应 HotHA 的哪一层」入手。

## ha-stack/ — Linux 双机热备经典栈（概念同型）

| 目录 | 项目 | Star | 最近推送 | 对应 HotHA 的层 | 参考重点 |
|---|---|---|---|---|---|
| keepalived | [acassen/keepalived](https://github.com/acassen/keepalived) | 4.7k | 2026-10-18 | VIP 漂移（VipManager） | VRRP 状态机、免费 ARP 广播时机、Master→Backup 降级条件 |
| corosync | [corosync/corosync](https://github.com/corosync/corosync) | 1.2k | 2026-09 | UDP 心跳通道（HeartbeatChannel） | 令牌环超时判死、成员失效检测、认证加密 |
| pacemaker | [ClusterLabs/pacemaker](https://github.com/ClusterLabs/pacemaker) | 1.2k | 2026-10-16 | ClusterEngine 状态机 | Init→协商→主/备 的成熟状态机形态、fencing 决策（对照防脑裂三条件） |
| drbd | [LINBIT/drbd](https://github.com/LINBIT/drbd) | 727 | 2026-10-19 | 数据复制层（SyncProvider） | 同步/异步复制协议、断线重连后续传 |
| drbd-utils | [LINBIT/drbd-utils](https://github.com/LINBIT/drbd-utils) | 95 | 活跃 | 同上（用户态工具） | 配置模型、CLI 交互设计（对照 hotha） |
| healthchecks | [healthchecks/healthchecks](https://github.com/healthchecks/healthchecks) | 10.3k | 2026-09 | 心跳失联告警 | dead man's switch 范式、告警升级链、宽限期设计 |

## db-ha/ — 数据库高可用层

| 目录 | 项目 | Star | 最近推送 | 与 HotHA 的关系 | 参考重点 |
|---|---|---|---|---|---|
| patroni | [patroni/patroni](https://github.com/patroni/patroni) | 8.8k | 2026-10-17 | PG HA 事实标准 | DCS 选主、故障转移决策、watchdog 防脑裂 |
| proxysql | [sysown/proxysql](https://github.com/sysown/proxysql) | 6.9k | 2026-10-19 | MySQL 故障转移 | 代理层健康探测、读写分离、故障切换流程 |
| postgres-operator | [zalando/postgres-operator](https://github.com/zalando/postgres-operator) | 5.3k | 2026-10-19 | K8s PG 集群（参考面较远） | 声明式集群编排、角色标签管理 |
| repmgr | [EnterpriseDB/repmgr](https://github.com/EnterpriseDB/repmgr) | 1.7k | 2026-10-02 | 与 HotHA PG 引擎同思路 | 流复制故障转移、witness 仲裁节点 |
| dbsyncer | [86dbs/DBSyncer](https://github.com/86dbs/DBSyncer)（Gitee 3.6k） | 949 | 2026-10-19 | 异构 DB 同步（无 HA） | 中文文档齐全、MySQL binlog 解析与多目标同步 |

## file-sync/ — 文件同步与备份

| 目录 | 项目 | Star | 最近推送 | 对应 HotHA 的层 | 参考重点 |
|---|---|---|---|---|---|
| syncthing | [syncthing/syncthing](https://github.com/syncthing/syncthing) | 88.1k | 2026-08 | 文件实时同步（FileSync） | 块级 delta 索引、变更事件去抖、冲突副本策略 |
| rclone | [rclone/rclone](https://github.com/rclone/rclone) | 56.2k | 2026-03 | 文件传输（TransferChannel） | 传输校验/重试/限速、大文件分块 |
| unison | [bcpierce00/unison](https://github.com/bcpierce00/unison) | 5.5k | 2026-09 | 双向同步 | 双向同步冲突检测算法 |
| restic | [restic/restic](https://github.com/restic/restic) | 35.8k | 2026-08 | 备份 | 快照去重、加密、锁与并发安全 |
| kopia | [kopia/kopia](https://github.com/kopia/kopia) | 14.0k | 2026-08 | 备份 + GUI | 调度器设计、CLI+GUI 双形态（与 HotHA 同构） |

## windows-tools/ — Windows 服务化

| 目录 | 项目 | Star | 最近推送 | 对应 HotHA 的层 | 参考重点 |
|---|---|---|---|---|---|
| winsw | [winsw/winsw](https://github.com/winsw/winsw) | 14.4k | 2026-07 | Ha.Agent 服务宿主 | .NET Windows 服务包装、失败重启策略、日志重定向 |

## 维护

- 刷新某仓库到最新：`git -C refs/<组>/<名> pull --ff-only`（浅克隆可直接 pull）
- 首次克隆命令模板：`git -c core.longpaths=true clone --depth 1 --single-branch <url> refs/<组>/<名>`

## 未收录（当时调研的剔除名单）

高 star 但已停更/归档，仅记录不克隆（需要时按上面的模板自行克隆）：

- alibaba/otter 8.1k★（2024-05 停滞）、orchestrator 5.8k★（已归档，社区转 percona fork）
- lsyncd 6.0k★（最同型的文件同步，但近两年无提交）、Duplicati 10.5k★（2024-06 后停推）、NSSM（2017 冻结，WinSW 是活跃替代）
