using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Ha.Gui.Services;

namespace Ha.Gui.Controls;

/// <summary>
/// 节点卡：按 ClusterStatusMapper 给出的 NodeView 渲染（本机卡 IsSelf=true，对端卡 false）。
/// 右上角「详情」展开只读属性表；展开状态由 DetailToggle 持有，每轮刷新只更新内容，不会把展开的表折回去。
/// </summary>
public partial class NodeCard : UserControl
{
    /// <summary>是否是本机卡。</summary>
    public bool IsSelf { get; }

    /// <summary>最近一次渲染用的模型。</summary>
    public NodeView? Current { get; private set; }

    public NodeCard(bool isSelf)
    {
        IsSelf = isSelf;
        InitializeComponent();
        DetailToggle.Checked += (_, _) => DetailsPanel.Visibility = Visibility.Visible;
        DetailToggle.Unchecked += (_, _) => DetailsPanel.Visibility = Visibility.Collapsed;
        // 节点名过长时按卡片宽度截断：名称、角色徽标、「详情」三者不能互相挤掉
        Root.SizeChanged += (_, _) => FitName();
        RoleBadge.SizeChanged += (_, _) => FitName();
    }

    /// <summary>节点名可用宽度 = 卡片内宽 − 健康点 − 徽标 − 「详情」− 间距；小于下限时保底 80，由省略号收尾。</summary>
    private void FitName()
    {
        if (Root.ActualWidth <= 0) return;
        var room = Root.ActualWidth - 32 - 10 - 8 - 8 - RoleBadge.ActualWidth - DetailToggle.ActualWidth - 8;
        NameText.MaxWidth = Math.Max(80, room);
    }

    /// <summary>展开 / 收起详情（右键菜单「详情」与右上角按钮共用）。</summary>
    public void ShowDetails(bool show) => DetailToggle.IsChecked = show;

    /// <summary>详情当前是否展开。</summary>
    public bool DetailsVisible => DetailToggle.IsChecked == true;

    public void Apply(NodeView view)
    {
        Current = view;

        HealthDot.Tone = view.ConditionTone;
        HealthDot.Glyph = StatusGlyph.None;
        HealthDot.ToolTip = view.ConditionText;
        NameText.Text = view.Name;
        NameText.ToolTip = view.Name;
        RoleBadge.Text = view.RoleText;
        RoleBadge.Tone = view.RoleTone;
        RoleBadge.Visibility = view.RoleVisible ? Visibility.Visible : Visibility.Collapsed;
        VipText.Text = view.VipText;
        VipText.ToolTip = view.VipText;
        var showCondition = view.Condition != NodeCondition.Normal && !string.IsNullOrEmpty(view.ConditionText);
        ConditionText.Text = showCondition ? view.ConditionText : "";
        ConditionText.Visibility = showCondition ? Visibility.Visible : Visibility.Collapsed;
        ConditionText.Foreground = view.Condition switch
        {
            NodeCondition.Degraded => StaticBrushes.WarningText,
            NodeCondition.Lost => StaticBrushes.DangerText,
            NodeCondition.Maintenance => StaticBrushes.MaintenanceText,
            _ => StaticBrushes.TextSecondary,
        };

        Meters.Children.Clear();
        Meters.Children.Add(Meter("CPU", view.Cpu, null, StaticBrushes.ChartCpu, view.MeterUnknownText));
        Meters.Children.Add(Meter("内存", view.Mem, null, StaticBrushes.ChartMemory, view.MeterUnknownText));
        Meters.Children.Add(Meter("系统盘", view.Disk,
            view.DiskFreeGb is double free ? $"剩余 {free:F1} GB" : null, StaticBrushes.ChartDisk, view.MeterUnknownText));

        NicLabel.Text = view.NicLabel;
        NicName.Text = view.NicName;
        NicState.Text = view.NicState;
        NicState.Foreground = view.NicAlert ? StaticBrushes.DangerText : StaticBrushes.TextSecondary;
        NicPanel.ToolTip = view.NicAlert ? "这块网卡不存在或没有连接，虚拟 IP 无法绑定到它" : null;

        TaskText.Text = view.TaskSummary;
        TaskText.Visibility = string.IsNullOrEmpty(view.TaskSummary) ? Visibility.Collapsed : Visibility.Visible;

        // 失联的对端：整卡降透明度，边框用错误色
        Root.Opacity = view.Dim ? 0.7 : 1.0;
        Root.BorderBrush = view.Condition == NodeCondition.Lost ? StaticBrushes.Danger : StaticBrushes.Line;

        RenderDetails(view.Details);
    }

    /// <summary>一根微型进度条：标签 + 6px 圆角轨道 + 数值（可带次要说明）。没有数据时写占位文字。</summary>
    private static Grid Meter(string name, int? percent, string? suffix, Brush fill, string unknownText)
    {
        var grid = new Grid { Height = 20, Margin = new Thickness(0, 1, 0, 1) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(new TextBlock
        {
            Text = name, FontSize = Tokens.FontCaption, Foreground = StaticBrushes.TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
        });

        // 数值与次要说明各占一列、各是一个 TextBlock（不用 Inline 拼接：Text 属性要能直接读到文字）
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var value = new TextBlock { FontSize = Tokens.FontCaption, VerticalAlignment = VerticalAlignment.Center };

        if (percent is not int raw)
        {
            value.Text = unknownText;
            value.Foreground = StaticBrushes.TextSecondary;
            // 占位文字占据轨道 + 数值两列
            Grid.SetColumn(value, 1);
            Grid.SetColumnSpan(value, 2);
            grid.Children.Add(value);
            return grid;
        }

        // net48 无 Math.Clamp（仅 .NET Core 2.0+）
        var p = raw < 0 ? 0 : raw > 100 ? 100 : raw;
        var track = new Grid();
        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(p, GridUnitType.Star) });
        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100 - p, GridUnitType.Star) });
        track.Children.Add(new Border { Background = fill });
        var host = new Border
        {
            Height = 6, CornerRadius = new CornerRadius(3), ClipToBounds = true, Background = StaticBrushes.Track,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Child = track,
        };
        Grid.SetColumn(host, 1);
        grid.Children.Add(host);

        value.Text = p + "%";
        value.Foreground = StaticBrushes.Text;
        Grid.SetColumn(value, 2);
        grid.Children.Add(value);
        if (!string.IsNullOrEmpty(suffix))
        {
            var extra = new TextBlock
            {
                Text = suffix, FontSize = Tokens.FontCaption, Foreground = StaticBrushes.TextSecondary,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0),
            };
            Grid.SetColumn(extra, 3);
            grid.Children.Add(extra);
        }
        return grid;
    }

    private void RenderDetails(IReadOnlyList<DetailRow> rows)
    {
        DetailRows.Children.Clear();
        foreach (var row in rows)
        {
            if (string.IsNullOrEmpty(row.Value)) continue;
            var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(new TextBlock
            {
                Text = row.Name, FontSize = Tokens.FontCaption, Foreground = StaticBrushes.TextSecondary,
                TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top,
            });
            var value = new TextBlock
            {
                Text = row.Value, FontSize = Tokens.FontBody, Foreground = StaticBrushes.Text,
                TextWrapping = TextWrapping.Wrap,
            };
            Grid.SetColumn(value, 1);
            grid.Children.Add(value);
            DetailRows.Children.Add(grid);
        }
    }
}
