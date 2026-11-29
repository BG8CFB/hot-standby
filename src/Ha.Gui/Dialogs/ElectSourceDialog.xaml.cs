using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 以本机数据为准（规格 2/2 §5.7）。对话框只做危险确认的交互，实际操作由调用方在 DialogResult 为 true 之后下发。
/// 前置条件自动检查（另一台服务器已关机或断网、集群引擎在运行、本机是备节点、没有被网络隔离），任何一项不通过都不能执行；
/// 点肯定按钮之前再取一次最新状态复核，避免按打开窗口时的旧状态下发。
/// </summary>
public partial class ElectSourceDialog : Window
{
    private const string ConfirmWord = "覆盖";

    private readonly Func<Task<PipeResult<ClusterStatusSnapshot>>> _refresh;
    private readonly ClusterConfig? _cfg;
    private IReadOnlyList<PrecheckItem> _items = Array.Empty<PrecheckItem>();
    private bool _checking;
    private bool _confirmed;

    /// <param name="refresh">取最新状态（打开时与确认前各取一次）。</param>
    /// <param name="cfg">当前配置，用来列出将被覆盖的同步任务。</param>
    public ElectSourceDialog(Func<Task<PipeResult<ClusterStatusSnapshot>>> refresh, ClusterConfig? cfg)
    {
        InitializeComponent();
        _refresh = refresh;
        _cfg = cfg;
        DialogSizing.FitToWorkArea(this);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
        Loaded += async (_, _) =>
        {
            // 破坏性确认的初始焦点在安全的一侧
            BtnCancel.Focus();
            ShowImpact();
            await RefreshAsync();
        };
    }

    /// <summary>确认词（测试用）。</summary>
    internal static string Word => ConfirmWord;

    internal IReadOnlyList<PrecheckItem> Items => _items;

    /// <summary>肯定按钮当前为什么不可点；可点时为空。</summary>
    /// <summary>肯定按钮当前为什么不可点（写在按钮左边）；可点时为空。</summary>
    internal string GateReason => GateReasonText.Text;

    internal bool ConfirmEnabled => BtnConfirm.IsEnabled;

    /// <summary>窗口打开时应获得焦点的按钮（破坏性确认把焦点放在安全的一侧）。</summary>
    internal Button InitialFocusButton => BtnCancel;

    /// <summary>用户点了肯定按钮。</summary>
    internal bool Confirmed => _confirmed;

    private void ShowImpact()
    {
        ImpactList.Children.Clear();
        var targets = ElectSourceRules.Impact(_cfg);
        if (targets.Count == 0)
        {
            ImpactList.Children.Add(new TextBlock
            {
                Text = "还没有同步任务：这次操作只会让本机成为主节点。", FontSize = Tokens.FontBody, Foreground = StaticBrushes.Text, TextWrapping = TextWrapping.Wrap,
            });
            return;
        }
        foreach (var text in targets)
        {
            var row = new TextBlock
            {
                Text = "• " + text, FontSize = Tokens.FontBody, Foreground = StaticBrushes.Text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2),
            };
            ImpactList.Children.Add(row);
        }
    }

    private async Task RefreshAsync()
    {
        if (_checking) return;
        _checking = true;
        ProbeSpin.Visibility = Visibility.Visible;
        PipeResult<ClusterStatusSnapshot> status;
        try
        {
            status = await _refresh();
        }
        finally
        {
            _checking = false;
            ProbeSpin.Visibility = Visibility.Collapsed;
        }
        _items = ElectSourceRules.Precheck(status.Ok ? status.Value : null, DateTime.Now);
        PrecheckList.Children.Clear();
        foreach (var item in _items)
        {
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var icon = new Controls.StatusIcon
            {
                Diameter = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 3, 0, 0),
                Tone = item.Passed ? StatusTone.Success : StatusTone.Danger, Glyph = item.Passed ? StatusGlyph.Check : StatusGlyph.Close,
            };
            row.Children.Add(icon);
            var text = new TextBlock { FontSize = Tokens.FontBody, TextWrapping = TextWrapping.Wrap };
            text.Inlines.Add(new System.Windows.Documents.Run(item.Title) { FontWeight = FontWeights.SemiBold });
            text.Inlines.Add(new System.Windows.Documents.Run("：" + item.Detail));
            System.Windows.Controls.Grid.SetColumn(text, 1);
            row.Children.Add(text);
            PrecheckList.Children.Add(row);
        }
        UpdateGate();
    }

    private void Gate_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        UpdateGate();
    }

    private void TbWord_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        UpdateGate();
    }

    private bool WordOk => string.Equals(TbWord.Text.Trim(), ConfirmWord, StringComparison.Ordinal);

    private void UpdateGate()
    {
        var blocked = ElectSourceRules.BlockReason(_items);
        BtnConfirm.IsEnabled = ChkAck.IsChecked == true && WordOk && blocked is null && !_checking;
        // 两个门槛没满足时原因直接写在按钮左边（规格 2/2 §5.7、§7.2）
        GateReasonText.Text = ChkAck.IsChecked != true ? "请先勾选确认"
            : !WordOk ? $"请输入“{ConfirmWord}”"
            : _checking ? "正在检查前置条件…"
            : blocked ?? "";
    }

    private async void TbWord_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        // 在确认词输入框里按回车 = 点肯定按钮（仅当两个门槛都已满足）
        await RefreshAsync();
        if (BtnConfirm.IsEnabled) BtnConfirm_Click(this, new RoutedEventArgs());
    }

    private async void BtnConfirm_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ConfirmAsync();
        }
        catch (Exception ex)
        {
            // 复核状态时出到的异常：不执行，窗口留着
            GuiLocalLog.Error("以本机数据为准的确认检查时出现内部错误：" + ex);
        }
    }

    /// <summary>
    /// 点肯定按钮：下发之前按最新状态再检查一次——另一台服务器如果已经回来，现在不能执行。
    /// 返回是否确认执行。
    /// </summary>
    internal async Task<bool> ConfirmAsync()
    {
        if (!BtnConfirm.IsEnabled) return false;
        var gatesMet = ChkAck.IsChecked == true && WordOk;
        await RefreshAsync();
        if (!gatesMet || !BtnConfirm.IsEnabled) return false;
        _confirmed = true;
        DialogCloser.CloseDialog(this, true);
        return true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => Close();
}
