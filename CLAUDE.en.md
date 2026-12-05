# CLAUDE.md

[简体中文](CLAUDE.md) | **English**

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project overview

HotHA is hot-standby (high availability) software for Windows: virtual IP failover + database replication (MySQL 5.7 / 8.0 native replication, SQL Server 2012 – 2022 log shipping, PostgreSQL 10 – 17 streaming replication) + real-time file synchronization, with no shared storage. The product ships as a single Simplified Chinese Inno Setup installer (the HotHA background service + a GUI management console + the `hotha` CLI). The repository is public under GPL-3.0. User-facing documentation is bilingual: [README.md](README.md) / [README.en.md](README.en.md) and [docs/TESTING.md](docs/TESTING.md) / [docs/TESTING.en.md](docs/TESTING.en.md); the developer notes [tools/UxShots/README.md](tools/UxShots/README.md) and [refs/README.md](refs/README.md) have English versions too. When you change one language version, update the other.

- [1.md](1.md) is the original requirements document (Chinese). Its highest-priority rule is in chapter 4, "implementation honesty": **no fake implementations** (empty methods, placeholder code, or UI without logic do not count as done); anything marked "done" must come with test evidence; reports must separate "implemented and verified / partially implemented / not implemented".
- Test layers and verification results: [docs/TESTING.md](docs/TESTING.md) (bilingual).

## Common commands

```powershell
# Build (all three target frameworks; note Ha.Gui.Tests is not in the slnx — build it yourself to test it)
dotnet build HotHA.slnx

# Unit / integration tests (Ha.Tests has two lanes: full net10, plus net48 to verify the Fx compatibility layer).
# Run the two lanes one after the other, each with its own -f: without -f, two test hosts start in parallel
# and contend for fixed ports (see "Before running tests locally" below).
dotnet test tests/Ha.Tests -f net10.0-windows
dotnet test tests/Ha.Tests -f net48                                  # .NET Framework lane only
dotnet test tests/Ha.Tests -f net10.0-windows --filter "FullyQualifiedName~VipManagerTests"   # one test class

# WPF smoke tests (net10, SelfContained win-x64, STA)
dotnet test tests/Ha.Gui.Tests

# Publish (net10 development output + net48 installer input) and build the single installer (needs ISCC from Inno Setup 6)
build\publish-all.cmd
```

The e2e and benchmark scripts live in three subdirectories of `build/` (PowerShell 5.1 compatible; most depend on a published `dist/agent` and most need elevation). Scripts that change system state are wired to the host guard [host-guard.ps1](build/host-guard.ps1): they refuse to run by default when a real HotHA service or configuration is installed on the machine, and need an explicit `-Force`.

- Two processes on one machine simulating a pair (`build/e2e/`): [e2e-test.ps1](build/e2e/e2e-test.ps1) (kill the active node → the standby takes over), [e2e-matrix-s245.ps1](build/e2e/e2e-matrix-s245.ps1) (S2 heartbeat blackout / S4 power loss / S5 dual-primary convergence), [e2e-failback-test.ps1](build/e2e/e2e-failback-test.ps1), [e2e-quorum-test.ps1](build/e2e/e2e-quorum-test.ps1), [e2e-files-test.ps1](build/e2e/e2e-files-test.ps1), [e2e-ops-test.ps1](build/e2e/e2e-ops-test.ps1), [bench-impact.ps1](build/e2e/bench-impact.ps1) (impact benchmark)
- Real database engines (Docker): start containers with `build/dbtest/*-docker.ps1`, then run `build/dbtest/dbtest-verify-*.ps1`, [e2e-db-pg.ps1](build/e2e/e2e-db-pg.ps1), or [e2e-db-mysql.ps1](build/e2e/e2e-db-mysql.ps1)
- Installer e2e (silent install / uninstall / upgrade in place; needs elevation): [e2e-installer-test.ps1](build/e2e/e2e-installer-test.ps1)
- Hyper-V two-VM fault-injection matrix (`build/hyperv/`): provision with [hyperv-provision.ps1](build/hyperv/hyperv-provision.ps1) first, then run [e2e-hyperv-matrix.ps1](build/hyperv/e2e-hyperv-matrix.ps1)

Visual acceptance of the GUI uses [tools/UxShots](tools/UxShots/README.md) (in-process off-screen rendering to PNG; screen capture is unreliable for WPF, so this is the only trusted channel).

## Before running tests locally (important pitfalls)

Stop the real service before running `Ha.Tests`: `Stop-Service HotHA` (or `sc stop HotHA`). Reason: the real service's control pipe has the same name, `hotha-control`, and takes over the connections; the pipe DACL also rejects a non-elevated test host. Without this, about 9 pipe tests always fail (the failure looks like `NamedPipeClientStream.ConnectInternal` throwing UnauthorizedAccessException — the connection layer fails, which has nothing to do with the logic under test).

