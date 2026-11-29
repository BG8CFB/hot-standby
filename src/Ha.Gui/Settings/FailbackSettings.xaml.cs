using System.Windows;
using Ha.Core.Models;
using Ha.Gui.Services;

namespace Ha.Gui.Settings;

/// <summary>设置 ▸ 回切策略。字段与校验在 FailbackInput；手动回切时两个时长不参与判断，置灰但保留原值。</summary>
public partial class FailbackSettings : SettingsForm
{
    public FailbackSettings(IShell shell) : base(shell)
    {
        InitializeComponent();
        Fields.Map(SettingsField.PeerStableSec, NumStable, StableHint);
        Fields.Map(SettingsField.ResyncGateSec, NumGate, GateHint);
        Fields.Map(SettingsField.DeviationFiles, NumDeviation, DeviationHint);
        TrackChanges();
    }

    public override void LoadFrom(ClusterConfig cfg)
    {
        BeginLoad();
        var input = FailbackInput.From(cfg);
        RbAuto.IsChecked = input.Auto;
        RbManual.IsChecked = !input.Auto;
        NumStable.Text = input.PeerStableSec;
        NumGate.Text = input.ResyncGateSec;
        ChkVerify.IsChecked = input.VerifyBeforeSwitch;
        NumDeviation.Text = input.DeviationFiles;
        AutoGates.IsEnabled = input.Auto;
        EndLoad(cfg);
    }

    public override void ApplyTo(ClusterConfig cfg) => Read().ApplyTo(cfg);

    public override bool SameAs(ClusterConfig cfg) => Read().SameAs(cfg);

    public override List<FieldError> Validate() => Read().Validate();

    private FailbackInput Read() => new()
    {
        Auto = RbAuto.IsChecked == true,
        PeerStableSec = NumStable.Text,
        ResyncGateSec = NumGate.Text,
        VerifyBeforeSwitch = ChkVerify.IsChecked == true,
        DeviationFiles = NumDeviation.Text,
    };

    private void Policy_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        AutoGates.IsEnabled = RbAuto.IsChecked == true;
    }
}
