using System.Windows;
using System.Windows.Controls;

namespace Ha.Gui.Wizard;

/// <summary>向导第 ① 步：选角色。选「加入现有集群」时向导切换到加入支（步骤栏整体切换）。</summary>
public partial class RoleStep : WizardPage
{
    private bool _suppress;

    public override WizardStep Step => WizardStep.Role;

    public RoleStep()
    {
        InitializeComponent();
    }

    public override Task EnterAsync()
    {
        // 每次进入按当前状态勾选：从加入支切回创建支时保留原来的选择
        _suppress = true;
        try
        {
            if (State.JoinMode) CardJoin.IsChecked = true;
            else if (State.PreferPrimary) CardPrimary.IsChecked = true;
            else CardStandby.IsChecked = true;
        }
        finally
        {
            _suppress = false;
        }
        return Task.CompletedTask;
    }

    private void Card_Checked(object sender, RoutedEventArgs e)
    {
        // XAML 解析期或程序回填时触发的事件不改状态
        if (_suppress || HostOrNull is null) return;
        State.JoinMode = ReferenceEquals(sender, CardJoin);
        State.PreferPrimary = ReferenceEquals(sender, CardPrimary);
        Host.SwitchBranch();
    }
}
