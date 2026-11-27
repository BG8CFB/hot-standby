using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ha.Gui.Services;

namespace Ha.Gui.Controls;

/// <summary>步骤 / 进度列表里单步的状态（规格 1/2 §4.1 ⑦：○ 等待 / ◌ 进行中 / ✓ 完成 / ✕ 失败）。</summary>
public enum StepState
{
    Waiting,
    Running,
    Done,
    Failed,
    /// <summary>条件不满足而跳过（如实说明，不冒充完成）。</summary>
    Skipped,
}

/// <summary>
/// 步骤列表 / 进度列表：向导、恢复配置、切换等长操作逐行显示「状态图标 + 步骤名 + 状态文字」。
/// 行高 28；状态同时有图标和文字，不只靠颜色。长操作开始前 SetSteps 列出全部步骤，
/// 过程中 SetState 逐步推进；Reset 回到全部「等待」。
/// 用法：var list = new StepList(); list.SetSteps("保存配置", "应用到后台服务", "启动集群引擎"); list.SetState(0, StepState.Done, "已保存");
/// </summary>
public sealed class StepList : StackPanel
{
    private sealed class Row
    {
        public StatusIcon Icon = new() { Diameter = 16, VerticalAlignment = VerticalAlignment.Center };
        public TextBlock Title = new() { FontSize = Tokens.FontBody, VerticalAlignment = VerticalAlignment.Center };
        public TextBlock Detail = new() { FontSize = Tokens.FontCaption, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    }

    private readonly List<Row> _rows = new();

    public StepList()
    {
        Orientation = Orientation.Vertical;
    }

    /// <summary>列出全部步骤，状态全部为「等待」。</summary>
    public void SetSteps(params string[] titles) => SetSteps((IReadOnlyList<string>)titles);

    public void SetSteps(IReadOnlyList<string> titles)
    {
        Children.Clear();
        _rows.Clear();
        foreach (var title in titles)
        {
            var row = new Row();
            row.Title.Text = title;
            var grid = new Grid { Height = Tokens.ListRowHeight, Margin = new Thickness(0, 2, 0, 2) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Icon.Margin = new Thickness(0, 0, 8, 0);
            grid.Children.Add(row.Icon);
            Grid.SetColumn(row.Title, 1);
            grid.Children.Add(row.Title);
            Grid.SetColumn(row.Detail, 2);
            grid.Children.Add(row.Detail);
            Children.Add(grid);
            _rows.Add(row);
        }
        RefreshAll();
    }

    /// <summary>更新某一步的状态与状态文字（如「已保存」「保存失败：…」）。</summary>
    public void SetState(int index, StepState state, string? detail = null)
    {
        if (index < 0 || index >= _rows.Count) return;
        var row = _rows[index];
        row.Detail.Text = detail ?? DefaultDetail(state);
        row.Detail.Foreground = state == StepState.Failed ? StaticBrushes.DangerText
            : state == StepState.Running ? StaticBrushes.Text
            : StaticBrushes.TextSecondary;
        switch (state)
        {
            case StepState.Running: row.Icon.Tone = StatusTone.Primary; row.Icon.Glyph = StatusGlyph.Spin; break;
            case StepState.Done: row.Icon.Tone = StatusTone.Success; row.Icon.Glyph = StatusGlyph.Check; break;
            case StepState.Failed: row.Icon.Tone = StatusTone.Danger; row.Icon.Glyph = StatusGlyph.Close; break;
            case StepState.Skipped: row.Icon.Tone = StatusTone.Muted; row.Icon.Glyph = StatusGlyph.None; break;
            default: row.Icon.Tone = StatusTone.Muted; row.Icon.Glyph = StatusGlyph.Circle; break;
        }
    }

    /// <summary>全部回到「等待」。</summary>
    public void Reset()
    {
        for (var i = 0; i < _rows.Count; i++) SetState(i, StepState.Waiting);
    }

    private void RefreshAll()
    {
        for (var i = 0; i < _rows.Count; i++) SetState(i, StepState.Waiting);
    }

    private static string DefaultDetail(StepState state) => state switch
    {
        StepState.Running => "进行中…",
        StepState.Done => "完成",
        StepState.Failed => "失败",
        StepState.Skipped => "已跳过",
        _ => "等待",
    };
}
