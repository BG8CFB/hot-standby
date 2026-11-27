namespace Ha.Gui.Wizard;

/// <summary>向导的全部步骤（创建支与加入支共用同一个编号空间）。</summary>
public enum WizardStep
{
    Role,
    Preflight,
    Heartbeat,
    Vip,
    Jobs,
    Switch,
    Confirm,
    JoinConnect,
    JoinConfirm,
}

/// <summary>两条分支的步骤顺序与步骤栏标题。切换分支时步骤栏整体切换，总数稳定（规格 1/2 §4.0）。</summary>
public static class WizardSteps
{
    /// <summary>创建支 7 步。</summary>
    public static readonly (WizardStep Step, string Title)[] Create =
    {
        (WizardStep.Role, "角色"),
        (WizardStep.Preflight, "环境检查"),
        (WizardStep.Heartbeat, "心跳网络"),
        (WizardStep.Vip, "虚拟 IP"),
        (WizardStep.Jobs, "同步任务"),
        (WizardStep.Switch, "切换设置"),
        (WizardStep.Confirm, "确认并启动"),
    };

    /// <summary>加入支 4 步。</summary>
    public static readonly (WizardStep Step, string Title)[] Join =
    {
        (WizardStep.Role, "角色"),
        (WizardStep.Preflight, "环境检查"),
        (WizardStep.JoinConnect, "连接主节点"),
        (WizardStep.JoinConfirm, "确认并加入"),
    };

    public static (WizardStep Step, string Title)[] Of(bool joinMode) => joinMode ? Join : Create;
}
