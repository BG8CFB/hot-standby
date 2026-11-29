using System.Windows;
using Ha.Core.Models;
using Ha.Gui.Services;

namespace Ha.Gui.Settings;

/// <summary>设置 ▸ 告警通知。只有系统盘告警阈值是表单字段；外部通知在配置文件里维护，这里只给入口和说明。</summary>
public partial class AlertSettings : SettingsForm
{
    public AlertSettings(IShell shell) : base(shell)
    {
        InitializeComponent();
        Fields.Map(SettingsField.DiskWarnPercent, NumDisk, DiskHint);
        TrackChanges();
    }

    public override void LoadFrom(ClusterConfig cfg)
    {
        BeginLoad();
        NumDisk.Text = AlertInput.From(cfg).DiskWarnPercent;
        EndLoad(cfg);
    }

    public override void ApplyTo(ClusterConfig cfg) => Read().ApplyTo(cfg);

    public override bool SameAs(ClusterConfig cfg) => Read().SameAs(cfg);

    public override List<FieldError> Validate() => Read().Validate();

    private AlertInput Read() => new() { DiskWarnPercent = NumDisk.Text };

    private void BtnOpenDir_Click(object sender, RoutedEventArgs e) => Shell.OpenSetting("configdir");
}
