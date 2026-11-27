using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Ha.Core.Contracts;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;

namespace Ha.Gui.Wizard;

/// <summary>步骤页的阶段：填写中 / 正在执行（不可关、不可重复执行）/ 执行完成 / 执行失败。</summary>
public enum WizardPagePhase
{
    Editing,
    Executing,
    Done,
    Failed,
}

/// <summary>
/// 向导步骤页的基类：约定进入、离开、校验、主按钮文字与阶段。页面只经 <see cref="Host"/> 读写向导状态、
/// 调用服务层；窗口按页面的阶段刷新底部按钮栏（每页只有一个主色按钮）。
/// </summary>
public abstract class WizardPage : UserControl
{
    private WizardWindow? _host;
    private readonly Dictionary<string, (DispatcherTimer Timer, Action Action)> _timers = new();

    /// <summary>阶段变化通知窗口刷新按钮栏。</summary>
    public event Action? PhaseChanged;

    internal void Attach(WizardWindow host) => _host = host;

    /// <summary>所属向导窗口；构造期间（XAML 里的初值触发的事件）还没有挂上去，为 null。</summary>
    protected WizardWindow? HostOrNull => _host;

    protected WizardWindow Host => _host ?? throw new InvalidOperationException("向导页面还没有挂到窗口上");
    protected WizardState State => Host.State;
    protected IControlService Service => Host.Service;
    protected WizardProbes Probes => Host.Probes;

    public WizardPagePhase Phase { get; private set; } = WizardPagePhase.Editing;

    /// <summary>本页对应的向导步骤。</summary>
    public abstract WizardStep Step { get; }

    /// <summary>主按钮文字；null = 「下一步」。执行中与完成后由各页按阶段给出。</summary>
    public virtual string? PrimaryText => null;

    /// <summary>页面自身有进行中的短操作（环境检查）时，「上一步」与主按钮暂不可点。</summary>
    public virtual bool IsBusy => false;

    /// <summary>进行中显示在底部按钮栏左侧的提示；页面自己已经显示进度的给空串。</summary>
    public virtual string BusyHint => "正在处理，请稍候…";

    /// <summary>每次进入本步调用：刷新数据、自动检查。异步实现里要忽略离开本步后才返回的结果。</summary>
    public virtual Task EnterAsync() => Task.CompletedTask;

    /// <summary>离开本步调用。</summary>
    public virtual void Leave()
    {
        CancelDebounced();
        if (Phase == WizardPagePhase.Failed) SetPhase(WizardPagePhase.Editing);
    }

    /// <summary>点「下一步」或本步的主按钮：全量校验；返回 true 表示可以进入下一步。</summary>
    public virtual Task<bool> AdvanceAsync() => Task.FromResult(ValidateAll());

    /// <summary>全量校验：显示全部错误，焦点移到第一个出错的字段。没有输入的步骤恒为通过。</summary>
    public virtual bool ValidateAll() => true;

    /// <summary>
    /// 服务端拒绝保存时，把字段级原因显示到对应输入框下方（规格 2/2 §2.1）。
    /// 返回 true 表示本页接住了其中至少一条；接不住的由确认页显示在结果区。
    /// </summary>
    public virtual bool ShowServerErrors(IReadOnlyList<FieldErrorDto> errors) => false;

    protected void SetPhase(WizardPagePhase phase)
    {
        if (Phase == phase) return;
        Phase = phase;
        Host.RefreshBar();
        PhaseChanged?.Invoke();
    }

    protected void MarkDirty() => Host.MarkDirty();

    /// <summary>
    /// 输入停顿 400 毫秒后做一次格式类检查（规格 2/2 §7.3）：连续输入只触发最后一次。
    /// 离开页面时未触发的检查作废。
    /// </summary>
    protected void Debounce(string key, Action action)
    {
        if (_timers.TryGetValue(key, out var entry)) entry.Timer.Stop();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _timers.Remove(key);
            action();
        };
        _timers[key] = (timer, action);
        timer.Start();
    }

    protected void CancelDebounced()
    {
        foreach (var entry in _timers.Values) entry.Timer.Stop();
        _timers.Clear();
    }

    /// <summary>把焦点移到第一个出错的控件并滚动到可见。</summary>
    protected static void FocusFirst(params Control?[] controls)
    {
        foreach (var control in controls)
        {
            if (control is null || !control.IsVisible) continue;
            control.Focus();
            control.BringIntoView();
            return;
        }
    }

    /// <summary>把异步操作包起来：出错时弹三段式提示而不是让窗口崩掉。</summary>
    protected Task GuardAsync(Func<Task> work, string what) => Host.GuardAsync(work, what);
}

/// <summary>
/// 字段下方的校验提示（规格 2/2 §7.3）：16px 错误图标 + 13px 红字，长文案在字段宽度内自动折行。
/// Error 非空时把目标输入框的边框变红，修正后立即消失。没有错误时整行收起，但保留一行的高度，
/// 错误出现与消失时下面的内容不跳动。
/// </summary>
public sealed class FieldHint : Border
{
    public static readonly DependencyProperty ErrorProperty = DependencyProperty.Register(
        nameof(Error), typeof(string), typeof(FieldHint), new FrameworkPropertyMetadata("", OnErrorChanged));

    public static readonly DependencyProperty TargetProperty = DependencyProperty.Register(
        nameof(Target), typeof(Control), typeof(FieldHint), new FrameworkPropertyMetadata(null, OnTargetChanged));

