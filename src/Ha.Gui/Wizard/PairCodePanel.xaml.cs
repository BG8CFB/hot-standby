using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Services;

namespace Ha.Gui.Wizard;

/// <summary>
/// 配对码面板（规格 1/2 §4.3）：签发、出示、复制、重新生成一次性配对码，并可导出对端配置文件。
/// 配对码 30 分钟内有效：面板按签发时刻倒数，到点标记过期并提示重新生成。签发失败按失败种类如实说明
/// （服务没有运行 / 无权限 / 超时 / 被拒绝），不说成成功。服务经 <see cref="Service"/> 注入。
/// </summary>
public partial class PairCodePanel : UserControl
{
    public static readonly DependencyProperty PrimaryAddressProperty = DependencyProperty.Register(
        nameof(PrimaryAddress), typeof(string), typeof(PairCodePanel), new FrameworkPropertyMetadata("", OnAddressChanged));

    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _copied = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private DateTime? _expiresAt;
    private bool _busy;
    private int _version;
    private bool _hadCode;

    public PairCodePanel()
    {
        InitializeComponent();
        _clock.Tick += (_, _) => Tick();
        _copied.Tick += (_, _) => ResetCopyButtons();
        Clear();
    }

    /// <summary>主节点地址：对端在「加入现有集群」里要填的本机心跳地址。</summary>
    public string PrimaryAddress { get => (string)GetValue(PrimaryAddressProperty); set => SetValue(PrimaryAddressProperty, value); }

    /// <summary>签发配对码的服务通道；没有设置时按「服务没有运行」处理。</summary>
    public IControlService? Service { get; set; }

    /// <summary>导出对端配置文件用的本机配置；null 时导出入口不可用并说明原因。</summary>
    public ClusterConfig? ConfigForExport { get; set; }

    /// <summary>取本机集群密钥（导出文件要带上它）。</summary>
    public Func<string> TokenProvider { get; set; } = PeerConfigExport.LocalToken;

    /// <summary>导出完成（或被取消）后通知宿主。</summary>
    public event Action? Exported;

    /// <summary>当前出示的配对码（已归一：大写、无分隔符）；没有有效配对码时为 null。</summary>
    public string? CurrentCode { get; private set; }

    public bool HasValidCode => CurrentCode is not null && _expiresAt > Now();

    /// <summary>最近一次签发失败的说明文字（测试读取）。</summary>
    internal string Hint => PanelHint.Text;

    internal TextBlock Code => CodeText;

    private static void OnAddressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((PairCodePanel)d).AddressText.Text = e.NewValue as string ?? "";

    /// <summary>清空面板：不显示任何配对码（回到未签发状态）。</summary>
    public void Clear()
    {
        _version++;
        CurrentCode = null;
        _expiresAt = null;
        _clock.Stop();
        CodeText.Text = "········";
        CodeText.Opacity = 0.35;
        CodeText.TextDecorations = null;
        ValidityText.Text = "";
        ValidityText.Foreground = StaticBrushes.TextSecondary;
        BtnCopyCode.IsEnabled = false;
        PanelHint.Clear();
    }

