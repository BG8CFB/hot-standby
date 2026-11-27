using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Ha.Core.Contracts;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;
using Microsoft.Win32;

namespace Ha.Gui.Controls;

/// <summary>
/// 事件页：事件流 + 筛选 + 导出。数据由主窗口每轮轮询送进来（后台服务事件 + 操作记录 + 控制台本地事件），
/// 增量合并不重置选中与滚动位置（EventFeed.Reconcile）。服务离线时说明「这里只显示控制台自己的记录」（GUI-14）。
/// </summary>
public partial class EventsPage : UserControl
{
    private readonly IShell _shell;
    private readonly ObservableCollection<EventItem> _rows = new();
    private readonly ICollectionView _view;
    private DateTime? _clearedBefore;
    private int _limit = EventFeed.DefaultLimit;
    private bool _serviceUp = true;
    private string? _serviceDownText;

    public EventsPage(IShell shell)
    {
        InitializeComponent();
        _shell = shell;
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = o => Filter.Passes((EventItem)o, DateTime.Now);
        EventList.ItemsSource = _view;
    }

    /// <summary>当前生效的筛选条件。</summary>
    public EventFilter Filter => new(
        ChkInfo.IsChecked == true,
        ChkWarning.IsChecked == true,
        ChkError.IsChecked == true,
        TagOf(CbSource) is { Length: > 0 } src ? (EventSource)Enum.Parse(typeof(EventSource), src) : null,
        MaxAgeOf(CbAge),
        TbKeyword.Text);

    private static string TagOf(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    /// <summary>时间范围的 Tag 是分钟数；「全部时间」的 0 表示不限（不能当成 0 分钟，否则什么都筛不出来）。</summary>
    private static TimeSpan? MaxAgeOf(ComboBox box) =>
        int.TryParse(TagOf(box), out var minutes) && minutes > 0 ? TimeSpan.FromMinutes(minutes) : null;

    /// <summary>按「设置 ▸ 控制台」的保留条数裁剪；0 = 不限制。</summary>
    public void SetLimit(int limit)
    {
        _limit = limit;
        if (_limit > 0)
            while (_rows.Count > _limit) _rows.RemoveAt(_rows.Count - 1);
    }

    /// <summary>每轮轮询送入新数据：serviceTail 为这一轮拉到的服务日志尾段（离线为 null）。</summary>
    public void Update(IReadOnlyList<EventLineDto>? serviceTail, bool serviceUp, string? serviceDownText)
    {
        _serviceUp = serviceUp;
        _serviceDownText = serviceDownText;
        var desired = EventFeed.Merge(_rows, serviceTail, OperationLog.Snapshot(), GuiLocalLog.Snapshot(), _limit, _clearedBefore);
        EventFeed.Reconcile(_rows, desired);
        _view.Refresh();
        RefreshFooter();
    }

    /// <summary>最新 n 条（不做筛选），概览页「最近事件」用。</summary>
    public IReadOnlyList<EventItem> Recent(int count)
    {
        var list = new List<EventItem>(Math.Min(count, _rows.Count));
        foreach (var r in _rows)
        {
            if (list.Count >= count) break;
            list.Add(r);
        }
        return list;
    }

    /// <summary>当前筛选结果按时间倒序（导出用）。</summary>
    public IReadOnlyList<EventItem> VisibleItems()
    {
        var list = new List<EventItem>();
        foreach (var o in _view) list.Add((EventItem)o);
        return list;
    }

    /// <summary>当前保留的事件条数（含被筛选掉的）。</summary>
    public int Count => _rows.Count;

    private void RefreshFooter()
    {
        var visible = VisibleItems().Count;
        CountText.Text = $"共 {visible} 条";

        var anyRows = _rows.Count > 0;
        Empty.Visibility = anyRows ? Visibility.Collapsed : Visibility.Visible;
        if (!anyRows)
        {
            if (_clearedBefore is not null)
            {
                Empty.Icon = TryFindResource("GeoEvents") as Geometry;
                Empty.Title = "显示已清除";
                Empty.Hint = "之后新产生的事件会出现在这里";
            }
            else if (!_serviceUp)
            {
                Empty.Icon = TryFindResource("GeoPlug") as Geometry;
                Empty.Title = "无法读取后台服务的日志";
                Empty.Hint = "HotHA 服务没有运行，这里只显示控制台自己的操作记录";
            }
            else
            {
                Empty.Icon = TryFindResource("GeoEvents") as Geometry;
                Empty.Title = "还没有事件";
                Empty.Hint = "集群运行过程中产生的消息会出现在这里";
            }
        }
        else if (visible == 0)
        {
            Empty.Visibility = Visibility.Visible;
            Empty.Icon = TryFindResource("GeoSearch") as Geometry;
            Empty.Title = "没有符合筛选条件的事件";
            Empty.Hint = "放宽级别、时间或关键字条件后再看";
        }

        // 离线时服务事件不再更新，说明剩下的是哪一路
        OfflineHint.Text = !_serviceUp && anyRows ? "HotHA 服务没有运行：这里只显示控制台自己的操作记录" : "";
        OfflineHint.ToolTip = _serviceUp ? null : _serviceDownText;
    }

    // ============ 筛选交互 ============

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        // 带初值的控件在 InitializeComponent 内就会触发本回调，此时其它字段还没接线
        if (!IsInitialized) return;
        _view.Refresh();
        RefreshFooter();
    }

    private void TbKeyword_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        KeywordHint.Visibility = string.IsNullOrEmpty(TbKeyword.Text) ? Visibility.Visible : Visibility.Collapsed;
        _view.Refresh();
        RefreshFooter();
    }

    /// <summary>清除显示：记下水位，之后到达的旧事件不再出现（服务端日志与操作记录不受影响）。</summary>
    private void BtnClear_Click(object sender, RoutedEventArgs e)
    {
        _clearedBefore = DateTime.Now;
        _rows.Clear();
        _view.Refresh();
        RefreshFooter();
    }

    /// <summary>把当前筛选结果存成 UTF-8 文本。</summary>
    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        var items = VisibleItems();
        var dlg = new SaveFileDialog
        {
            Title = "导出事件",
            Filter = "文本文件 (*.txt)|*.txt|全部文件 (*.*)|*.*",
            FileName = $"HotHA-事件-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
        };
        if (dlg.ShowDialog(_shell.OwnerWindow) != true) return;
        try
        {
            // 带 BOM 的 UTF-8：Win7 / Server 2008 R2 的记事本只认带 BOM 的 UTF-8
            File.WriteAllText(dlg.FileName, EventFeed.Export(items), new UTF8Encoding(true));
            OperationLog.Record("导出事件", true, $"{items.Count} 条 → {Path.GetFileName(dlg.FileName)}");
            _shell.ShowToast($"已导出 {items.Count} 条事件");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBoxEx.Error(_shell.OwnerWindow, "导出事件", "事件没有导出：无法写入所选文件。", "请换一个位置或文件名后重试。", ex.Message);
            OperationLog.Record("导出事件", false, ex.Message);
        }
    }
}
