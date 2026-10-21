using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Ha.Core.Contracts;
using Ha.Gui.Services;
using Microsoft.Win32;

namespace Ha.Gui.Controls;

/// <summary>
/// 在线消息区：服务事件（GuiPipe logs）+ 本地操作留痕（GuiLocalLog）合流，新消息置顶；
/// 三色分级与右键菜单（拷贝/剪切/清除/限制条数单选/保存/隐藏）。
/// 行格式 yyyy-MM-dd HH:mm:ss │ 消息 [节点]。
/// </summary>
public partial class OnlineMessageBar : UserControl
{
    private int _limit = 200;
    private bool _collapsed;

    /// <summary>消息区被收起（MainWindow 调整分区）。</summary>
    public event Action? CollapsedChanged;

    public OnlineMessageBar()
    {
        InitializeComponent();
        BuildContextMenu();
    }

    public bool IsCollapsed => _collapsed;

    /// <summary>整表替换（轮询拉到的 logs 尾段）。保持本地留痕在最上。</summary>
    public void SetEvents(IReadOnlyList<EventLineDto> events)
    {
        List.Items.Clear();
        // 服务事件时间正序 → 显示倒序（新在上）；尾缀 [本机名]
        for (int i = events.Count - 1; i >= 0; i--)
            AppendRow(LevelOf(events[i].Level), events[i].Time, events[i].Message, node: Environment.MachineName);
        foreach (var (time, level, msg) in GuiLocalLog.Snapshot())
            AppendRow(LevelOf(level), time, msg, node: Environment.MachineName);
        Trim();
    }

    private static string LevelOf(string? level) => level?.ToUpperInvariant() switch
    {
        "WARN" or "WARNING" => "警告",
        "ERROR" or "FATAL" => "错误",
        _ => "信息",
    };

    private void AppendRow(string level, DateTime time, string message, string node)
    {
        var dot = (Geometry)FindResource("GeoMsgDot");
        var mark = (Geometry)FindResource(level switch
        {
            "警告" => "GeoMsgWarnMark",
            "错误" => "GeoMsgErrorMark",
            _ => "GeoMsgInfoMark",
        });
        var (dotBrush, textBrush) = level switch
        {
            "警告" => ((Brush)FindResource("MsgBrushWarn"), Brushes.OliveDrab),
            "错误" => ((Brush)FindResource("MsgBrushError"), (Brush)FindResource("MsgBrushError")),
            _ => ((Brush)FindResource("MsgBrushInfo"), Brushes.Black),
        };

        var row = new ListBoxItem { Padding = new Thickness(6, 1, 6, 1) };
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = new Grid { Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        icon.Children.Add(new Path { Data = dot, Fill = dotBrush, Stretch = Stretch.Uniform });
        icon.Children.Add(new Path
        {
            Data = mark,
            Fill = level == "警告" ? Brushes.Black : Brushes.White,
            Stroke = level == "错误" ? Brushes.White : null,
            StrokeThickness = 1.4,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(2.2),
        });
        sp.Children.Add(icon);
        sp.Children.Add(new TextBlock
        {
            Text = $"{time:yyyy-MM-dd HH:mm:ss} │ {message}{(string.IsNullOrEmpty(node) ? "" : $" [{node}]")}",
            Foreground = textBrush,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        });
        row.Content = sp;
        List.Items.Insert(0, row); // 新在上（倒序）
    }

    private void Trim()
    {
        while (_limit > 0 && List.Items.Count > _limit)
            List.Items.RemoveAt(List.Items.Count - 1);
    }

    // ============ 右键菜单 ============

    private void BuildContextMenu()
    {
        var menu = new ContextMenu();

        // 拷贝/剪切=全部消息（与「清除」的区别仅剪切先入剪贴板）
        var copy = new MenuItem { Header = "拷贝(_C)" };
        copy.Click += (_, _) =>
        {
            var lines = AllLines();
            if (lines.Count > 0)
                try { Clipboard.SetText(string.Join(Environment.NewLine, lines)); } catch { /* 剪贴板被占用（他进程打开剪贴板），静默 */ }
        };
        var cut = new MenuItem { Header = "剪切(_T)" };
        cut.Click += (_, _) =>
        {
            var lines = AllLines();
            if (lines.Count == 0) return;
            try { Clipboard.SetText(string.Join(Environment.NewLine, lines)); } catch { }
            List.Items.Clear();
        };
        var clear = new MenuItem { Header = "清除(_R)" };
        clear.Click += (_, _) => List.Items.Clear();

        var limit = new MenuItem { Header = "限制(_L)" };
        var limitGroup = new string[5] { "50条", "200条", "500条", "1000条", "不限制" };
        foreach (var opt in limitGroup)
        {
            var mi = new MenuItem { Header = opt, IsCheckable = true, IsChecked = opt == "200条" };
            mi.Click += (_, _) =>
            {
                _limit = opt switch { "50条" => 50, "200条" => 200, "500条" => 500, "1000条" => 1000, _ => 0 };
                foreach (var other in limit.Items.OfType<MenuItem>()) other.IsChecked = ReferenceEquals(other, mi);
                Trim();
            };
            limit.Items.Add(mi);
        }

        var save = new MenuItem { Header = "保存(_S)..." };
        save.Click += (_, _) => SaveToFile();

        var hide = new MenuItem { Header = "隐藏(_H)" };
        hide.Click += (_, _) => SetCollapsed(collapsed: true);

        menu.Items.Add(copy);
        menu.Items.Add(cut);
        menu.Items.Add(clear);
        menu.Items.Add(limit);
        menu.Items.Add(new Separator());
        menu.Items.Add(save);
        menu.Items.Add(hide);
        List.ContextMenu = menu;
    }

    /// <summary>全部消息行文本，时间正序（界面为倒序）；拷贝/剪切/保存共用，与落盘顺序一致。</summary>
    private List<string> AllLines() =>
        List.Items.OfType<ListBoxItem>()
            .Select(i => (i.Content as StackPanel)?.Children.OfType<TextBlock>().FirstOrDefault()?.Text)
            .Where(t => !string.IsNullOrEmpty(t))
            .Reverse()
            .Cast<string>()
            .ToList();

    private void SaveToFile()
    {
        var dlg = new SaveFileDialog
        {
            Title = "保存在线消息",
            Filter = "文本文件 (*.txt)|*.txt|全部文件 (*.*)|*.*",
            FileName = $"hotha-online-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        var lines = AllLines();
        try
        {
            System.IO.File.WriteAllLines(dlg.FileName, lines);
            GuiLocalLog.Info($"在线消息已保存到 {dlg.FileName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), $"保存失败：{ex.Message}", "HotHA", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public void SetCollapsed(bool collapsed)
    {
        _collapsed = collapsed;
        CollapsedChanged?.Invoke();
    }

    /// <summary>控制中心属性（系统▸选项）应用消息保留条数；0=不限制（与右键「限制」菜单同款语义）。</summary>
    public void SetLimit(int limit)
    {
        _limit = limit;
        Trim();
    }

    private void BtnCollapse_Click(object sender, RoutedEventArgs e) => SetCollapsed(collapsed: true);

    /// <summary>视图▸在线日志 开关回调目标（显示）。</summary>
    public void Show() => SetCollapsed(collapsed: false);
}
