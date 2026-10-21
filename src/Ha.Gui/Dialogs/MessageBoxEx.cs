using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 五档标题消息框：信息 / 错误 / 警告 / 对不起 / 询问。
/// 系统 MessageBoxImage 没有「对不起」档（用于危险操作被拒/操作失败），故自绘窗口承载五档。
/// 三种按钮组合：确定(O)；是(Y)/否(N)；确定(O)/取消(C)。Esc=否/取消。
/// 用法：MessageBoxEx.Show(owner, msg, "错误", MsgBoxKind.Error) / Ask(...) / Confirm(...)。
/// </summary>
public enum MsgBoxKind
{
    /// <summary>「消息」档：一般提示。</summary>
    Info,

    /// <summary>「错误」档：操作失败且可重试/需修正输入。</summary>
    Error,

    /// <summary>「警告」档：有后果但可继续。</summary>
    Warn,

    /// <summary>「对不起」档：危险/不可逆操作被拒、严重失败。</summary>
    Sorry,

    /// <summary>「询问」档：是/否询问。</summary>
    Query,
}

/// <summary>code-only 消息框（无 XAML）：五档标题由调用方传中文字面量，图标与配色由档位决定。</summary>
public static class MessageBoxEx
{
    /// <summary>单「确定」按钮。</summary>
    public static void Show(Window? owner, string message, string title, MsgBoxKind kind) =>
        Run(owner, message, title, kind, buttons: MessageBoxButtons.Ok);

    /// <summary>「是/否」按钮，返回是否点了「是」。</summary>
    public static bool Ask(Window? owner, string message, string title, MsgBoxKind kind = MsgBoxKind.Query) =>
        Run(owner, message, title, kind, MessageBoxButtons.YesNo) == true;

    /// <summary>「确定/取消」按钮，返回是否点了「确定」。</summary>
    public static bool Confirm(Window? owner, string message, string title, MsgBoxKind kind = MsgBoxKind.Warn) =>
        Run(owner, message, title, kind, MessageBoxButtons.OkCancel) == true;

    private enum MessageBoxButtons { Ok, YesNo, OkCancel }