Four more test-writing conventions (learned the hard way in October 2026):

1. **Never run the two lanes concurrently**: `dotnet test tests/Ha.Tests` (without -f) starts the net10 and net48 test hosts in parallel, and they contend for fixed UDP heartbeat ports (the 25390+ range). Always run them serially: `-f net10.0-windows` first, then `-f net48`.
2. **A new test class that touches `SyncRuntime`, `NodeStateStore`, fixed ports, a provider's static `EventSink`, or calls `new ClusterEngine` must carry `[Collection("EnvSensitive")]` and, in `InitializeAsync`, point `HOTHA_CONFIG_DIR` at its own temporary directory and restore the original value in `DisposeAsync` (never set it to null — see `TestEnv`).** These are all process-level states. A class outside the collection runs in parallel with the EnvSensitive classes and they pollute each other — for example, SyncRuntime being cleared causes false failures elsewhere (such as the Watcher incremental tests timing out at 15 s), and a real engine writes node-state through the process-level `HOTHA_CONFIG_DIR` into whichever class currently owns the configuration directory (observed 2026-11-28: the SQL Server standby read a `LastRole=Primary` written by another class and silently cleared the cursor marker). Execution order within an xunit collection also follows the type order in the assembly, so moving test files changes the schedule and turns an intermittent problem into a deterministic one. To investigate an intermittent failure, run with `--logger trx` and find the tests whose time ranges overlap the failing one.
3. **Give new engine tests their own port range** (25440 / 25450 / 25460 / 25470–25471 / 25477 / 25490–25496 are taken), and allow at least 20 s for negotiation waits (15 s is occasionally not enough under a fully loaded net48 run).
4. **Put test files in the subdirectory of the module under test**: under `tests/Ha.Tests/` these are `Support` (test infrastructure), `Core`, `Cli`, `Control`, `Engine`, `Net`, `Files`, `MySql`, `PostgreSql`, and `SqlServer`. New tests go with their primary subject; the namespace stays `Ha.Tests` (`--filter` works by class name).

## Architecture

Runtime channels and dependency direction (the full picture spans several files):

```text
GUI (HotHA.Gui.exe) ─┐
CLI (hotha)         ─┼─ named pipe hotha-control (JSON lines) → Ha.Agent ControlServer (Windows service HotHA)
                     │        UDP 5390 heartbeat (bidirectional, 1 s, dead after 5 misses)
Ha.Agent ────────────┼─        TCP 5391 cross-node data transfer (token authenticated)
  ├─ ClusterEngine   │   state machine Init→Negotiate→Primary|Standby; split by responsibility into EngineObservation (observation) /
  │                  │   RolePlanner (decisions) / TransitionExecutor (serialized execution) / TransitionJournal (change log)
  ├─ SyncProviderHost│   three split-brain conditions: heartbeat lost + witness reachable by ping + peer IP unreachable; all three or no switch
  ├─ ControlServer   │   (no quorum → degrade: would rather not take over than cause a split brain)
  └─ CompositeProviderFactory
```

