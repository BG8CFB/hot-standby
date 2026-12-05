# HotHA — Hot Standby for Windows

**English** | [简体中文](README.md)

Hot standby (high availability) software for Windows: **virtual IP failover + database replication + file synchronization**, with no shared storage (each server keeps its own disks). Two servers form an active/standby pair; when the active server fails, the virtual IP and the protected workload move to the standby within seconds while databases and files stay in sync.

## Features

- **Virtual IP failover**: UDP heartbeats detect failure; the standby takes over the virtual IP automatically, so clients keep using the same address.
- **Split-brain protection**: a takeover happens only when the heartbeat is lost, a witness is reachable, and the peer is unreachable — all three at once. If any condition is missing, nothing switches.
- **Database replication**: MySQL (5.7 / 8.0), SQL Server (2012 – 2022), and PostgreSQL (10 – 17), using each database's own replication mechanism — no table locks, no slowdown of the production workload.
- **Real-time file synchronization**: push replication from active to standby with periodic full comparison as a safety net; covers initial full sync, incremental changes, catch-up after a disconnect, deletions, and renames.
- **GUI console and command line**: a Simplified Chinese step-by-step wizard pairs two servers with a one-time pairing code in two steps; the `hotha` CLI suits automation.
- **Single installer**: one EXE for Windows Server 2008 R2 SP1 through Server 2025 and Windows 7 SP1 through Windows 11, with the offline .NET Framework 4.8 installer bundled.

## Requirements

| Item | Requirement |
| --- | --- |
| Operating system | 64-bit Windows Server 2008 R2 SP1 – Server 2025, Windows 7 SP1 – Windows 11 |
| Runtime | .NET Framework 4.8 (installed automatically by the setup program) |
| Nodes | 2 servers (one active, one standby) on the same subnet |
| Storage | Each server uses its own local disks; no shared storage |

Not supported: Windows 8 (not 8.1), Windows 10 1507 / 1511, Server 2008 (not R2), Windows Vista, and all 32-bit systems. .NET Framework 4.8 cannot be installed on these, and the setup program explains why and stops during its pre-check.

## Quick start

### 1. Download and install

