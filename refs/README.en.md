# Reference projects (refs/)

**English** | [简体中文](README.md)

Similar open-source repositories consulted during HotHA development; all are shallow clones (`--depth 1`), **gitignored and not committed**. Data verified on 2026-10-19 (GitHub API: stars / latest push).

The projects below are grouped into four sections by how they map onto the HotHA architecture; when reading the code, a good starting point is "which HotHA layer does this correspond to".

## ha-stack/ — Classic Linux two-node hot-standby stack (same conceptual model)

| Directory | Project | Star | Latest push | Corresponding HotHA layer | Reference focus |
|---|---|---|---|---|---|
| keepalived | [acassen/keepalived](https://github.com/acassen/keepalived) | 4.7k | 2026-10-18 | VIP failover (VipManager) | VRRP state machine, timing of gratuitous ARP broadcasts, Master→Backup demotion conditions |
| corosync | [corosync/corosync](https://github.com/corosync/corosync) | 1.2k | 2026-09 | UDP heartbeat channel (HeartbeatChannel) | Token-ring timeout for declaring a peer dead, membership failure detection, authentication and encryption |
| pacemaker | [ClusterLabs/pacemaker](https://github.com/ClusterLabs/pacemaker) | 1.2k | 2026-10-16 | ClusterEngine state machine | Mature Init→Negotiate→Primary/Standby state machine shape, fencing decisions (compare with the three split-brain-protection conditions) |
| drbd | [LINBIT/drbd](https://github.com/LINBIT/drbd) | 727 | 2026-10-19 | Data replication layer (SyncProvider) | Synchronous/asynchronous replication protocols, catch-up transfer after a disconnect and reconnect |
| drbd-utils | [LINBIT/drbd-utils](https://github.com/LINBIT/drbd-utils) | 95 | Active | Same as above (user-space tools) | Configuration model, CLI interaction design (compare with hotha) |
| healthchecks | [healthchecks/healthchecks](https://github.com/healthchecks/healthchecks) | 10.3k | 2026-09 | Heartbeat-loss alerting | Dead man's switch pattern, alert escalation chain, grace period design |

## db-ha/ — Database high-availability layer

| Directory | Project | Star | Latest push | Relation to HotHA | Reference focus |
|---|---|---|---|---|---|
| patroni | [patroni/patroni](https://github.com/patroni/patroni) | 8.8k | 2026-10-17 | The de facto standard for PostgreSQL HA | DCS-based leader election, failover decisions, watchdog split-brain prevention |
| proxysql | [sysown/proxysql](https://github.com/sysown/proxysql) | 6.9k | 2026-10-19 | MySQL failover | Proxy-layer health probing, read/write splitting, failover procedure |
| postgres-operator | [zalando/postgres-operator](https://github.com/zalando/postgres-operator) | 5.3k | 2026-10-19 | K8s PostgreSQL clusters (a more distant reference) | Declarative cluster orchestration, role label management |
| repmgr | [EnterpriseDB/repmgr](https://github.com/EnterpriseDB/repmgr) | 1.7k | 2026-10-02 | The same approach as HotHA's PostgreSQL engine | Streaming-replication failover, witness arbiter nodes |
| dbsyncer | [86dbs/DBSyncer](https://github.com/86dbs/DBSyncer) (Gitee 3.6k) | 949 | 2026-10-19 | Heterogeneous database synchronization (no HA) | Comprehensive Chinese documentation, MySQL binlog parsing and multi-target synchronization |

## file-sync/ — File synchronization and backup

| Directory | Project | Star | Latest push | Corresponding HotHA layer | Reference focus |
|---|---|---|---|---|---|
| syncthing | [syncthing/syncthing](https://github.com/syncthing/syncthing) | 88.1k | 2026-08 | Real-time file synchronization (FileSync) | Block-level delta indexing, change-event debouncing, conflict-copy policy |
| rclone | [rclone/rclone](https://github.com/rclone/rclone) | 56.2k | 2026-03 | File transfer (TransferChannel) | Transfer verification/retry/rate limiting, large-file chunking |
| unison | [bcpierce00/unison](https://github.com/bcpierce00/unison) | 5.5k | 2026-09 | Bidirectional synchronization | Bidirectional-sync conflict detection algorithm |
| restic | [restic/restic](https://github.com/restic/restic) | 35.8k | 2026-08 | Backup | Snapshot deduplication, encryption, locking and concurrency safety |
| kopia | [kopia/kopia](https://github.com/kopia/kopia) | 14.0k | 2026-08 | Backup + GUI | Scheduler design, CLI+GUI dual form (same structure as HotHA) |

## windows-tools/ — Running as Windows services

| Directory | Project | Star | Latest push | Corresponding HotHA layer | Reference focus |
|---|---|---|---|---|---|
| winsw | [winsw/winsw](https://github.com/winsw/winsw) | 14.4k | 2026-07 | Ha.Agent service host | .NET Windows service wrapper, failure-restart policy, log redirection |

## Maintenance

- To refresh a repository to the latest: `git -C refs/<group>/<name> pull --ff-only` (shallow clones can be pulled directly)
- Command template for the first clone: `git -c core.longpaths=true clone --depth 1 --single-branch <url> refs/<group>/<name>`

## Not included (rejected during the original survey)

High-star but stalled/archived; recorded only, not cloned (clone them with the template above if you need one):

- alibaba/otter 8.1k★ (stalled since 2024-05), orchestrator 5.8k★ (archived; the community moved to the percona fork)
- lsyncd 6.0k★ (the most similar file-synchronization project, but no commits in the last two years), Duplicati 10.5k★ (no pushes since 2024-06), NSSM (frozen in 2017; WinSW is the active alternative)
