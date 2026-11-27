using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Ha.Gui.Services;

namespace Ha.Gui.Controls;

/// <summary>告警条的数据：标题 + 最多三条告警 + 告警总数。</summary>
public sealed class AlertBarModel
{
    public AlertBarModel(string title, StatusTone tone, StatusGlyph glyph, IReadOnlyList<AlertItem> items, int totalCount)
    {
        Title = title;
        Tone = tone;
        Glyph = glyph;
        Items = items;
        TotalCount = totalCount;
    }

    public string Title { get; }
    public StatusTone Tone { get; }
    public StatusGlyph Glyph { get; }
    /// <summary>要逐条列出的告警（已按严重度排好，最多 3 条）。</summary>
    public IReadOnlyList<AlertItem> Items { get; }
    /// <summary>告警总数（含没列出的），用于「还有 n 项」。</summary>
    public int TotalCount { get; }

    /// <summary>没列出的条数。</summary>
    public int Hidden => Math.Max(0, TotalCount - Items.Count);
}

/// <summary>告警条上的一个动作按钮（命令与命令栏 / 右键菜单共用同一个对象）。</summary>
public sealed record AlertActionSpec(string Text, ICommand Command, object? CommandParameter, bool Dangerous);

/// <summary>
/// 告警条（规格 1/2 §3.1、规格 2/2 §6.1）：命令栏下方整宽一条，高 48，每多列一条告警高 20。
/// 文案三段：「发生了什么 · 系统正在做什么 · 你可以做什么」，底色随最高严重度，并同时有图标与文字。
/// 用法：alertBar.Show(model, actions)；没有告警时 Show(null) 收起。
/// </summary>
public sealed class AlertBar : Border
{
    private const double RowHeight = 20;
    private const double BaseHeight = 48;

    private readonly StatusIcon _icon = new() { Diameter = 20, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 0) };
    private readonly TextBlock _title = new()
    {
        FontSize = Tokens.FontEmphasis,
        FontWeight = FontWeights.SemiBold,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(8, 0, 16, 0),
    };
    private readonly StackPanel _lines = new() { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Top };
    private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
    private readonly Grid _layout = new();

    public AlertBar()
    {
        BorderBrush = StaticBrushes.Line;
        BorderThickness = new Thickness(0, 0, 0, 1);
        Padding = new Thickness(16, 10, 16, 10);
        Visibility = Visibility.Collapsed;
        SnapsToDevicePixels = true;

        _layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _layout.Children.Add(_icon);
        Grid.SetColumn(_title, 1);
        _layout.Children.Add(_title);
        // 第一条告警（最严重）与标题、按钮同行；其余条目各占一行
        Grid.SetColumn(_lines, 2);
        _layout.Children.Add(_lines);
        Grid.SetColumn(_actions, 3);
        _layout.Children.Add(_actions);
        Child = _layout;
    }

    /// <summary>显示告警条；model=null 收起。</summary>
    public void Show(AlertBarModel? model, IReadOnlyList<AlertActionSpec>? actions = null)
    {
        _lines.Children.Clear();
        _actions.Children.Clear();
        var hasActions = actions is { Count: > 0 };
        if (model is null || (model.Items.Count == 0 && !hasActions))
        {
            Visibility = Visibility.Collapsed;
            return;
        }

        Background = model.Tone switch
        {
            StatusTone.Danger => StaticBrushes.DangerLight,
            StatusTone.Warning => StaticBrushes.WarnLight,
            StatusTone.Maintenance => StaticBrushes.MaintenanceLight,
            _ => StaticBrushes.PrimaryLight,
        };
        _icon.Tone = model.Tone;
        _icon.Glyph = model.Glyph;
        _title.Text = model.Title;
        _title.Foreground = model.Tone switch
        {
            StatusTone.Danger => StaticBrushes.DangerText,
            StatusTone.Warning => StaticBrushes.WarningText,
            StatusTone.Maintenance => StaticBrushes.MaintenanceText,
            _ => StaticBrushes.Text,
        };

        // 第一行与标题、按钮同高（28），其余行 20
        var first = true;
        foreach (var item in model.Items)
        {
            _lines.Children.Add(AlertLine(item.Text, first));
            first = false;
        }
        if (model.Hidden > 0)
            _lines.Children.Add(AlertLine($"还有 {model.Hidden} 项，详见「事件」", first, muted: true));

        if (hasActions)
        {
            foreach (var a in actions!)
            {
                var b = new CommandButton
                {
                    Content = a.Text,
                    Height = 28,
                    MinWidth = 0,
                    FontSize = Tokens.FontBody,
                    Padding = new Thickness(12, 0, 12, 0),
                    Margin = new Thickness(8, 0, 0, 0),
                    Command = a.Command,
                    CommandParameter = a.CommandParameter,
                };
                b.SetResourceReference(StyleProperty, a.Dangerous ? "BtnDanger" : "BtnSecondary");
                _actions.Children.Add(b);
            }
        }

        var rows = Math.Max(1, _lines.Children.Count);
        Height = BaseHeight + (rows - 1) * RowHeight;
        Visibility = Visibility.Visible;
    }

    private static TextBlock AlertLine(string text, bool first, bool muted = false) => new()
    {
        FontSize = muted ? Tokens.FontCaption : Tokens.FontBody,
        Foreground = muted ? StaticBrushes.TextSecondary : StaticBrushes.Text,
        TextTrimming = TextTrimming.CharacterEllipsis,
        Height = first ? 28 : RowHeight,
        VerticalAlignment = VerticalAlignment.Center,
        Text = text,
        ToolTip = text,
    };
}
