using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>绑定用：把后台服务的状态原文换成界面上的显示口径（JobNotes.DisplayStatus）。列表里、详情里用到服务端原文的地方都经它。</summary>
public sealed class StatusDisplayConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        JobNotes.DisplayStatus(value as string);

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        System.Windows.Data.Binding.DoNothing;
}

/// <summary>
/// 输入框的占位提示（输入框为空且没有焦点时显示的灰字，如「搜索关键字」）。
/// 用法：&lt;TextBox Style="{StaticResource InputBox}" dlg:Placeholder.Text="搜索关键字" /&gt;。
/// 画在输入框自己的装饰层上，不进入输入框的 Text，不会被人当作已经填了内容。
/// </summary>
public static class Placeholder
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(Placeholder), new FrameworkPropertyMetadata(null, OnTextChanged));

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TextBox, PlaceholderAdorner> Adorners = new();

    public static string? GetText(DependencyObject o) => (string?)o.GetValue(TextProperty);
    public static void SetText(DependencyObject o, string? value) => o.SetValue(TextProperty, value);

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox box) return;
        if (e.NewValue is not string { Length: > 0 } text)
        {
            Detach(box);
            box.TextChanged -= Changed;
            box.GotKeyboardFocus -= Changed;
            box.LostKeyboardFocus -= Changed;
            box.Loaded -= Loaded;
            box.Unloaded -= Unloaded;
            return;
        }
        box.TextChanged += Changed;
        box.GotKeyboardFocus += Changed;
        box.LostKeyboardFocus += Changed;
        box.Loaded += Loaded;
        box.Unloaded += Unloaded;
        if (box.IsLoaded) Attach(box, text);
    }

    private static void Changed(object sender, RoutedEventArgs e)
    {
        if (Adorners.TryGetValue((TextBox)sender, out var adorner)) adorner.InvalidateVisual();
    }

    private static void Loaded(object sender, RoutedEventArgs e)
    {
        var box = (TextBox)sender;
        if (GetText(box) is { Length: > 0 } text) Attach(box, text);
    }

    private static void Unloaded(object sender, RoutedEventArgs e) => Detach((TextBox)sender);

    private static void Attach(TextBox box, string text)
    {
        if (Adorners.TryGetValue(box, out _)) return;
        var layer = AdornerLayer.GetAdornerLayer(box);
        if (layer is null) return;
        var adorner = new PlaceholderAdorner(box, text);
        Adorners.Add(box, adorner);
        layer.Add(adorner);
    }

    private static void Detach(TextBox box)
    {
        if (!Adorners.TryGetValue(box, out var adorner)) return;
        AdornerLayer.GetAdornerLayer(box)?.Remove(adorner);
        Adorners.Remove(box);
    }

    private sealed class PlaceholderAdorner : Adorner
    {
        private static readonly Typeface Face = new(new FontFamily(Tokens.FontFamily), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        private readonly TextBox _box;
        private readonly string _text;

        public PlaceholderAdorner(TextBox box, string text) : base(box)
        {
            _box = box;
            _text = text;
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (_box.Text.Length > 0 || _box.IsKeyboardFocused) return;
            var text = new FormattedText(_text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face,
                Tokens.FontBody, StaticBrushes.TextDisabled, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(text, new Point(_box.Padding.Left, Math.Max(0, (RenderSize.Height - text.Height) / 2)));
        }
    }
}

/// <summary>对话框的收尾：以对话框方式显示时交回结果再关闭。</summary>
public static class DialogCloser
{
    /// <summary>
    /// 设 DialogResult 并关闭。以普通方式显示的窗口（截图工具、测试）不是以模态方式打开的，没有 DialogResult 可设，
    /// 直接赋值会抛异常——这种情况只关闭。
    /// </summary>
    public static void CloseDialog(Window window, bool? result)
    {
        try
        {
            window.DialogResult = result;
        }
        catch (InvalidOperationException)
        {
            // 不是以模态方式显示的：没有结果可交
        }
        window.Close();
    }
}
