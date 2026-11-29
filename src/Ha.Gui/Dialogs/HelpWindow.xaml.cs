using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>
/// 帮助（规格 2/2 §5.9）。非模态：看帮助的同时可以操作控制台。内容取自 HelpContent（数据与排版分开，
/// 测试据内容核对帮助不含失实的说法）。
/// </summary>
public partial class HelpWindow : Window
{
    public HelpWindow()
    {
        InitializeComponent();
        Topics.ItemsSource = HelpContent.Topics;
        Topics.SelectedIndex = 0;
        DialogSizing.FitToWorkArea(this);
    }

    /// <summary>当前显示的主题标题。</summary>
    internal string CurrentTopic => (Topics.SelectedItem as HelpTopic)?.Title ?? "";

    private void Topics_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || Body is null) return;
        if (Topics.SelectedItem is HelpTopic topic) Render(topic);
    }

    /// <summary>把一个主题的内容排成段落：标题、正文、列表、术语表。</summary>
    internal static void Render(StackPanel body, HelpTopic topic)
    {
        body.Children.Clear();
        body.Children.Add(new TextBlock { Text = topic.Title, Style = (Style)body.FindResource("TextTitle"), Margin = new Thickness(0, 0, 0, 12) });
        foreach (var block in topic.Blocks)
        {
            switch (block)
            {
                case HelpHeading heading:
                    body.Children.Add(new TextBlock
                    {
                        Text = heading.Text, FontSize = Tokens.FontPageTitle, FontWeight = FontWeights.Bold, Foreground = StaticBrushes.Text,
                        Margin = new Thickness(0, 16, 0, 6),
                    });
                    break;
                case HelpParagraph paragraph:
                    body.Children.Add(new TextBlock
                    {
                        Text = paragraph.Text, FontSize = Tokens.FontBody, Foreground = StaticBrushes.Text, TextWrapping = TextWrapping.Wrap, LineHeight = 22, Margin = new Thickness(0, 2, 0, 2),
                    });
                    break;
                case HelpList list:
                    foreach (var item in list.Items)
                        body.Children.Add(new TextBlock
                        {
                            Text = "• " + item, FontSize = Tokens.FontBody, Foreground = StaticBrushes.Text, TextWrapping = TextWrapping.Wrap,
                            LineHeight = 22, Margin = new Thickness(12, 2, 0, 2),
                        });
                    break;
                case HelpTerms terms:
                    foreach (var (term, meaning) in terms.Rows)
                    {
                        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 22, Margin = new Thickness(0, 3, 0, 3) };
                        text.Inlines.Add(new Run(term) { FontWeight = FontWeights.SemiBold, Foreground = StaticBrushes.Text });
                        text.Inlines.Add(new Run("：" + meaning) { Foreground = StaticBrushes.Text });
                        body.Children.Add(text);
                    }
                    break;
            }
        }
    }

    private void Render(HelpTopic topic) => Render(Body, topic);

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
