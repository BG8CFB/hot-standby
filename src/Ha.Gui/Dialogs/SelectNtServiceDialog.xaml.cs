using System.ServiceProcess;
using System.Windows;
using System.Windows.Controls;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 本机 NT 服务选择器：只读枚举 SCM 服务
/// （服务名|显示名|启动类型）+ 关键字过滤 + 多选。确定返回选中服务名列表（按选择顺序）。
/// 供服务器属性▸资源监控页编辑受控服务（GuardedServices）。
/// </summary>
public partial class SelectNtServiceDialog : Window
{
    private sealed record SvcRow(string Name, string DisplayName, string StartType);

    private readonly List<SvcRow> _all = new();

    /// <summary>确定后的产物（选中的服务名，按点击顺序）；取消为 null。</summary>
    public List<string>? Result { get; private set; }

    public SelectNtServiceDialog(IEnumerable<string>? alreadyGuarded = null)
    {
        InitializeComponent();

        var guarded = new HashSet<string>(alreadyGuarded ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        TbFilter.Tag = guarded; // 过滤时标记已受控项
        try
        {
            foreach (var s in ServiceController.GetServices())
            {
                using (s)
                {
                    _all.Add(new SvcRow(s.ServiceName, s.DisplayName ?? s.ServiceName, StartTypeZh(s.StartType)));
                }
            }
        }
        catch (Exception ex)
        {
            // SCM 枚举失败（权限/服务数据库异常）：留空列表并提示，不让对话框崩掉
            HintText.Text = $"枚举系统服务失败：{ex.Message}";
        }
        _all.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
        ApplyFilter("");
    }

    private static string StartTypeZh(ServiceStartMode mode) => mode switch
    {
        ServiceStartMode.Automatic => "自动",
        ServiceStartMode.Manual => "手动",
        ServiceStartMode.Disabled => "禁用",
        _ => "系统", // Boot/System：驱动级启动，极少见于可受控服务
    };

    private void TbFilter_Changed(object sender, TextChangedEventArgs e) =>
        ApplyFilter(TbFilter?.Text?.Trim() ?? "");

    /// <summary>关键字过滤（服务名/显示名不区分大小写包含）；已在受控清单的服务标灰提示。</summary>
    private void ApplyFilter(string kw)
    {
        if (LvServices is null) return; // InitializeComponent 期 TextChanged 可能先行
        var guarded = TbFilter.Tag as HashSet<string> ?? new HashSet<string>();
        LvServices.Items.Clear();
        foreach (var s in _all)
        {
            if (kw.Length > 0
                && s.Name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0
                && s.DisplayName.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0) continue;
            var item = new ListViewItem { Content = s, Tag = s.Name };
            if (guarded.Contains(s.Name))
                item.Foreground = System.Windows.Application.Current.FindResource("BrushMuted") as System.Windows.Media.Brush;
            LvServices.Items.Add(item);
        }
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        var picked = LvServices.SelectedItems.OfType<ListViewItem>().Select(i => (string)i.Tag!).ToList();
        if (picked.Count == 0)
        {
            HintText.Text = "请至少选择一个服务";
            return;
        }
        Result = picked;
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
