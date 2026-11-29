using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Core.Support;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;

namespace Ha.Gui.Settings;

/// <summary>
/// 设置页里承载真正表单的分组（规格 2/2 §5.2）的共同部分：字段登记与行内校验、「有未应用的修改」的跟踪、
/// 经保存通道应用。每个分组只管自己那一组配置字段：应用时以最新的配置为基底、只覆盖本组的字段，
/// 别处（另一台服务器同步来的）改动不会被它冲掉。
/// </summary>
public abstract class SettingsForm : UserControl
{
    private bool _loading;
    private bool _busy;

    protected SettingsForm(IShell shell)
    {
        Shell = shell;
    }

    protected IShell Shell { get; }

    /// <summary>本分组的字段：标识 = 配置路径，服务端的字段级原因按同名对应回来。</summary>
    protected FieldSet Fields { get; } = new();

    /// <summary>用户改过、还没有应用的输入。</summary>
    public bool Dirty { get; private set; }

    /// <summary>保存进行中：入口不可再点。</summary>
    public bool Busy => _busy;

    /// <summary>这份表单载入时所依据的配置修订号；-1 = 还没有载入过。</summary>
    public long LoadedRevision { get; private set; } = -1;

    /// <summary>服务端拒绝、但对应不到具体字段的原因（显示在表单顶部）。</summary>
    public string? TopError { get; private set; }

    /// <summary>最近一次应用成功后的结论，取自保存流程（「已保存并生效」「已保存，集群已重新加载」「要重启服务才完全生效」…）。</summary>
    public string? LastSummary { get; private set; }

    /// <summary>脏 / 忙 / 顶部错误状态变化：页面据此刷新「应用」一行。</summary>
    public event EventHandler? StateChanged;

    protected CancellationToken Token => Shell.OwnerWindow is ILifetimeSource source ? source.Lifetime : CancellationToken.None;

    /// <summary>字段登记完、初值填好之后调用：之后用户在任何输入框上的改动都算「有未应用的修改」。</summary>
    protected void TrackChanges()
    {
        foreach (var element in FieldSet.LogicalDescendants(this))
        {
            switch (element)
            {
                case TextBox box:
                    box.TextChanged += (_, _) => Edited(box);
                    break;
                case NumberBox number:
                    number.ValueChanged += (_, _) => Edited(number);
                    break;
                case ToggleButton toggle:
                    toggle.Checked += (_, _) => Edited(toggle);
                    toggle.Unchecked += (_, _) => Edited(toggle);
                    break;
                case ComboBox combo:
                    combo.SelectionChanged += (_, _) => Edited(combo);
                    break;
            }
        }
    }

