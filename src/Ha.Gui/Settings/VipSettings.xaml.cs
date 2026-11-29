using System.Windows;
using System.Windows.Controls;
using Ha.Core.Models;
using Ha.Gui.Services;

namespace Ha.Gui.Settings;

/// <summary>
/// 设置 ▸ 虚拟 IP。绑定网卡与备用网卡从本机的网卡清单里选，不再手输（拼错的网卡名会让虚拟 IP 绑不上）；
/// 网卡清单在线程池上采集（GUI-37）。
/// </summary>
public partial class VipSettings : SettingsForm
{
    private const string Auto = "自动选择";
    private const string None = "没有";
    private List<string> _adapters = new();

    public VipSettings(IShell shell) : base(shell)
    {
        InitializeComponent();
        Fields.Map(SettingsField.VipIp, TbVip, VipHint);
        Fields.Map(SettingsField.VipPrefix, NumPrefix, PrefixHint);
        Fields.Map(SettingsField.VipAdapter, CbAdapter, AdapterHint);
        Fields.Map(SettingsField.VipFailoverAdapter, CbFailover, FailoverHint);
        Fields.Map(SettingsField.NicErrorDelayMs, NumNicDelay, NicDelayHint);
        Fields.Map(SettingsField.GratuitousArpCount, NumArp, ArpHint);
        TrackChanges();
        _ = LoadAdaptersAsync();
    }

    private async Task LoadAdaptersAsync()
    {
        var names = await Task.Run(() => NicCache.Capture().Facts.Select(f => f.Adapter).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        _adapters = names;
        // 清单是异步到达的：重新填一遍下拉、保持原来的选中项。这不是用户的修改，不算「有未应用的修改」
        SuppressTracking(() => FillAdapters(SelectedTag(CbAdapter), SelectedTag(CbFailover)));
    }

    private static string SelectedTag(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    public override void LoadFrom(ClusterConfig cfg)
    {
        BeginLoad();
        TbVip.Text = cfg.Vip.Ip ?? "";
        NumPrefix.Text = cfg.Vip.PrefixLength.ToString();
        NumNicDelay.Text = cfg.Vip.NicErrorDelayMs.ToString();
        NumArp.Text = cfg.Vip.GratuitousArpCount.ToString();
        FillAdapters(cfg.Vip.AdapterName ?? "", cfg.Vip.FailoverAdapterName ?? "");
        EndLoad(cfg);
    }

    private void FillAdapters(string adapter, string failover)
    {
        void Fill(ComboBox combo, string firstText, string current)
        {
            combo.Items.Clear();
            combo.Items.Add(new ComboBoxItem { Content = firstText, Tag = "" });
            var index = 0;
            foreach (var name in _adapters.Concat(new[] { current }).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var item = new ComboBoxItem
                {
                    Content = _adapters.Contains(name, StringComparer.OrdinalIgnoreCase) ? name : name + "（本机当前没有这块网卡）",
                    Tag = name,
                };
                combo.Items.Add(item);
                if (name == current) index = combo.Items.Count - 1;
            }
            combo.SelectedIndex = index;
        }
        Fill(CbAdapter, Auto, adapter);
        Fill(CbFailover, None, failover);
    }

    public override void ApplyTo(ClusterConfig cfg) => Read().ApplyTo(cfg);

    public override bool SameAs(ClusterConfig cfg) => Read().SameAs(cfg);

    public override List<FieldError> Validate() => Read().Validate(_adapters);

    private VipInput Read() => new()
    {
        Ip = TbVip.Text,
        PrefixLength = NumPrefix.Text,
        AdapterName = (CbAdapter.SelectedItem as ComboBoxItem)?.Tag as string ?? "",
        FailoverAdapterName = (CbFailover.SelectedItem as ComboBoxItem)?.Tag as string ?? "",
        NicErrorDelayMs = NumNicDelay.Text,
        GratuitousArpCount = NumArp.Text,
    };
}
