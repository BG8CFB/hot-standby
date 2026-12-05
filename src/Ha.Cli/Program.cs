using Ha.Cli;

// HotHA 命令行管理工具（全中文输出）。本文件只是进程入口：解析、分发、退出码、未预期异常兜底
// （「错误: …」+ 退出码 1）都在 CliHost.RunAsync(args, deps)，测试直接调它。
// 参数规则在 CommandLine，各命令的行为与输出在 ServiceCommands / PipeCommands / LocalCommands / Tls12Commands，
// 外部依赖（服务、控制管道、注册表、配置文件）经 CliDeps 注入，测试用假实现直接调命令逻辑。
// 用法（hotha help 输出同一份清单）：
//   hotha status                 查看集群状态（连服务管道）
//   hotha logs [n]               最近 n 条事件（默认 50）
//   hotha install [binPath]      安装 Windows 服务（默认当前 exe 同目录 Ha.Agent.exe）
//   hotha uninstall              卸载服务
//   hotha purge-data [--yes]     清理配置与状态数据（卸载后彻底清除用）
//   hotha start / stop           启停服务
//   hotha engine start|stop      启停引擎（经管道）
//   hotha failover [--yes] [--force]  手动倒换（--force 跳过回切偏差校验强切）
//   hotha takeover [--yes]       强制本机升主（对端确认已停机的人工兜底，两段确认）
//   hotha elect-source [--yes]   选择本机为数据权威端（脑裂分叉后裁决；对端须离线，对端数据将被覆盖）
//   hotha pause                  暂停全部同步任务（引擎继续运行）
//   hotha resume                 恢复已暂停的同步任务
//   hotha pair export [路径]     导出对端配置（镜像视角+配对 Token，缺省落配置目录 export\）
//   hotha pair import <文件>     导入对端导出的配置（采纳配对 Token 并落为本机 cluster.json）
//   hotha probe net              网络探测（本机 IP/网关）
//   hotha doctor                 集群健康一键自检
//   hotha selftest               本机自检（不依赖服务运行）
//   hotha vip add|del <ip>/<len> 手工加/删虚拟 IP（测试用）
//   hotha diag                   一键诊断包
//   hotha tls12 [status|enable|disable]  查看/开启/撤销 TLS 1.2（Server 2008 R2 / Win7 的 SChannel 默认关闭，
//                                数据库加密连接与启用 SSL 的 SMTP 告警邮件握手会失败时先跑本命令）
//   hotha rawop <json>|@文件     JSON 直传控制管道（联调/脚本用）
// 退出码：0 成功 / 1 失败 / 2 用法错误 / 3 交互确认未通过。

return await CliHost.RunAsync(args, CliDeps.Production());
