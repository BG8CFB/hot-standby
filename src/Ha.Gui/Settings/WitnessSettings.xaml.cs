using System.Windows;
using System.Windows.Controls;
using Ha.Core.Models;
using Ha.Gui.Controls;
using Ha.Gui.Services;

namespace Ha.Gui.Settings;

/// <summary>设置 ▸ 仲裁见证。字段与校验在 WitnessInput；「测试」按当前的探测方式实际探一次主见证地址。</summary>
public partial class WitnessSettings : SettingsForm
{
    private ClusterConfig? _loaded;

    public WitnessSettings(IShell shell) : base(shell)
    {
        InitializeComponent();
        Fields.Map(SettingsField.WitnessAddress, TbWitness, WitnessHint);
        Fields.Map(SettingsField.WitnessAddresses, TbWitnesses, WitnessesHint);
        Fields.Map(SettingsField.WitnessTcpPort, NumTcpPort, TcpPortHint);
        Fields.Map(SettingsField.ProbeTimeoutMs, NumTimeout, TimeoutHint);
        Fields.Map(SettingsField.WitnessConfirmCount, NumConfirm, ConfirmHint);
        Fields.Map(SettingsField.MaxReplicaLagSec, NumLag, LagHint);
        TrackChanges();
        TbWitness.TextChanged += (_, _) => ClearProbeResult();
        CbProbe.SelectionChanged += (_, _) => ClearProbeResult();
    }

    public override void LoadFrom(ClusterConfig cfg)
    {
        BeginLoad();
        _loaded = cfg;
        var input = WitnessInput.From(cfg);
        TbWitness.Text = input.WitnessAddress;
        TbWitnesses.Text = input.WitnessAddresses;
        CbProbe.SelectedIndex = input.UseTcp ? 1 : 0;
        NumTcpPort.Text = input.WitnessTcpPort;
        NumTimeout.Text = input.ProbeTimeoutMs;
        NumConfirm.Text = input.ConfirmCount;
        ChkConfirmBefore.IsChecked = input.ConfirmBeforeTakeover;
        ChkStopApps.IsChecked = input.StopAppsWhenIsolated;
        NumLag.Text = input.MaxReplicaLagSec;
        ClearProbeResult();
        EndLoad(cfg);
    }

    public override void ApplyTo(ClusterConfig cfg) => Read().ApplyTo(cfg);

    public override bool SameAs(ClusterConfig cfg) => Read().SameAs(cfg);

    public override List<FieldError> Validate() => Read().Validate();

    private WitnessInput Read() => new()
    {
        WitnessAddress = TbWitness.Text,
        WitnessAddresses = TbWitnesses.Text,
        UseTcp = CbProbe.SelectedIndex == 1,
        WitnessTcpPort = NumTcpPort.Text,
        ProbeTimeoutMs = NumTimeout.Text,
        ConfirmCount = NumConfirm.Text,
        ConfirmBeforeTakeover = ChkConfirmBefore.IsChecked == true,
        StopAppsWhenIsolated = ChkStopApps.IsChecked == true,
        MaxReplicaLagSec = NumLag.Text,
    };

    private void CbProbe_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        TcpPortPanel.Visibility = CbProbe.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClearProbeResult() => ProbeResult.Visibility = Visibility.Collapsed;

    private async void BtnTestWitness_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await TestWitnessAsync();
        }
        catch (Exception ex)
        {
            // 只读探测：失败只影响结果文字
            GuiLocalLog.Error("测试见证地址时出现内部错误：" + ex);
            BtnTestWitness.IsEnabled = true;
        }
    }

    /// <summary>「测试」：没有地址先显示到字段；否则按当前的探测方式实际探一次，结果写在字段下面。</summary>
    internal async Task TestWitnessAsync()
    {
        if (Busy || BtnTestWitness.IsEnabled == false) return;
        var address = TbWitness.Text.Trim();
        if (address.Length == 0)
        {
            Fields.ShowFieldError(SettingsField.WitnessAddress, "请先填写主见证地址");
            Fields.Focus(SettingsField.WitnessAddress);
            return;
        }
        var tcp = CbProbe.SelectedIndex == 1;
        var port = NumTcpPort.IntValue ?? 80;
        var timeout = NumTimeout.IntValue ?? 2000;
        BtnTestWitness.IsEnabled = false;
        var original = BtnTestWitness.Content;
        BtnTestWitness.Content = "正在测试…";
        ClearProbeResult();
        try
        {
            var result = await WitnessProbe.TestAsync(address, tcp, port, timeout, Token);
            ProbeIcon.Tone = result.Reached ? StatusTone.Success : StatusTone.Danger;
            ProbeIcon.Glyph = result.Reached ? StatusGlyph.Check : StatusGlyph.Close;
            ProbeText.Text = result.Text;
            ProbeText.ToolTip = result.Detail;
            ProbeResult.Visibility = Visibility.Visible;
        }
        finally
        {
            BtnTestWitness.Content = original;
            BtnTestWitness.IsEnabled = true;
        }
    }
}
