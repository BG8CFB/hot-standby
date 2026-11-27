using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Ha.Gui.Dialogs;

namespace Ha.Gui.Tests;

/// <summary>
/// 消息框（规格 2/2 §5.10、§7.1、§7.2）：文字折行与宽度自适应、四档图标、初始焦点在安全一侧、
/// 危险确认的勾选 + 确认词门槛、每个窗口最多一个主色实心按钮。不弹模态框：直接构造窗口后离屏显示再检查。
/// </summary>
public class MessageBoxExTests
{
    private const string LongSentence =
        "确定要清除本机的全部集群配置吗？此操作会立即停止集群引擎并释放虚拟地址，同时清空本机的节点信息、心跳网络参数、虚拟地址绑定、全部同步任务与受控服务列表，清除之后必须重新运行配置向导才能再次保护业务，已经同步的业务数据不会受到影响。";

    /// <summary>在 STA 线程上构造消息框窗口、离屏显示并跑完布局，交给检查函数后关闭。</summary>
    private static T Show<T>(Func<MessageBoxExWindow> factory, Func<MessageBoxExWindow, T> check)
    {
        return StaContext.Invoke(() =>
        {
            var win = factory();
            OffScreen(win);
            win.Show();
            StaContext.Pump();
            win.UpdateLayout();
            var result = check(win);
            win.Close();
            StaContext.Pump();
            return result;
        });
    }

    private static void OffScreen(Window win)
    {
        win.WindowStartupLocation = WindowStartupLocation.Manual;
        win.Left = -20000;
        win.Top = -20000;
        win.ShowInTaskbar = false;
        win.ShowActivated = false;
    }

    [Fact]
    public void 八十个汉字的单句完整折行显示且窗口随之增高()
    {
        Assert.True(LongSentence.Length >= 80, "样例应不少于 80 个汉字");
        var longBox = Show(() => new MessageBoxExWindow(MsgBoxOptions.Notice("清除配置", LongSentence)), win =>
            (win.InstructionText!.ActualWidth, win.ActualWidth, win.InstructionText.ActualHeight, win.ActualHeight));
        var singleHeight = Show(() => new MessageBoxExWindow(MsgBoxOptions.Notice("清除配置", "确定吗？")), win => win.ActualHeight);
        var (instructionWidth, windowWidth, instructionHeight, windowHeight) = longBox;

        Assert.True(instructionWidth <= windowWidth - 40, $"正文宽度 {instructionWidth} 超出窗口内宽 {windowWidth}");
        Assert.True(windowWidth <= 560, $"窗口宽度 {windowWidth} 超过上限 560");
        Assert.True(windowWidth >= 360, $"窗口宽度 {windowWidth} 低于下限 360");
        Assert.True(instructionHeight > 28, $"正文没有折行（高度 {instructionHeight}）");
        Assert.True(windowHeight > singleHeight + 40, $"窗口没有随折行增高（{windowHeight} 对单句 {singleHeight}）");
    }

    [Fact]
    public void 短句时宽度随内容收缩到下限()
    {
        var width = Show(() => new MessageBoxExWindow(MsgBoxOptions.Notice("提示", "已保存。")), win => win.ActualWidth);
        Assert.Equal(360, width, 0.5);   // MinWidth：内容短时不拉满 560
    }

    [Theory]
    [InlineData(MsgBoxTone.Info)]
    [InlineData(MsgBoxTone.Success)]
    [InlineData(MsgBoxTone.Warning)]
    [InlineData(MsgBoxTone.Error)]
    public void 每种档位最多一个主色实心按钮(MsgBoxTone tone)
    {
        var primary = Show(() => new MessageBoxExWindow(MsgBoxOptions.Notice("提示", "内容。", okText: "知道了", tone: tone)), Tree.PrimarySolidButtonCount);
        Assert.InRange(primary, 0, 1);
    }

