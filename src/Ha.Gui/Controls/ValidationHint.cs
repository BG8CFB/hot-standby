using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ha.Gui.Services;

namespace Ha.Gui.Controls;

/// <summary>
/// 输入框错误态开关（规格 2/2 §7.3）：Field.SetHasError(输入框, true) 让套用 InputBox 样式的
/// 输入框边框变红；通常由 ValidationHint 代劳，表单代码不必直接调用。
/// 输入框样式 InputBox 的模板触发器读本属性。
/// </summary>
public static class Field
{
    public static readonly DependencyProperty HasErrorProperty = DependencyProperty.RegisterAttached(
        "HasError", typeof(bool), typeof(Field), new FrameworkPropertyMetadata(false));

    public static bool GetHasError(DependencyObject o) => (bool)o.GetValue(HasErrorProperty);

    public static void SetHasError(DependencyObject o, bool value) => o.SetValue(HasErrorProperty, value);
}

/// <summary>
/// 行内校验提示（规格 2/2 §7.3）：字段正下方一行 13px 红字，前置 16px 错误图标；字段上方的标签不变色。
/// 绑定 Target 后，Error 非空时自动把目标输入框的边框变红，修正后立即消失；同一表单可同时显示多个字段的错误。
/// 用法：
///   &lt;TextBox x:Name="TbName" Style="{StaticResource InputBox}" /&gt;
///   &lt;ctl:ValidationHint Target="{Binding ElementName=TbName}" Error="{Binding NameError}" /&gt;
/// </summary>
public sealed class ValidationHint : Border
{
    public static readonly DependencyProperty ErrorProperty = DependencyProperty.Register(
        nameof(Error), typeof(string), typeof(ValidationHint), new FrameworkPropertyMetadata("", OnErrorChanged));

    public static readonly DependencyProperty TargetProperty = DependencyProperty.Register(
        nameof(Target), typeof(Control), typeof(ValidationHint), new FrameworkPropertyMetadata(null, OnTargetChanged));

    private readonly StatusIcon _icon = new() { Tone = StatusTone.Danger, Glyph = StatusGlyph.Alert, Diameter = 16, VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _text = new()
    {
        FontSize = Tokens.FontBody,
        Foreground = StaticBrushes.DangerText,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
    };
    // 横向网格而不是 StackPanel：文字列取剩余宽度，长文案会折行，不会被右边裁掉
    private readonly Grid _panel = new();

    public ValidationHint()
    {
        _text.Margin = new Thickness(6, 0, 0, 0);
        _panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _panel.Children.Add(_icon);
        Grid.SetColumn(_text, 1);
        _panel.Children.Add(_text);
        Child = _panel;
        Margin = new Thickness(0, 4, 0, 0);
        Apply();
    }

    /// <summary>错误文案；空串 = 无错误（整行收起、目标输入框恢复）。</summary>
    public string Error { get => (string)GetValue(ErrorProperty); set => SetValue(ErrorProperty, value); }

    /// <summary>报错的输入框；null 只显示文字。</summary>
    public Control? Target { get => (Control?)GetValue(TargetProperty); set => SetValue(TargetProperty, value); }

    private static void OnErrorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((ValidationHint)d).Apply();

    private static void OnTargetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var hint = (ValidationHint)d;
        if (e.OldValue is Control old) Field.SetHasError(old, false);
        hint.Apply();
    }

    private void Apply()
    {
        var hasError = !string.IsNullOrEmpty(Error);
        _text.Text = Error;
        Visibility = hasError ? Visibility.Visible : Visibility.Collapsed;
        if (Target is { } target) Field.SetHasError(target, hasError);
    }
}
