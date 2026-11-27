using System.Windows;

namespace Ha.Gui.Controls;

/// <summary>
/// 导航栏的「图标栏」开关（可沿元素树继承）：窗口宽度不到 1100 时主窗口把它设为 true，
/// 导航项的模板据此收起文字、只留图标，名称进工具提示（规格 1/2 §3.3 断点规则）。
/// </summary>
public static class NavRail
{
    // OwnerType 必须是本类：模板触发器里的 ctl:NavRail.IsRail 在封存模板时按「NavRail + IsRail」反查依赖属性
    public static readonly DependencyProperty IsRailProperty = DependencyProperty.RegisterAttached(
        "IsRail", typeof(bool), typeof(NavRail),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetIsRail(DependencyObject o) => (bool)o.GetValue(IsRailProperty);

    public static void SetIsRail(DependencyObject o, bool value) => o.SetValue(IsRailProperty, value);
}