- Layering: `Ha.Core` (the ISyncProvider / ISyncTransfer contracts, control protocol, configuration models, support types) ← `Ha.Net` (HeartbeatChannel / VipManager / TransferChannel / ControlClient) ← `Ha.Sync.*` (providers) and `Ha.Agent` (service host). `Ha.Gui` and `Ha.Cli` depend only on Core + Net; the engine references no concrete provider.
- **Adding a database adapter**: create a new `src/Ha.Sync.X` project (Provider + Factory + AdminClient + SqlText + EventSink). Referencing it from `Ha.Agent.csproj` is enough for `CompositeProviderFactory` to discover it by reflection — but you must also add it to the single-file bundle list (the hard-coded `Ha.Sync.*` assembly-name array in [CompositeProviderFactory.cs](src/Ha.Agent/Composition/CompositeProviderFactory.cs)), otherwise the provider is not discovered after a single-file publish.
- A provider's `EventSink` is internal: only the provider itself may publish events (rate-limited to avoid flooding). The repository-level `InternalsVisibleTo Ha.Tests` lets tests assert on them.
- Runtime data: `%ProgramData%\HotHA\` (cluster.json configuration, token.txt cluster token, logs\); the `HOTHA_TOKEN` environment variable overrides the token. Pairing: the one-time pairing code in the wizard (online, recommended), or `hotha pair export/import` (offline; the exported file contains the token, with the viewpoint swapped and roles inverted).
- VIP: netsh address assignment + SendArp gratuitous broadcast; dual-primary protection: an epoch counter plus node-name ordering.
- Installer: Inno Setup 6 ([installer.iss](build/installer.iss)), `PrivilegesRequired=admin`; pre-checks for 64-bit and .NET Fx 4.8 (Release ≥ 528040); postinstall uses `runascurrentuser` (launches the GUI directly with the elevated token — this fixed a 740 error).

## Three target frameworks (key build conventions)

The three lanes are `net10.0-windows` (modern), `net48` (Win7 – 8.1, Server 2008 R2 and later), and `net462` (the Server 2008 SP2 floor). Every project under `src/` compiles for all three from the same sources.

- **The single source of truth for the version** is `<Version>` in [Directory.Build.props](Directory.Build.props); `publish-all.cmd` reads it and passes `/DMyAppVersion`. Never hard-code the version again in a csproj, the installer, or the README. That file must be saved as **UTF-8 with BOM** (so the PowerShell XML parse inside cmd reads it as UTF-8).
- [Directory.Build.targets](Directory.Build.targets): the net4x compatibility supply layer (ReferenceAssemblies, Bcl.AsyncInterfaces, System.Text.Json, etc.). It lives in targets rather than props because props are evaluated before the csproj and cannot see TargetFramework.
- PolySharp generates only in `Ha.Core` and makes the types public; the other projects consume the same polyfills through ProjectReference — if each library embedded its own copy, the `InternalsVisibleTo` Ha.Tests would see multiple Index/Range types and hit CS8356.
- net10 versus net4x reference pattern: net10 uses NuGet packages (EventLog / ServiceController / System.Management), net4x uses framework assemblies via `<Reference>`. Npgsql is versioned per TFM (10.x is net10 only; net4x is pinned to 8.0.8, the last line that supports .NET Fx). When changing package versions, mind the NU1605 transitive dependency floors noted in the comments.
- Single-file / SelfContained / RID properties are passed only by `publish-all.cmd` per lane and never live in a csproj (otherwise the net4x lane is forced to an RID too).
- Output (single package since 2026-10, by decision): **the deliverable is a single `dist/HotHA-Setup-x.y.z.exe`** (it packages the net48 lane uniformly, one package for Server 2008 R2 SP1 through Server 2025; target machines need .NET Fx 4.8+, which the installer pre-checks and bootstraps). `dist/agent|gui|cli` (net10 single-file) are for development and local e2e only and are not shipped. The net462 lane still compiles (the csproj keeps all three so Ha.Tests covers the Fx compatibility layer) but is no longer published.
- License files shipped in the installer: the installer puts the repository root's `LICENSE` (installed as `LICENSE.txt`) and `THIRD-PARTY-NOTICES.txt` into `{app}` (the [Files] section of [installer.iss](build/installer.iss)). The third-party notices are generated by [third-party-notices.ps1](build/third-party-notices.ps1) from `dist/legacy48/*/*.deps.json` and the nuspec files in the NuGet cache; `publish-all.cmd` verifies them with `-Check` at the end and fails the build on a mismatch. After changing dependencies, publish first, then regenerate and commit. If the script meets a license that is missing from its `$LicenseTexts` table it stops with an error; add that license's full text to the table first.

## Coding and script conventions

- PowerShell scripts under `build/` must be compatible with Windows PowerShell 5.1 (no `Start-Process -Environment`, etc.); `publish-all.cmd` must stay pure ASCII (cmd parses with the OEM 936 code page, and non-ASCII turns into mojibake). PS 5.1 reads BOM-less UTF-8 as ANSI (Chinese becomes garbage and regexes stop matching) — scripts under `build/` must be saved as UTF-8 **with BOM**, and reading the agent log (written as UTF-8 without BOM) must specify `-Encoding UTF8`.
- Layout of `build/`: the installer inputs, `publish-all.cmd`, and `host-guard.ps1` are at the root; test scripts are in `e2e/`, `dbtest/`, and `hyperv/` by purpose. A script in a subdirectory finds the repository root two levels up with `$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent`, sources the host guard with `. (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')`, and calls sibling scripts through `$root\build\<subdir>\<script>.ps1`.
- Source comments are written in Chinese and focus on "why": they record a large number of hard-won lessons (NU1605 detection, reflection discovery in single-file bundles, CS0104 name collisions, etc.). Read a file's header comments before changing it, and do not work against pitfalls that have already been hit.
- Some comments cite internal working documents by section or item number: the two GUI design specs ("规格 1/2", "规格 2/2"), the engine design notes ("DESIGN §x"), code-audit defect IDs ("审计缺陷 Cn"), and review-round item IDs ("GUI-nn", "R3G-nn"). Those documents were used during development and are not published with the repository; treat these numbers as index numbers for maintainers, not as missing files.
- Temporary verification scripts go in `.ai_temp/` (git-ignored); delete them when done. `dist/` and `TestResults/` are never committed.
- WPF: `GridViewColumn` does not support `Width="*"` (it crashes at startup); control events with initial values can fire inside `InitializeComponent` (fields declared later are still null and need a guard).
