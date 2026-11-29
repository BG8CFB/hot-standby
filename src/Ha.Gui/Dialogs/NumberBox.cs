using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 数字输入框（规格 2/2 §5.2）：输入框右侧是上下两个小按钮，不用 7px 的小三角。可以手输，也可以按步长增减。
/// 用法：&lt;dlg:NumberBox x:Name="Num" Min="1" Max="30" Step="1" Decimals="0" Unit="秒" /&gt;，
/// 行内校验的 Target 直接指向它。取值用 Value（decimal?）或 IntValue；范围校验在表单的规则里做，控件本身不拦输入。
/// </summary>
public sealed class NumberBox : Control
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(NumberBox),
        new FrameworkPropertyMetadata("0", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MinProperty = DependencyProperty.Register(
        nameof(Min), typeof(decimal?), typeof(NumberBox), new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty MaxProperty = DependencyProperty.Register(
        nameof(Max), typeof(decimal?), typeof(NumberBox), new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty StepProperty = DependencyProperty.Register(
        nameof(Step), typeof(decimal), typeof(NumberBox), new FrameworkPropertyMetadata(1m));

    public static readonly DependencyProperty DecimalsProperty = DependencyProperty.Register(
        nameof(Decimals), typeof(int), typeof(NumberBox), new FrameworkPropertyMetadata(0));

    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(
        nameof(Unit), typeof(string), typeof(NumberBox), new FrameworkPropertyMetadata(""));

    public static readonly DependencyProperty IsReadOnlyProperty = DependencyProperty.Register(
        nameof(IsReadOnly), typeof(bool), typeof(NumberBox), new FrameworkPropertyMetadata(false));

    private TextBox? _box;
    private Button? _up;
    private Button? _down;

    public NumberBox()
    {
        // 外观按类型键到所在窗口 / 页面合并的 DialogResources.xaml 里取（延迟引用：合并在谁之后都可以）
        SetResourceReference(StyleProperty, typeof(NumberBox));
        IsTabStop = false;
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (_box is not null) _box.PreviewKeyDown -= Box_PreviewKeyDown;
        if (_up is not null) _up.Click -= Up_Click;
        if (_down is not null) _down.Click -= Down_Click;
        _box = GetTemplateChild("PART_Box") as TextBox;
        _up = GetTemplateChild("PART_Up") as Button;
        _down = GetTemplateChild("PART_Down") as Button;
        if (_box is not null) _box.PreviewKeyDown += Box_PreviewKeyDown;
        if (_up is not null) _up.Click += Up_Click;
        if (_down is not null) _down.Click += Down_Click;
    }

    /// <summary>输入框里的文本（绑定用）。表单读它做范围校验。</summary>
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }

    public decimal? Min { get => (decimal?)GetValue(MinProperty); set => SetValue(MinProperty, value); }
    public decimal? Max { get => (decimal?)GetValue(MaxProperty); set => SetValue(MaxProperty, value); }
    public decimal Step { get => (decimal)GetValue(StepProperty); set => SetValue(StepProperty, value); }
    public int Decimals { get => (int)GetValue(DecimalsProperty); set => SetValue(DecimalsProperty, value); }
    /// <summary>输入框右侧的单位（如「秒」「Mbps」）。</summary>
    public string Unit { get => (string)GetValue(UnitProperty); set => SetValue(UnitProperty, value); }

    /// <summary>只读（查看态）：不能输入，上下按钮也不可用。</summary>
    public bool IsReadOnly { get => (bool)GetValue(IsReadOnlyProperty); set => SetValue(IsReadOnlyProperty, value); }

    /// <summary>当前能解析出来的数值；不是数字时为 null。</summary>
    public decimal? Value => decimal.TryParse((Text ?? "").Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;

    public int? IntValue => Value is { } d && d == decimal.Truncate(d) && d is >= int.MinValue and <= int.MaxValue ? (int)d : null;

    /// <summary>把键盘焦点放进输入框（提交时定位到第一个出错字段用）。</summary>
    public void FocusEdit() => _box?.Focus();

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == TextProperty) ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>文本变化（手输或按上下按钮）。</summary>
    public event EventHandler? ValueChanged;

    /// <summary>按步长加一步并夹在范围内；当前不是数字时从下限起步。</summary>
    public void StepUp() => StepBy(Step);

    public void StepDown() => StepBy(-Step);

    private void StepBy(decimal delta)
    {
        var value = (Value ?? Min ?? 0) + delta;
        if (Min is { } min) value = Math.Max(min, value);
        if (Max is { } max) value = Math.Min(max, value);
        Text = value.ToString("F" + Math.Max(0, Decimals), CultureInfo.InvariantCulture);
    }

    private void Up_Click(object sender, RoutedEventArgs e)
    {
        StepUp();
        // 焦点留在输入框里：连点上下按钮后还能直接改数字
        _box?.Focus();
    }

    private void Down_Click(object sender, RoutedEventArgs e)
    {
        StepDown();
        _box?.Focus();
    }

    private void Box_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Up) { StepUp(); e.Handled = true; }
        else if (e.Key == Key.Down) { StepDown(); e.Handled = true; }
    }
}