    /// <summary>不经输入框的改动（列表的上移下移、行内编辑器保存）手动标记。</summary>
    protected void MarkDirty()
    {
        if (_loading) return;
        Dirty = true;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Edited(DependencyObject control)
    {
        if (_loading) return;
        // 这个字段之前报了错、现在没问题就立即消掉
        var key = Fields.KeyOf(control);
        if (key is not null && Fields.ErrorOf(key).Length > 0)
            Fields.ShowFieldError(key, Validate().FirstOrDefault(e => e.Key == key)?.Message);
        MarkDirty();
    }

    protected void BeginLoad() => _loading = true;

    /// <summary>应用成功之后由派生表单调用：清掉「有未应用的修改」并记下结论。</summary>
    /// <summary>当前显示在字段下面的错误。</summary>
    internal IReadOnlyList<FieldError> VisibleErrors => Fields.VisibleErrors;

    /// <summary>键盘焦点落在哪个字段上（测试用：提交时焦点要落在第一个出错的字段）。</summary>
    internal string? FocusedField => Fields.FocusedKey;

    protected void MarkApplied(string? summary)
    {
        Dirty = false;
        LastSummary = summary;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>只改了状态文字、没有改输入的时候通知页面刷新底部一行。</summary>
    protected void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>程序自己改输入框的值（如下拉清单异步到达后重填）：不计为用户的修改。</summary>
    protected void SuppressTracking(Action action)
    {
        var was = _loading;
        _loading = true;
        try { action(); }
        finally { _loading = was; }
    }

    protected void EndLoad(ClusterConfig cfg)
    {
        _loading = false;
        Dirty = false;
        LastSummary = null;
        LoadedRevision = cfg.ConfigRevision;
        Fields.ClearErrors();
        TopError = null;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public abstract void LoadFrom(ClusterConfig cfg);

    /// <summary>把本分组的字段写进配置；其余字段原样不动。</summary>
    public abstract void ApplyTo(ClusterConfig cfg);

    public abstract List<FieldError> Validate();

    /// <summary>表单里的值与配置里的是否一致（打开期间别处更新过配置时判断要不要重新载入）。</summary>
    public virtual bool SameAs(ClusterConfig cfg) => true;

    /// <summary>应用前的收尾：行内编辑器还开着就先把它收进来；返回 false = 有错，不能应用。</summary>
    protected virtual bool PrepareApply() => true;

    public void ShowTopError(string? text)
    {
        TopError = string.IsNullOrEmpty(text) ? null : text;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>把服务端的字段级原因显示到字段下面，返回对应不上的（由页面显示在顶部）。</summary>
    public virtual List<FieldError> ShowErrors(IEnumerable<FieldErrorDto> errors)
    {
        var (mapped, unmapped) = FieldPathMapper.MapToKeys(errors, Fields.Keys);
        Fields.ShowErrors(mapped);
        return unmapped;
    }

    /// <summary>每轮刷新时更新只读的实时信息（如受控服务的当前状态）。</summary>
    public virtual void OnLiveUpdate(ClusterViewState view)
    {
    }

    /// <summary>
    /// 应用：先做格式校验（有错显示到字段并聚焦第一个），再以 latest 为基底写入本组字段并经保存通道提交。
    /// save 由页面提供（统一的保存流程）。返回是否已保存。
    /// </summary>
    public virtual async Task<bool> ApplyAsync(ClusterConfig latest, Func<ClusterConfig, long?, Task<FormSaveResult>> save)
    {
        if (_busy) return false;
        ShowTopError(null);
        if (!PrepareApply()) return false;
        var errors = Validate();
        Fields.ShowErrors(errors);
        if (errors.Count > 0)
        {
            Fields.FocusFirst(errors);
            return false;
        }

        var focusFirstError = false;
        SetBusy(true);
        try
        {
            ApplyTo(latest);
            var result = await save(latest, latest.ConfigRevision);
            if (result.Rejected)
            {
                var unmapped = ShowErrors(result.Errors);
                if (unmapped.Count == 0 && result.Errors.Count == 0 && !string.IsNullOrEmpty(result.Error))
                    unmapped.Add(new FieldError("", result.Error));
                if (unmapped.Count > 0) ShowTopError("配置没有保存：" + string.Join("；", unmapped.Select(u => u.Message)));
                focusFirstError = Fields.HasVisibleErrors;
                return false;
            }
            if (!result.Saved) return false;
            // 以落盘的配置为准重新载入（修订号已推进）；结论在重新载入之后再记下
            LoadFrom(ConfigStore.TryLoad() ?? latest);
            LastSummary = result.Summary;
            RaiseStateChanged();
            return true;
        }
        finally
        {
            SetBusy(false);
            // 表单在保存期间整体不可用，那时设不了焦点：解除忙碌之后再落到第一个出错的字段
            if (focusFirstError) Fields.FocusFirst(Fields.VisibleErrors);
        }
    }

    protected void SetBusy(bool busy)
    {
        _busy = busy;
        IsEnabled = !busy;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>保存流程之外出了异常：页面据此把表单从忙碌状态里放出来。</summary>
    internal void FinishBusy() => SetBusy(false);
}