    [Fact]
    public void 主指令与补充说明分成两段并留出间距()
    {
        var (instruction, supplement, gap, texts) = Show(
            () => new MessageBoxExWindow(new MsgBoxOptions("切换", "确定要切换到另一台服务器吗？")
            {
                Supplement = "虚拟 IP 会转移到另一台服务器。业务会中断 3 到 10 秒。",
                Tone = MsgBoxTone.Warning,
                Buttons = new[]
                {
                    new MsgBoxButton("取消", false, MsgBoxButtonStyle.Secondary) { IsCancel = true },
                    new MsgBoxButton("切换", true, MsgBoxButtonStyle.Primary),
                },
            }),
            win =>
            {
                var blocks = Tree.Of<TextBlock>(win).ToList();
                var i = blocks.First(b => b.FontSize == 14);
                var s = blocks.First(b => b.Text.StartsWith("虚拟 IP"));
                return (i.Text, s.Text, s.Margin.Top, Tree.Texts(win));
            });
        Assert.Equal("确定要切换到另一台服务器吗？", instruction);
        Assert.StartsWith("虚拟 IP", supplement);
        Assert.Equal(8, gap);
        Assert.Contains(texts, t => t == "取消");
    }

    [Fact]
    public void 警告确认的初始焦点在取消()
    {
        var (focused, affirmIsDefault) = Show(
            () => new MessageBoxExWindow(MsgBoxOptions.Warning("切换", "确定要切换到另一台服务器吗？", "会中断几秒。", "切换")),
            win => (FocusedText(), win.AffirmButton!.IsDefault));
        Assert.Equal("取消", focused);
        Assert.False(affirmIsDefault);   // 破坏性操作不把回车交给肯定按钮
    }

    [Fact]
    public void 危险确认的初始焦点在取消()
    {
        var danger = new DangerConfirm("强制接管", "确认另一台服务器已经关机。", "强制接管", "仍要强制接管")
        {
            Consequences = new[] { "本机立即成为主节点", "跳过数据检查" },
        };
        var focused = Show(() => new MessageBoxExWindow(danger), _ => FocusedText());
        Assert.Equal("取消", focused);
    }

    [Fact]
    public void 旧入口的是否询问初始焦点在否()
    {
        var focused = Show(
            () => new MessageBoxExWindow(new MsgBoxOptions("退出向导", "是否退出向导？")
            {
                Tone = MsgBoxTone.Warning,
                Buttons = new[]
                {
                    new MsgBoxButton("否", false, MsgBoxButtonStyle.Secondary) { IsCancel = true },
                    new MsgBoxButton("是", true, MsgBoxButtonStyle.Primary),
                },
            }),
            _ => FocusedText());
        Assert.Equal("否", focused);
    }

    [Fact]
    public void 单按钮结果告知回车即关闭()
    {
        var isDefault = Show(() => new MessageBoxExWindow(MsgBoxOptions.Notice("提示", "已保存。")), win => win.AffirmButton!.IsDefault);
        Assert.True(isDefault);
    }

    [Fact]
    public void 危险确认不勾选不输入确认词不能执行()
    {
        var danger = new DangerConfirm("清除配置", "确定要清除本机的集群配置吗？", "清除", "仍要清除")
        {
            Consequences = new[] { "集群引擎停止", "配置全部清空" },
            Irreversible = "配置无法恢复。",
        };
        var (initially, afterCheckOnly, afterWrongWord, afterRightWord, reason1, reason2, reasons) = Show(() => new MessageBoxExWindow(danger), win =>
        {
            var gate1 = win.AffirmButton!.IsEnabled;
            var r1 = GateReasons(win, danger.ConfirmWord);
            win.AcknowledgeBox!.IsChecked = true;
            var gate2 = win.AffirmButton.IsEnabled;
            var r2 = GateReasons(win, danger.ConfirmWord);
            win.ConfirmWordBox!.Text = "清除配置";
            var gate3 = win.AffirmButton.IsEnabled;
            win.ConfirmWordBox.Text = "清除";
            var gate4 = win.AffirmButton.IsEnabled;
            return (gate1, gate2, gate3, gate4, r1, r2, GateReasons(win, danger.ConfirmWord));
        });

        Assert.False(initially);
        Assert.False(afterCheckOnly);
        Assert.False(afterWrongWord);
        Assert.True(afterRightWord);
        Assert.Contains(reason1, t => t.Contains("勾选"));
        Assert.Contains(reason2, t => t.Contains("清除"));
        Assert.DoesNotContain(reasons, t => t.Contains("请先") || t.Contains("请输入"));   // 门槛都满足后原因消失
    }