    private readonly StatusIcon _icon = new() { Tone = StatusTone.Danger, Glyph = StatusGlyph.Alert, Diameter = 16, VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _text = new()
    {
        FontSize = Tokens.FontBody,
        Foreground = StaticBrushes.DangerText,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public FieldHint()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        _icon.Margin = new Thickness(0, 2, 6, 0);
        _text.Margin = new Thickness(0, 2, 0, 2);
        grid.Children.Add(_icon);
        Grid.SetColumn(_text, 1);
        grid.Children.Add(_text);
        Child = grid;
        MinHeight = 22;
        Apply();
    }

    /// <summary>错误文案；空串 = 无错误。</summary>
    public string Error { get => (string)GetValue(ErrorProperty); set => SetValue(ErrorProperty, value); }

    /// <summary>报错的输入框；null 只显示文字。</summary>
    public Control? Target { get => (Control?)GetValue(TargetProperty); set => SetValue(TargetProperty, value); }

    private static void OnErrorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((FieldHint)d).Apply();

    private static void OnTargetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var hint = (FieldHint)d;
        if (e.OldValue is Control old) Field.SetHasError(old, false);
        hint.Apply();
    }

    private void Apply()
    {
        var hasError = !string.IsNullOrEmpty(Error);
        _text.Text = Error ?? "";
        // 没有错误时保留一行高度（Hidden 而不是 Collapsed）：错误出现与消失时布局不跳
        Visibility = hasError ? Visibility.Visible : Visibility.Hidden;
        if (Target is { } target) Field.SetHasError(target, hasError);
    }
}

/// <summary>
/// 字段下方的即时结果行（「测试」按钮的结果、连接结果、占用检查结果）：16px 状态图标 + 13px 文字，
/// 长文案自动折行。颜色永远和图标、文字一起出现；清空后整行收起。
/// </summary>
public sealed class InlineResult : Border
{
    private readonly StatusIcon _icon = new() { Diameter = 16, VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _text = new() { FontSize = Tokens.FontBody, TextWrapping = TextWrapping.Wrap };

    public InlineResult()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        _icon.Margin = new Thickness(0, 1, 6, 0);
        _text.Margin = new Thickness(0, 1, 0, 1);
        grid.Children.Add(_icon);
        Grid.SetColumn(_text, 1);
        grid.Children.Add(_text);
        Child = grid;
        Margin = new Thickness(0, 4, 0, 0);
        Visibility = Visibility.Collapsed;
    }

    public string Text => _text.Text;

    public bool HasMessage => Visibility == Visibility.Visible;

    public void Show(StatusTone tone, StatusGlyph glyph, string text)
    {
        _icon.Tone = tone;
        _icon.Glyph = glyph;
        _text.Foreground = tone switch
        {
            StatusTone.Success => StaticBrushes.SuccessText,
            StatusTone.Warning => StaticBrushes.WarningText,
            StatusTone.Danger => StaticBrushes.DangerText,
            _ => StaticBrushes.Text,
        };
        _text.Text = text;
        Visibility = Visibility.Visible;
    }

    public void Success(string text) => Show(StatusTone.Success, StatusGlyph.Check, text);
    public void Warning(string text) => Show(StatusTone.Warning, StatusGlyph.Alert, text);
    public void Error(string text) => Show(StatusTone.Danger, StatusGlyph.Close, text);
    public void Info(string text) => Show(StatusTone.Primary, StatusGlyph.Info, text);
    public void Busy(string text) => Show(StatusTone.Primary, StatusGlyph.Spin, text);

    public void Clear()
    {
        _text.Text = "";
        Visibility = Visibility.Collapsed;
    }
}

/// <summary>环境检查表的一行：检查项、结果（图标 + 文字）与说明。阻断行带浅红底色。</summary>
public sealed class PreflightRowView
{
    public PreflightRowView(string name, PreflightItem? item)
    {
        Name = name;
        if (item is null)
        {
            LevelText = "检查中";
            Detail = "正在检查…";
            Tone = StatusTone.Muted;
            Glyph = StatusGlyph.Spin;
            LevelBrush = StaticBrushes.TextSecondary;
            RowBackground = Brushes.Transparent;
            return;
        }
        Detail = item.Detail;
        IsBlocker = item.IsBlocker;
        switch (item.Level)
        {
            case PreflightLevel.Pass:
                LevelText = "通过";
                Tone = StatusTone.Success;
                Glyph = StatusGlyph.Check;
                LevelBrush = StaticBrushes.SuccessText;
                break;
            case PreflightLevel.Warn:
                LevelText = "警告";
                Tone = StatusTone.Warning;
                Glyph = StatusGlyph.Alert;
                LevelBrush = StaticBrushes.WarningText;
                break;
            default:
                LevelText = "阻断";
                Tone = StatusTone.Danger;
                Glyph = StatusGlyph.Close;
                LevelBrush = StaticBrushes.DangerText;
                break;
        }
        RowBackground = item.IsBlocker ? StaticBrushes.DangerLight : Brushes.Transparent;
    }

    public string Name { get; }
    public string LevelText { get; }
    public string Detail { get; }
    public StatusTone Tone { get; }
    public StatusGlyph Glyph { get; }
    public Brush LevelBrush { get; }
    public Brush RowBackground { get; }
    public bool IsBlocker { get; }
}
