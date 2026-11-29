using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 选择要受控的 Windows 服务（规格 2/2 §5.6）。服务清单在线程池上枚举（枚举要几十到几百毫秒）；
/// 已在受控清单里的整行置灰、右侧标「已添加」，不能再选。枚举失败或部分失败都写明原因，不显示成「没有服务」。
/// 「添加」不置灰：没有选中时点击给出行内提示。确定返回选中的服务名（Result）；取消为 null。
/// </summary>
public partial class SelectServiceDialog : Window
{
    private IReadOnlyList<ServiceRow> _all = Array.Empty<ServiceRow>();
    private bool _closed;

    public SelectServiceDialog(IEnumerable<string>? alreadyGuarded)
    {
        InitializeComponent();
        DialogSizing.FitToWorkArea(this);
        var guarded = new HashSet<string>(alreadyGuarded ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
        Closed += (_, _) => _closed = true;
        Loaded += async (_, _) => await LoadAsync(guarded);
    }

    /// <summary>确定后选中的服务名；取消为 null。</summary>
    public IReadOnlyList<string>? Result { get; private set; }

    /// <summary>枚举出的服务清单（测试与截图工具用）。</summary>
    internal IReadOnlyList<ServiceRow> All => _all;

    /// <summary>列表里显示出来的行数。</summary>
    internal int VisibleCount => ServiceList.Items.Count;

    /// <summary>列表区空状态的标题（没有匹配 / 无法读取系统服务列表）。</summary>
    internal string EmptyTitle => ListEmpty.Title;

    /// <summary>「添加」按钮当前为什么不可用（空 = 可用）；这个按钮不因没选中而置灰，原因写在左下角。</summary>
    internal string Hint => HintText.Text;

    internal static ServiceRow? RowOf(ListBoxItem item) => item.Tag as ServiceRow;

    private async Task LoadAsync(HashSet<string> guarded)
    {
        Loading.Visibility = Visibility.Visible;
        var catalog = await ServiceCatalog.ListAsync(guarded, CancellationToken.None);
        if (_closed) return;
        Loading.Visibility = Visibility.Collapsed;
        _all = catalog.Rows;
        Warning = catalog.Warning;
        ApplyFilter();
    }

    /// <summary>枚举失败或部分失败的说明；没有为 null。</summary>
    internal string? Warning { get; private set; }

    private void TbFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        ApplyFilter();
    }

    private TextBlock Cell(string text, int column, Brush? foreground = null) => new()
    {
        Text = text,
        FontSize = column == 1 ? 12 : 13,
        FontFamily = column == 1 ? new FontFamily(Tokens.MonoFamily) : FontFamily,
        Foreground = foreground ?? StaticBrushes.Text,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        ToolTip = text,
    };

    private void ApplyFilter()
    {
        var keyword = TbFilter.Text.Trim();
        ServiceList.Items.Clear();
        foreach (var row in _all)
        {
            if (keyword.Length > 0
                && row.Name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0
                && row.DisplayName.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0) continue;

            var grid = new Grid { Margin = new Thickness(12, 0, 12, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            var name = Cell(row.DisplayName, 0, row.Guarded ? StaticBrushes.TextDisabled : null);
            grid.Children.Add(name);
            for (var column = 1; column <= 3; column++)
            {
                var cell = Cell(column == 1 ? row.Name : column == 2 ? row.Status : row.StartType, column, row.Guarded ? StaticBrushes.TextDisabled : null);
                Grid.SetColumn(cell, column);
                grid.Children.Add(cell);
            }
            if (row.Guarded)
            {
                var tag = new Border
                {
                    Background = StaticBrushes.MutedLight,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1, 6, 1),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new TextBlock { Text = "已添加", FontSize = 12, Foreground = StaticBrushes.TextSecondary },
                };
                Grid.SetColumn(tag, 4);
                grid.Children.Add(tag);
            }
            // 已在受控清单里的行不能再选
            ServiceList.Items.Add(new ListBoxItem { Style = (Style)FindResource("RowEvent"), Content = grid, Tag = row, IsEnabled = !row.Guarded });
        }

        if (ServiceList.Items.Count == 0)
        {
            ListEmpty.Visibility = Visibility.Visible;
            if (_all.Count == 0)
            {
                ListEmpty.Title = Warning is null ? "本机没有枚举到任何服务" : "无法读取系统服务列表";
                ListEmpty.Hint = Warning ?? "请以管理员身份运行控制台后重试";
            }
            else
            {
                ListEmpty.Title = "没有匹配的服务";
                ListEmpty.Hint = "换一个关键字试试";
            }
        }
        else
        {
            ListEmpty.Visibility = Visibility.Collapsed;
        }
        HintText.Foreground = Warning is null ? StaticBrushes.TextSecondary : StaticBrushes.WarningText;
        HintText.Text = Warning is null ? "双击一个服务即可添加" : Warning;
    }

    private void ServiceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || HintText.Foreground != StaticBrushes.DangerText) return;
        // 选中之后「请先选择一个服务」的提示就撤掉
        HintText.Foreground = StaticBrushes.TextSecondary;
        HintText.Text = Warning ?? "双击一个服务即可添加";
    }

    private void ServiceList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ServiceList.SelectedItem is ListBoxItem) BtnOk_Click(sender, e);
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (ServiceList.SelectedItem is not ListBoxItem { Tag: ServiceRow selected })
        {
            // 不置灰「添加」：点了没选中就告诉用户为什么没有添加
            HintText.Foreground = StaticBrushes.DangerText;
            HintText.Text = "请先选择一个服务";
            ServiceList.Focus();
            return;
        }
        Result = new[] { selected.Name };
        DialogCloser.CloseDialog(this, true);
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogCloser.CloseDialog(this, false);
    }
}
