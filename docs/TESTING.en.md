# Testing

**English** | [简体中文](TESTING.md)

This document describes how HotHA is verified — the test layers, what each covers, and the current results. For commands to reproduce, see the [README](../README.en.md#building-from-source).

## Test layers

| Layer | Scope | How to run | Current result (v1.4.1) |
| --- | --- | --- | --- |
| Unit / integration tests | Contracts, configuration models and migration, control protocol, cluster engine state machine, VIP management, transfer channel, the three database adapters, file synchronization | `dotnet test tests/Ha.Tests -f net10.0-windows`, then `-f net48` (one after the other) | 1834 cases: 1816 passed / 0 failed / 18 skipped |
| GUI smoke tests | State mapping and rendering of the WPF console's pages, dialogs, and wizards | `dotnet test tests/Ha.Gui.Tests` | 342 / 342 passed |
| Single-host e2e | Two processes on one machine simulating a pair: kill-and-takeover, heartbeat blackout, power loss, dual-primary convergence, failback, file sync, operational commands | `build/e2e/*.ps1` | Passed |
| Real database engines | MySQL 5.7 / 8.0 / 8.4, PostgreSQL 10 – 17, and SQL Server 2012 / 2022 in Docker or portable instances | `build/dbtest/*.ps1`, `build/e2e/e2e-db-*.ps1` | Passed |
| Two-VM matrix | Fault injection on two Hyper-V or VMware virtual machines: install, pairing, power loss, network cut, adapter failure, full disk, rejoin and catch-up, uninstall and upgrade | `build/hyperv/*.ps1` (Hyper-V scripts; the one-off environment scripts of the VMware round are not published with the repository) | Passed |
| Impact benchmark | Database throughput and file I/O with synchronization on versus off | `build/e2e/bench-impact.ps1` | Passed |

The 18 skipped cases are opt-in tests that need a real database container (14) or a real engine (4). They do not run by default; start the containers with the `build/dbtest` scripts and trigger them separately.

v1.4.1 changed only wording, comments, bundled files, and the version number — no engine or sync logic. The unit/integration and GUI smoke layers were re-run on v1.4.1 (results in the table above); the other four layers keep their v1.4.0 results and were not re-run. The v1.4.1 installer was additionally checked on a Windows Server 2016 virtual machine: a silent in-place upgrade from v1.4.0 (service, version registration, the bundled license files, the task switches of unattended installation) and a silent uninstall.

## Measured results for key scenarios

The figures below come from fault-injection runs on two virtual machines (Windows Server 2016):

| Scenario | Measured result |
| --- | --- |
| Active server loses power → standby takes over | Takeover once all three conditions hold (heartbeat lost + witness reachable + peer unreachable); VIP moves in 78 ms to 1 s |
| Active node's service process is killed | The watchdog restarts it within about 4 seconds and the heartbeat recovers before witness confirmation completes, so no takeover is triggered |
| Heartbeat link blocked while the peer still answers pings | The standby reports "all heartbeats lost but peer reachable", does not take over, and waits for manual handling — no dual primary |
| Original active server returns as standby | No automatic failback; `hotha failover --yes` fails back manually in about 70 ms |
| Dual-primary conflict | The side with the lower epoch yields; both sides converge to the same view |
| Standby disk fills up | The service stays alive, heartbeats stay healthy, the cluster does not split, and a disk-watermark alert fires |
| File synchronization | Copies on the standby match within seconds of a write on the active server |
| MySQL / PostgreSQL / SQL Server replication | Real-time writes reach the standby within seconds; after a power-loss takeover the new active server accepts writes and the original one catches up automatically on return |

## Conventions for contributors

- `tests/Ha.Tests` has two target frameworks (net10.0-windows and net48). **Run them one after the other**: in parallel they contend for fixed heartbeat ports.
- Stop the real service (`Stop-Service HotHA`) before running `Ha.Tests`: the service's control pipe has the same name as some tests use and takes over the connections.
- Test classes that use the cluster engine, fixed ports, or process-level state must carry `[Collection("EnvSensitive")]` and point `HOTHA_CONFIG_DIR` at their own temporary directory during initialization.
- Give new engine tests their own port range, and allow at least 20 seconds for negotiation waits.
- Place test files under `tests/Ha.Tests/` in the subdirectory of the module under test: `Core`, `Cli`, `Control`, `Engine`, `Net`, `Files`, `MySql`, `PostgreSql`, or `SqlServer`.

## License

This document is released under the same [GPL-3.0](../LICENSE) terms as the project's code.
