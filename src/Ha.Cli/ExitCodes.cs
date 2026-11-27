namespace Ha.Cli;

/// <summary>
/// CLI 退出码约定（帮助文本「退出码」一行与之一致；脚本据退出码判定结果，不解析中文输出）。
/// 原则：没有完成用户意图就返回非 0。只有 Success 表示「命令要达到的状态已成立或本就成立」。
/// </summary>
internal static class ExitCodes
{
    /// <summary>成功，或目标状态本就成立（幂等命令重复执行、只读命令正常返回）。</summary>
    public const int Success = 0;

    /// <summary>命令行合法但未完成意图：连不上服务、服务返回 Ok=false、服务未安装、权限不足、IO 失败、被安全校验拒绝。</summary>
    public const int Failure = 1;

    /// <summary>命令行不合法：未知命令或子命令、缺参、参数值非法、多余参数、未知选项。</summary>
    public const int Usage = 2;

    /// <summary>交互确认处未确认（回答非 y、或 stdin 无输入），操作未发出。</summary>
    public const int Cancelled = 3;
}