    [Fact]
    public void 危险确认的肯定按钮是红色实心且结构完整()
    {
        var danger = new DangerConfirm("完全重新同步", "用本机数据覆盖另一台服务器，确定继续吗？", "重新同步", "仍要重新同步")
        {
            Consequences = new[] { "对端数据被全部替换", "多出的数据会丢失" },
            Irreversible = "被覆盖的数据无法恢复。",
        };
        var (texts, dangerSolid) = Show(() => new MessageBoxExWindow(danger), win =>
        {
            var red = Tree.Of<Button>(win).Count(b => b.Background is System.Windows.Media.SolidColorBrush brush && brush.Color == (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#DC2626"));
            return (Tree.Texts(win), red);
        });
        Assert.Contains("用本机数据覆盖另一台服务器，确定继续吗？", texts);
        Assert.Contains("• 对端数据被全部替换", texts);
        Assert.Contains("被覆盖的数据无法恢复。", texts);
        Assert.Contains("我已了解上述后果", texts);
        Assert.Contains("请输入“重新同步”以继续", texts);
        Assert.Contains("仍要重新同步", texts);
        Assert.Contains(texts, t => t == "取消");
        Assert.Equal(1, dangerSolid);
        Assert.True(texts.Count(t => t == "取消") == 1);
    }

    [Fact]
    public void 详细信息默认折叠且原文不出现在正文()
    {
        var detail = "System.IO.IOException: 拒绝访问。(异常来自 HRESULT:0x80070005)\r\n   at Ha.Net.ControlClient.CoreAsync()";
        var (expanded, bodyHasDetail, hasFold) = Show(
            () => new MessageBoxExWindow(MsgBoxOptions.Failure("保存配置", "配置没有保存：无法写入配置文件。", "请以管理员身份运行后重试。", detail)),
            win =>
            {
                var fold = Tree.Of<Expander>(win).ToList();
                return (fold.Any(e => e.IsExpanded), Tree.Of<TextBlock>(win).Any(t => t.Text.Contains("HRESULT")), fold.Count);
            });
        Assert.False(expanded);
        Assert.False(bodyHasDetail);
        Assert.Equal(1, hasFold);
    }

    [Fact]
    public void 失败提示的按钮是关闭_可加重试()
    {
        var plain = Show(() => new MessageBoxExWindow(MsgBoxOptions.Failure("保存配置", "没有保存。")),
            win => string.Join("|", Tree.Of<Button>(win).Select(b => b.Content)));
        Assert.Equal("关闭", plain);

        var retry = Show(() => new MessageBoxExWindow(MsgBoxOptions.Failure("保存配置", "没有保存。", offerRetry: true)),
            win => string.Join("|", Tree.Of<Button>(win).Select(b => b.Content)));
        Assert.Equal("关闭|重试", retry);
    }

    private static string? FocusedText() => Keyboard.FocusedElement is Button b ? b.Content as string : null;

    /// <summary>按钮行里「为什么还不可点」的原因文字（区别于「请输入“X”以继续」这个固定标签）。</summary>
    private static List<string> GateReasons(DependencyObject root, string word) =>
        Tree.Of<TextBlock>(root).Select(t => t.Text)
            .Where(t => t == "请先勾选确认" || t == $"请输入“{word}”").ToList();
}
