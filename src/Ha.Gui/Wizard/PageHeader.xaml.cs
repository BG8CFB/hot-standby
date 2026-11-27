using System.Windows;
using System.Windows.Controls;

namespace Ha.Gui.Wizard;

/// <summary>向导步骤页的页头：标题（24px）与说明（13px，最多两行，由各步控制文案长度）。</summary>
public partial class PageHeader : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(PageHeader), new FrameworkPropertyMetadata("", OnTextChanged));

    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(PageHeader), new FrameworkPropertyMetadata("", OnTextChanged));

    public PageHeader()
    {
        InitializeComponent();
    }

    /// <summary>步骤标题，例如「选择用来做心跳的网卡」。</summary>
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    /// <summary>一两句说明；空串时收起说明行。</summary>
    public string Description { get => (string)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((PageHeader)d).Apply();

    private void Apply()
    {
        if (TitleText is null) return; // 构造期 XAML 里的初值先于 InitializeComponent 到达
        TitleText.Text = Title;
        DescriptionText.Text = Description;
        DescriptionText.Visibility = string.IsNullOrEmpty(Description) ? Visibility.Collapsed : Visibility.Visible;
    }
}