    /// <summary>模态运行；返回 true=肯定按钮（确定/是），false=否定按钮（否/取消）。</summary>
    private static bool? Run(Window? owner, string message, string title, MsgBoxKind kind, MessageBoxButtons buttons)
    {
        var win = new Window
        {
            Title = title,
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.Height,
            Width = 460,
            ShowInTaskbar = false,
            Background = System.Windows.Application.Current.FindResource("BrushCard") as Brush ?? Brushes.White,
        };

        var root = new Border { Padding = new Thickness(24, 20, 24, 18) };
        var panel = new StackPanel();

        // 主体：图标 + 消息
        var body = new StackPanel { Orientation = Orientation.Horizontal };
        body.Children.Add(MakeIcon(kind));
        body.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Foreground = System.Windows.Application.Current.FindResource("BrushText") as Brush ?? Brushes.Black,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 0, 0, 0),
        });
        panel.Children.Add(body);

        // 按钮行（右对齐，Windows 消息框惯例：肯定在左、否定在右，间距 8）
        bool? result = null;
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0),
        };

        Button Affirm(string content)
        {
            var b = new Button
            {
                Content = content,
                MinWidth = 88,
                Padding = new Thickness(12, 6, 12, 6),
                Foreground = Brushes.White,
                FontSize = 13,
                Cursor = Cursors.Hand,
            };
            b.SetResourceReference(Control.BackgroundProperty, "BrushPrimary");
            b.SetResourceReference(Control.BorderBrushProperty, "BrushPrimary");
            return b;
        }

        Button Plain(string content)
        {
            var b = new Button
            {
                Content = content,
                MinWidth = 88,
                Padding = new Thickness(12, 6, 12, 6),
                FontSize = 13,
                Cursor = Cursors.Hand,
                Background = Brushes.White,
                BorderBrush = System.Windows.Application.Current.FindResource("BrushLine") as Brush,
            };
            return b;
        }

        void Add(Button first, Button second)
        {
            second.Margin = new Thickness(8, 0, 0, 0);
            row.Children.Add(first);
            row.Children.Add(second);
        }

        switch (buttons)
        {
            case MessageBoxButtons.Ok:
            {
                var ok = Affirm("确定(_O)");
                ok.Click += (_, _) => { result = true; win.Close(); };
                row.Children.Add(ok);
                break;
            }
            case MessageBoxButtons.YesNo:
            {
                var yes = Affirm("是(_Y)");
                yes.Click += (_, _) => { result = true; win.Close(); };
                var no = Plain("否(_N)");
                no.Click += (_, _) => { result = false; win.Close(); };
                Add(yes, no);
                break;
            }
            case MessageBoxButtons.OkCancel:
            {
                var ok = Affirm("确定(_O)");
                ok.Click += (_, _) => { result = true; win.Close(); };
                var cancel = Plain("取消(_C)");
                cancel.Click += (_, _) => { result = false; win.Close(); };
                Add(ok, cancel);
                break;
            }
        }

        panel.Children.Add(row);
        root.Child = panel;
        win.Content = root;

        // Esc = 否定（与 Windows 消息框一致）
        win.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                result = false;
                win.Close();
                e.Handled = true;
            }
        };

        win.ShowDialog();
        return result;
    }

    /// <summary>五档图标配色：Info/Query=品牌蓝、Error=红、Warn=琥珀、Sorry=深灰蓝（与 Error 区分的「道歉」档）。</summary>
    private static Brush Accent(MsgBoxKind kind) => kind switch
    {
        MsgBoxKind.Error => (Brush)System.Windows.Application.Current.FindResource("BrushDanger"),
        MsgBoxKind.Warn => (Brush)System.Windows.Application.Current.FindResource("BrushWarn"),
        MsgBoxKind.Sorry => new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63)),
        _ => (Brush)System.Windows.Application.Current.FindResource("BrushPrimary"),
    };

    /// <summary>32×32 圆形图标 + 白色符号（i / × / ! / ‖(双叹) / ?），与五档标题一一对应。</summary>
    private static UIElement MakeIcon(MsgBoxKind kind)
    {
        var g = new Grid { Width = 32, Height = 32, VerticalAlignment = VerticalAlignment.Top };
        g.Children.Add(new Ellipse { Width = 32, Height = 32, Fill = Accent(kind) });

        g.Children.Add(kind switch
        {
            MsgBoxKind.Info => new StackPanel
            {
                Orientation = Orientation.Vertical,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Ellipse { Width = 3.6, Height = 3.6, Fill = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center },
                    new Rectangle { Width = 3.6, Height = 10, Fill = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2.5, 0, 0), RadiusX = 1.5, RadiusY = 1.5 },
                },
            },
            MsgBoxKind.Error => new Grid
            {
                Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new Line { X1 = 1, Y1 = 1, X2 = 13, Y2 = 13, Stroke = Brushes.White, StrokeThickness = 2.4, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round },
                    new Line { X1 = 13, Y1 = 1, X2 = 1, Y2 = 13, Stroke = Brushes.White, StrokeThickness = 2.4, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round },
                },
            },
            MsgBoxKind.Warn => new StackPanel
            {
                Orientation = Orientation.Vertical,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Rectangle { Width = 4, Height = 11, Fill = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, RadiusX = 2, RadiusY = 2 },
                    new Ellipse { Width = 4, Height = 4, Fill = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2.5, 0, 0) },
                },
            },
            MsgBoxKind.Sorry => new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Rectangle { Width = 2.6, Height = 12, Fill = Brushes.White, RadiusX = 1.2, RadiusY = 1.2, Margin = new Thickness(0, 0, 3.4, 0) },
                    new Rectangle { Width = 2.6, Height = 12, Fill = Brushes.White, RadiusX = 1.2, RadiusY = 1.2 },
                },
            },
            _ => new TextBlock
            {
                Text = "?",
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                FontSize = 18,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            },
        });
        return g;
    }
}
