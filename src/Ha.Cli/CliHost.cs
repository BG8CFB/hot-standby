namespace Ha.Cli;

/// <summary>命令分发：把解析出的命令交给对应处理函数，返回退出码（约定见 ExitCodes）。</summary>
internal static class CliHost
{
    /// <summary>进程入口的全部逻辑：解析命令行；用法错误打印说明与用法行并返回 Usage；否则分发给对应命令。
    /// 命令抛出的未预期异常在这里转成「错误: 现场说明」与退出码 1——预期内的失败各命令已自行打印原因并返回退出码。</summary>
    public static async Task<int> RunAsync(string[] args, CliDeps deps)
    {
        var parsed = CommandLine.Parse(args);
        if (parsed is UsageError usage)
        {
            deps.Console.WriteLine($"用法错误: {usage.Detail}");
            if (usage.Usage is not null) deps.Console.WriteLine($"用法: {usage.Usage}");
            if (usage.ShowHelp) HelpText.Print(deps.Console);
            return ExitCodes.Usage;
        }
        try
        {
            return await RunAsync(((ParsedCommand)parsed).Command, deps).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            deps.Console.WriteLine($"错误: {ExceptionText.Describe(ex)}");
            return ExitCodes.Failure;
        }
    }

    private static async Task<int> RunAsync(CliCommand command, CliDeps deps)
    {
        switch (command)
        {
            case HelpCommand:
                HelpText.Print(deps.Console);
                return ExitCodes.Success;
            case StatusCommand:
                return await PipeCommands.Status(deps).ConfigureAwait(false);
            case LogsCommand c:
                return await PipeCommands.Logs(deps, c.Count).ConfigureAwait(false);
            case InstallCommand c:
                return ServiceCommands.Install(deps, c.BinPath);
            case UninstallCommand:
                return ServiceCommands.Uninstall(deps);
            case PurgeDataCommand c:
                return LocalCommands.PurgeData(deps, c.AssumeYes);
            case StartCommand:
                return ServiceCommands.Start(deps);
            case StopCommand:
                return ServiceCommands.Stop(deps);
            case EngineCommand c:
                return await PipeCommands.Engine(deps, c.Op).ConfigureAwait(false);
            case FailoverCommand c:
                return await PipeCommands.Failover(deps, c.AssumeYes, c.Force).ConfigureAwait(false);
            case TakeoverCommand c:
                return await PipeCommands.Takeover(deps, c.AssumeYes).ConfigureAwait(false);
            case ElectSourceCommand c:
                return await PipeCommands.ElectSource(deps, c.AssumeYes).ConfigureAwait(false);
            case PauseCommand:
                return await PipeCommands.PauseResume(deps, pause: true).ConfigureAwait(false);
            case ResumeCommand:
                return await PipeCommands.PauseResume(deps, pause: false).ConfigureAwait(false);
            case PairExportCommand c:
                return LocalCommands.PairExport(deps, c.Path);
            case PairImportCommand c:
                return LocalCommands.PairImport(deps, c.File);
            case ProbeCommand c:
                return await PipeCommands.Probe(deps, c.Target).ConfigureAwait(false);
            case DoctorCommand:
                return await PipeCommands.Doctor(deps).ConfigureAwait(false);
            case Tls12Command c:
                return Tls12Commands.Run(deps, c.Mode);
            case SelftestCommand:
                return LocalCommands.Selftest(deps);
            case DiagCommand:
                return LocalCommands.Diag(deps);
            case RawOpCommand c:
                return await PipeCommands.RawOp(deps, c.Rest).ConfigureAwait(false);
            case VipCommand c:
                return LocalCommands.Vip(deps, c.Op, c.Ip, c.Prefix);
            default:
                throw new ArgumentOutOfRangeException(nameof(command));
        }
    }
}

internal static class ExceptionText
{
    /// <summary>异常的对外文本。内层异常带着外层没有的现场时一并列出——典型是 ServiceController 的
    /// InvalidOperationException 包着 Win32Exception 的「拒绝访问」，只看外层不知道原因。</summary>
    public static string Describe(Exception ex)
    {
        var inner = ex.InnerException;
        if (inner is null || string.IsNullOrEmpty(inner.Message)) return ex.Message;
        return ex.Message.IndexOf(inner.Message, StringComparison.Ordinal) >= 0
            ? ex.Message
            : $"{ex.Message}（{inner.Message}）";
    }
}
