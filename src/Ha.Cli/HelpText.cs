namespace Ha.Cli;

/// <summary>帮助文本（`hotha help`、无参数运行、未知命令时打印）。命令增删时同步本清单。</summary>
internal static class HelpText
{
    public static void Print(IConsole console)
    {
        console.WriteLine("""
            HotHA 双机热备 命令行管理工具
            ------------------------------
            hotha status                 查看集群状态
            hotha logs [条数]            查看最近事件（默认 50）
            hotha install [路径]         安装 Windows 服务
            hotha uninstall              卸载服务
            hotha purge-data [--yes]     清理配置与状态数据（卸载后彻底清除；--yes 跳过确认）
            hotha start | stop           启动/停止服务
            hotha engine start|stop      启动/停止集群引擎
            hotha failover [--yes] [--force]  手动主备倒换（--yes 跳过确认；--force 跳过回切偏差校验强切）
            hotha takeover [--yes]           强制本机升主（对端确认已停机时的人工兜底）
            hotha elect-source [--yes]       选择本机为数据权威端（脑裂分叉裁决，对端数据将被覆盖）
            hotha pause                  暂停全部同步任务（引擎继续运行）
            hotha resume                 恢复已暂停的同步任务
            hotha pair export [路径]     导出对端配置文件（缺省 %ProgramData%\HotHA\export\；含配对 Token 与数据库密码）
            hotha pair import <文件>     导入对端导出的配置（写入本机 cluster.json）
            hotha probe net              网络探测
            hotha doctor                 集群健康一键自检（环境/引擎/端口/对端连通；FAIL 时退出码 1）
            hotha selftest               本机自检
            hotha vip add|del IP/长度    手工管理虚拟 IP（测试）
            hotha diag                   生成一键诊断包（%ProgramData%\HotHA\diagnostics\）
            hotha tls12 [status|enable|disable]  查看/开启/撤销 TLS 1.2（enable 改全机注册表，影响本机所有程序）
            hotha rawop <json>|@文件     把 JSON 直传控制管道并回显应答（联调/脚本用；也可从 stdin 传入）
            hotha help                   显示本帮助

            退出码：0 成功 ｜ 1 失败（未完成命令意图）｜ 2 用法错误（未知命令/子命令、缺参、参数非法）｜ 3 交互确认未通过（操作未发出）
            """);
    }
}
