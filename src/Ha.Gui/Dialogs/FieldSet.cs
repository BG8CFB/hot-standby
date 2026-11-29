using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Ha.Gui.Controls;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 一组「字段标识 → 输入框 + 行内校验提示」的对应关系（规格 2/2 §7.3）。表单把每个字段登记进来，
/// 校验结果按标识显示到对应输入框的下方；没出错的字段一并清掉，修正后立即消失。
/// </summary>
public sealed class FieldSet
{
    private readonly Dictionary<string, (Control Box, ValidationHint Hint)> _fields = new(StringComparer.Ordinal);
    private readonly Dictionary<DependencyObject, string> _keys = new();

    public IReadOnlyCollection<string> Keys => _fields.Keys;

    public void Map(string key, Control box, ValidationHint hint)
    {
        _fields[key] = (box, hint);
        _keys[box] = key;
    }

    public string? KeyOf(DependencyObject? control) => control is not null && _keys.TryGetValue(control, out var key) ? key : null;

    public Control? BoxOf(string key) => _fields.TryGetValue(key, out var field) ? field.Box : null;

    public string ErrorOf(string key) => _fields.TryGetValue(key, out var field) ? field.Hint.Error : "";

    public void ShowFieldError(string key, string? message)
    {
        if (_fields.TryGetValue(key, out var field)) field.Hint.Error = message ?? "";
    }

    /// <summary>有错的字段显示，其余字段清掉。</summary>
    public void ShowErrors(IEnumerable<FieldError> errors)
    {
        var byKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var error in errors) byKey[error.Key] = error.Message;
        foreach (var pair in _fields) pair.Value.Hint.Error = byKey.TryGetValue(pair.Key, out var message) ? message : "";
    }

    public void ClearErrors() => ShowErrors(Array.Empty<FieldError>());

    /// <summary>当前显示在字段下面的错误。</summary>
    public IReadOnlyList<FieldError> VisibleErrors =>
        _fields.Where(pair => pair.Value.Hint.Error.Length > 0).Select(pair => new FieldError(pair.Key, pair.Value.Hint.Error)).ToList();

    public bool HasVisibleErrors => _fields.Values.Any(f => f.Hint.Error.Length > 0);

    /// <summary>把焦点移到第一个出错字段并滚动到可见；返回是否找到了字段。</summary>
    public bool FocusFirst(IEnumerable<FieldError> errors)
    {
        var key = errors.Select(e => e.Key).FirstOrDefault(_fields.ContainsKey);
        if (key is null) return false;
        Focus(key);
        return true;
    }

    public void Focus(string key)
    {
        if (!_fields.TryGetValue(key, out var field)) return;
        field.Box.BringIntoView();
        if (field.Box is NumberBox number) number.FocusEdit();
        else field.Box.Focus();
    }

    /// <summary>键盘焦点落在哪个字段上（数字输入框的焦点在它内部的输入框上，向上找到对应的字段）。</summary>
    public string? FocusedKey
    {
        get
        {
            for (var focused = Keyboard.FocusedElement as DependencyObject; focused is not null;
                 focused = focused is Visual ? VisualTreeHelper.GetParent(focused) : LogicalTreeHelper.GetParent(focused))
            {
                if (_keys.TryGetValue(focused, out var key)) return key;
            }
            return null;
        }
    }

    /// <summary>按 XAML 声明顺序枚举逻辑子元素（窗口还没显示、可视化树没建时也能用）。</summary>
    public static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is not DependencyObject dependency) continue;
            yield return dependency;
            foreach (var nested in LogicalDescendants(dependency)) yield return nested;
        }
    }
}