Download `HotHA-Setup-x.y.z.exe` from [Releases](https://github.com/BG8CFB/hot-standby/releases) and install it on both servers (administrator rights required). The background service `HotHA` starts automatically after installation.

### 2. Create and join a cluster

1. On the first server, open the management console and run the **Configure cluster** wizard (menu **More ▸ Configure cluster**); in the first step choose **Set up this server as the active node**. Then pick the heartbeat adapter, enter a witness address (usually the gateway), set the virtual IP and its adapter, and add the databases and folders to protect. The wizard configures only this server; it does not need the peer's address.
2. The last step of the wizard shows a **one-time pairing code** (8 characters, valid for 30 minutes, single use). Until the peer has joined, a code that has expired or been lost can be reissued from **Show pairing code** in the alert bar at the top of the main window, without rerunning the wizard.
3. On the second server, run the wizard, choose **Join an existing cluster**, and enter the first server's IP and the pairing code. Heartbeat, virtual IP, sync tasks, and the cluster token are aligned automatically — no manual file copying.
4. Point your applications at the virtual IP. Protection is now active.

### 3. Unattended installation (operations)

```bat
HotHA-Setup-x.y.z.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG /DIR="C:\Program Files\HotHA"
```

- Always pass `/SUPPRESSMSGBOXES`: even with `/VERYSILENT`, error boxes during install or uninstall (for example, files in use) still appear and wait forever for a click.
- Always pass `/NORESTART`: when a restart is needed (for example, right after the bundled .NET 4.8 is installed), `/VERYSILENT` without `/NORESTART` reboots the machine immediately.
- Launching the console at startup and enabling TLS 1.2 are off by default; the desktop shortcut task is checked by default. Add `/MERGETASKS="guiautostart"` for the former and `/MERGETASKS="tls12"` for the latter on Win7 / 2008 R2 (comma-separate to combine). Do not use `/TASKS=` for these: it selects only the tasks you list and deselects the rest, so the desktop shortcut is no longer created.
- Exit codes: `0` success; `1` initialization failed (unsupported OS, downgrade protection, or another failed pre-check); `5` cancelled or aborted during installation; `7` preparation failed (.NET 4.8 could not be installed, etc.); `8` rerun required after a restart.
- Exit code 0 does not mean the service is ready (it is still 0 when the service installation fails). Deployment scripts should treat `sc query HotHA` reporting `Running` as the final acceptance check.
- Silent uninstall: `unins000.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART`. Cluster data is kept by default; run `hotha purge-data` to delete it.

## How it works

- **Heartbeat**: UDP, sent both ways once a second; the peer is declared dead after 5 consecutive misses.
- **Quorum**: a takeover requires the witness (such as the gateway) to answer 3 consecutive pings while the peer's IP does not answer. Without a quorum there is no switchover, which prevents split-brain.
- **VIP failover**: netsh address assignment plus SendArp gratuitous broadcasts; takes effect within seconds.
- **Dual-primary protection**: an epoch counter plus node-name ordering; the later starter yields.
- **Database replication**:
  - MySQL: native asynchronous replication, GTID preferred, with 5.7 / 8.0 syntax handled automatically.
  - SQL Server: log shipping (BACKUP LOG → RESTORE WITH NORECOVERY).
  - PostgreSQL: native streaming replication (pg_basebackup seeding + streaming increments + pg_promote on takeover).
- **File synchronization**: FileSystemWatcher with debounced batch pushes, plus a periodic full comparison as a safety net.
- **Impact control**: bandwidth, disk I/O, and CPU used by synchronization are all configurable; the initial full sync supports rate limiting and batching; replication lag is shown as is and alerted on.

## Switchover and failback

- **Switch attribution**: every role change records a structured reason (startup negotiation, heartbeat timeout, witness quorum, manual switchover, forced takeover, automatic failback, peer command, dual-primary convergence), visible in the console and the logs.
- **Failback is manual by default**: after a takeover, reverse replication starts immediately and data catches up from the new active server to the original one. Automatic failback happens only with `Failback.Policy=Auto` (gated on: peer stable + data caught up + deviation check passed).
- **Failback deviation check**: with `Failback.VerifyBeforeSwitch=true` (the default), HotHA checks before failing back whether the passive side holds extra or newer files that the authoritative side does not have. If the count exceeds `Failback.DeviationFiles` (default 0, zero tolerance) the failback is blocked and the differences are listed; it proceeds automatically once they are resolved. `hotha failover --force` overrides this, and the data risk is yours.
- **Multiple witnesses**: `Heartbeat.WitnessAddresses` (a list of additional witnesses; any one reachable counts as quorum) and `Heartbeat.ProbeTimeoutMs` (probe timeout, default 2000 ms).
- **Isolation detection (optional)**: with `Heartbeat.StopAppsWhenIsolated=true`, an active server that can reach neither its peer nor the witness stops the guarded services and releases the virtual IP — it would rather go down than cause a split brain. Everything is restored when the network recovers. Off by default.
- **Three-stage service stop**: stop the dependency closure in reverse order → graceful stop → force-kill the process tree on timeout. Dependent services that were stopped are started again at startup.
- **Verification log**: each full comparison of a file task appends a structured record to `logs\verify-{task}.log`.
- **Config migration**: cluster.json carries a `Version` field and is migrated to the current version when read, so upgrades need no manual steps.

## Pairing (token synchronization)

The two nodes authenticate each other with the same **cluster token** (a 256-bit random value written as 64 hexadecimal characters and stored in `%ProgramData%\HotHA\token.txt`; the `HOTHA_TOKEN` environment variable overrides it). Each installation generates its own random token, so the two servers must be paired — otherwise you get 401 errors, rejected heartbeats, and failed replication and peer commands.

1. **Online pairing code (recommended)**: the Create and join flow described above. The configuration and the token are delivered over the transfer channel (TCP 5391), with no file copying.
2. **Offline configuration file** (when the peer is not reachable yet): in the **Show pairing code** window, click **Export peer configuration file…** next to **The two servers cannot reach each other?**, or run `hotha pair export` on the first server. Copy the exported file to the second server and do one of the following:
   - Overwrite `%ProgramData%\HotHA\cluster.json` on the second server, then run `hotha stop && hotha start`; the token is adopted when the service starts.
   - Or run `hotha pair import <file>` on the second server to adopt it immediately and write the configuration.

Security note: the exported configuration file **contains the token** (it is the cluster communication credential). Transfer it over a secure channel and never leave it in a shared folder. The token field is cleared on import and lives only in `token.txt`. The transfer channel between the nodes is plain HTTP: requests are authenticated (by the cluster token, or by the one-time pairing code during pairing) but the transport is not encrypted, so keep both servers on a trusted network (for example a dedicated direct link).

## Ports and firewall

The installer creates the inbound rules automatically (and repairs them on reinstall). If a hardware firewall or network segmentation sits between the nodes, open the following manually:

| Port / protocol | Direction | Purpose |
| --- | --- | --- |
| UDP 5390 (configurable) | Both ways | Cluster heartbeat (each additional link has its own port) |
| TCP 5391 (configurable) | Both ways | Cross-node data transfer and coordination commands (token authenticated) |
| ICMP Echo | Local → witness / peer | Quorum probes (use `WitnessProbeMode=Tcp` where ICMP is blocked) |
| Named pipe hotha-control | Local only | Console / CLI ↔ background service (not exposed on the network) |

## Network redundancy and quorum options

- **Redundant heartbeat links** (`Heartbeat.ExtraLinks`): additional independent links (for example, one over the production network and one over a direct cable). A heartbeat on any link counts as peer alive, so a single adapter or switch failure causes no false failure detection.
- **Multiple transfer addresses** (`TransferAddresses`): when the primary address fails to connect, HotHA tries the alternates in order (such as a direct-link IP), so replication survives a single-adapter failure.
- **VIP backup adapter** (`Vip.FailoverAdapterName`): when the primary adapter is down, missing, or on DHCP, the virtual IP moves to the backup adapter.
- **TCP witness probe** (`Heartbeat.WitnessProbeMode=Tcp` + `WitnessTcpPort`): for virtualized or cloud environments where ICMP is blocked, reachability is judged by a TCP connection; a refused connection still counts as reachable.
- **Cluster name check**: a heartbeat whose cluster name does not match the local configuration is rejected, which prevents miswired clusters or interference between clusters on the same segment.

## Architecture

```text
src/
├── Ha.Core              Contracts: configuration models / ISyncProvider / ISyncTransfer / control protocol
├── Ha.Net               Networking: UDP heartbeat channel / VIP management (netsh + gratuitous ARP) / control pipe client
├── Ha.Agent             Windows service: cluster engine (state machine / quorum / VIP failover) / provider host / control server / cross-node transfer
├── Ha.Sync.Files        File synchronization provider
├── Ha.Sync.MySql        MySQL provider
├── Ha.Sync.SqlServer    SQL Server provider
├── Ha.Sync.PostgreSql   PostgreSQL provider
├── Ha.Gui               WPF management console (Overview / Sync tasks / Events / Settings + Configure cluster wizard + pairing code)
└── Ha.Cli               hotha command-line tool
tests/Ha.Tests           xUnit tests, grouped by the module under test
tests/Ha.Gui.Tests       WPF smoke tests
build/                   publish-all.cmd + Inno Setup installer; e2e/, dbtest/, hyperv/ hold test scripts
tools/UxShots            Off-screen screenshot tool for the console (development and visual acceptance only)
```

Modules interact only through public interfaces: `Ha.Gui` and `Ha.Cli` depend only on `Ha.Core` and `Ha.Net`, and the cluster engine references no concrete database adapter. To add a database, create a new `Ha.Sync.X` project that implements `ISyncProvider`; the engine needs no changes (also add the assembly name to the list in [CompositeProviderFactory.cs](src/Ha.Agent/Composition/CompositeProviderFactory.cs), otherwise it is not discovered in single-file builds).

## Building from source

```powershell
dotnet build HotHA.slnx

# Unit / integration tests: run the two target frameworks one after another
# (in parallel they contend for fixed heartbeat ports)
dotnet test tests/Ha.Tests -f net10.0-windows
dotnet test tests/Ha.Tests -f net48
dotnet test tests/Ha.Gui.Tests

# Publish and build the installer (requires ISCC from Inno Setup 6)
build\publish-all.cmd
```

- The source is multi-targeted to net10.0-windows, net48, and net462. The installer packages the net48 build; `dist\agent|gui|cli` (net10 single-file) are for development and local e2e runs only and are not shipped.
- The bundled .NET Framework 4.8 offline installer must be downloaded once by running `powershell -ExecutionPolicy Bypass -File build\get-redist.ps1` in the repository (about 116 MB). Without it, the installer falls back to directing users to the Microsoft website.
- `THIRD-PARTY-NOTICES.txt`, the notices for the third-party components shipped in the installer, is generated from the publish output by `build\third-party-notices.ps1`. After changing dependencies, run `build\publish-all.cmd` first, then run that script and commit the regenerated file, then run `build\publish-all.cmd` again (it verifies the notices at the end and fails the build if they do not match).
- Stop the real service (`Stop-Service HotHA`) before running `Ha.Tests`: the service's control pipe has the same name as the one the tests use and takes over the connections.
- Test results and verification records: [Testing](docs/TESTING.en.md).
- Language: the management console, installer, and command-line output are Simplified Chinese only. The developer notes are Chinese as well (`1.md`, `CLAUDE.md`, `AGENTS.md`); the English overview is this README, [CLAUDE.en.md](CLAUDE.en.md), and [Testing](docs/TESTING.en.md).

## License

[GPL-3.0](LICENSE). The full license text ships with the installer (`LICENSE.txt` in the install directory). This repository is the Corresponding Source of HotHA; the installer in each Release is built from the source at the matching tag.

The copyright notices and full license texts of the third-party NuGet components shipped in the installer (MIT and PostgreSQL licenses) are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt), which is installed alongside the program. The bundled .NET Framework 4.8 offline installer is an official Microsoft redistributable. The Simplified Chinese installer language file (`build/ChineseSimplified.isl`) comes from [kira-96/Inno-Setup-Chinese-Simplified-Translation](https://github.com/kira-96/Inno-Setup-Chinese-Simplified-Translation).