    /// <summary>向后台服务签发一个新配对码（同时作废上一个）。regenerate 为 true 时在面板里提示旧码已作废。</summary>
    public async Task RefreshAsync(bool regenerate = false)
    {
        var service = Service;
        if (_busy) return;
        _busy = true;
        BtnRegen.IsEnabled = false;
        BtnCopyCode.IsEnabled = false;
        CurrentCode = null;
        _expiresAt = null;
        _clock.Stop();
        ValidityText.Text = "";
        CodeText.Opacity = 0.35;
        CodeText.TextDecorations = null;
        CodeText.Text = "········";
        PanelHint.Clear();
        var version = ++_version;
        try
        {
            if (service is null)
            {
                ShowFailure(new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.Stopped()));
                return;
            }
            var result = await service.IssuePairCodeAsync();
            if (version != _version) return;
            if (!result.Ok)
            {
                ShowFailure(result.Failure!);
                return;
            }
            CurrentCode = WizardRules.NormalizePairCode(result.Value);
            CodeText.Text = WizardRules.FormatPairCode(CurrentCode);
            CodeText.Opacity = 1;
            // 应答里没有到期时刻：按签发时刻起算 30 分钟（与服务端的有效期一致）
            _expiresAt = Now() + PairingService.Ttl;
            ValidityText.Foreground = StaticBrushes.TextSecondary;
            Tick();
            _clock.Start();
            BtnCopyCode.IsEnabled = true;
            if (regenerate && _hadCode)
            {
                PanelHint.Info("已重新生成，旧配对码立即作废。");
                OperationLog.Record("重新生成配对码", true, "旧配对码已作废");
            }
            else
            {
                OperationLog.Record("出示配对码", true, "");
            }
            _hadCode = true;
        }
        finally
        {
            if (version == _version)
            {
                _busy = false;
                BtnRegen.IsEnabled = true;
            }
        }
    }

    /// <summary>独立窗口用：读取本机配置供导出（后台读文件，不占界面线程）。</summary>
    public async Task LoadConfigAsync()
    {
        ConfigForExport = await Task.Run(() => ConfigStore.TryLoad());
    }

    private void ShowFailure(PipeFailure failure)
    {
        // 异常原文不上面板：按失败种类给出「发生了什么：原因。怎么办。」
        OperationLog.Record("出示配对码", false, failure.Error);
        PanelHint.Error(PipeMessage.Describe(failure, "配对码没有签发"));
    }

    private void Tick()
    {
        if (_expiresAt is not { } until)
        {
            ValidityText.Text = "";
            return;
        }
        var left = until - Now();
        if (left <= TimeSpan.Zero)
        {
            // 到点即作废：服务端同样会拒绝，界面上不再让人去抄一个过期的码
            _clock.Stop();
            CurrentCode = null;
            CodeText.Opacity = 0.45;
            CodeText.TextDecorations = TextDecorations.Strikethrough;
            ValidityText.Text = "已过期";
            ValidityText.Foreground = StaticBrushes.DangerText;
            BtnCopyCode.IsEnabled = false;
            PanelHint.Warning("配对码已过期，点「重新生成」换一个新的。");
            return;
        }
        ValidityText.Text = "有效 " + (int)left.TotalMinutes + ":" + left.Seconds.ToString("00");
    }

    /// <summary>当前时钟（测试里改写以模拟时间流逝）。</summary>
    internal Func<DateTime> Now { get; set; } = () => DateTime.Now;

    /// <summary>按当前时钟刷新一次剩余有效期（测试用；界面上由每秒的定时器驱动）。</summary>
    internal void TickNow() => Tick();

    /// <summary>让当前配对码立即到期（测试用）。</summary>
    internal void ExpireForTest() => _expiresAt = Now().AddSeconds(-1);


    private void BtnCopyCode_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentCode is null || !Copy(CodeText.Text)) return;
        PanelHint.Clear();
        BtnCopyCode.Content = "已复制";
        _copied.Stop();
        _copied.Start();
    }

    private void BtnCopyAddress_Click(object sender, RoutedEventArgs e)
    {
        if (PrimaryAddress.Length == 0 || !Copy(PrimaryAddress)) return;
        BtnCopyAddress.Content = "已复制";
        _copied.Stop();
        _copied.Start();
    }

    /// <summary>写剪贴板；测试里换成记录调用的假实现（测试宿主不一定能打开剪贴板）。</summary>
    internal Func<string, bool> CopyToClipboard { get; set; } = text =>
    {
        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch
        {
            return false;
        }
    };

    private bool Copy(string text)
    {
        if (CopyToClipboard(text)) return true;
        PanelHint.Error("剪贴板现在不能用，请手动选中文字复制。");
        return false;
    }

    private void ResetCopyButtons()
    {
        _copied.Stop();
        BtnCopyCode.Content = "复制配对码";
        BtnCopyAddress.Content = "复制地址";
    }

    private async void BtnRegen_Click(object sender, RoutedEventArgs e)
    {
        // 签发新码即作废旧码（服务端单活跃码），不另设确认；执行期间按钮失效，不会重复签发
        await RefreshAsync(regenerate: true);
    }

    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        if (ConfigForExport is null)
        {
            PanelHint.Error("本机还没有可导出的集群配置。");
            return;
        }
        PeerConfigExport.Export(Window.GetWindow(this), ConfigForExport, TokenProvider);
        Exported?.Invoke();
    }
}
