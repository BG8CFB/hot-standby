using System.IO;
using System.Windows;
using System.Windows.Controls;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Gui.Controls;
using Ha.Gui.Dialogs;
using Ha.Gui.Services;
using Ha.Gui.Wizard;
using Ha.Core.Support;

using static Ha.Gui.Tests.WizardThread;

namespace Ha.Gui.Tests;

/// <summary>配对码窗口的测试场景：隔离的配置目录（导出要读本机配置）与假的管道通道。</summary>
internal sealed class PairScenario : IDisposable
{
    public string ConfigDir { get; } = Path.Combine(Path.GetTempPath(), "hotha-gui-b-pair-" + Guid.NewGuid().ToString("N")[..8]);
    public FakeControlService Service { get; } = new();
    public List<MsgBoxOptions> Boxes { get; } = new();
    private readonly string? _oldCfgDir;

    public PairScenario(ClusterConfig? config = null)
    {
        Directory.CreateDirectory(ConfigDir);
        _oldCfgDir = Environment.GetEnvironmentVariable("HOTHA_CONFIG_DIR");
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", ConfigDir);
        OperationLog.UseDirectory(Path.Combine(ConfigDir, "operations"));
        MessageBoxEx.AutoAnswer = options => { Boxes.Add(options); return false; };
        if (config is not null) ConfigStore.Save(config);
    }

    /// <summary>打开「出示配对码」窗口（屏幕外），等它签发完配对码。</summary>
    public PairCodeDialog Show(IControlService? service = null, string localIp = "192.168.1.204")
    {
        var dialog = StaContext.Invoke(() =>
        {
            // 不传通道就用场景里的假通道：绝不落到真实的服务通道上
            var dlg = new PairCodeDialog(service ?? Service) { LocalIp = localIp };
            Tree.Layout(dlg, 600, 460);
            return dlg;
        });
        StaContext.InvokeAsync(() => WizardTree.Get<PairCodePanel>(dialog, "Panel").RefreshAsync());
        StaContext.Pump();
        return dialog;
    }

    public void Dispose()
    {
        StaContext.Invoke(() =>
        {
            foreach (var window in Application.Current.Windows.Cast<Window>().ToList())
            {
                try { window.Close(); } catch { /* 已关闭 */ }
            }
            StaContext.Pump();
        });
        MessageBoxEx.AutoAnswer = null;
        OperationLog.UseDirectory(null);
        Environment.SetEnvironmentVariable("HOTHA_CONFIG_DIR", _oldCfgDir);
        try { Directory.Delete(ConfigDir, true); } catch { /* 尽力清理 */ }
    }
}

/// <summary>配对码面板与「出示配对码」窗口（规格 1/2 §4.3、UX-02、GUI-15、GUI-21、GUI-43）。</summary>
public class PairCodePanelTests
{
    [Fact]
    public Task 配对码用等宽大字显示_在百分之百与百分之一百五十光栅化下都完整可见() => OnUi(() =>
    {
        using var sc = new PairScenario(Samples.Config());
        var dialog = sc.Show();
        var panel = WizardTree.Get<PairCodePanel>(dialog, "Panel");
        var code = WizardTree.Get<TextBlock>(panel, "CodeText");

        Assert.IsType<TextBlock>(code); // 不再是套着输入框样式的文本框（UX-02 裁切的根因）
        Assert.Equal("ABCD-1234", code.Text);
        Assert.Equal("ABCD1234", panel.CurrentCode);
        Assert.Equal(Tokens.FontPairCode, code.FontSize);
        Assert.Equal(Tokens.MonoFamily, code.FontFamily.Source);
        Assert.True(code.ActualHeight >= code.FontSize * 1.3, $"配对码文字块高 {code.ActualHeight}");

        // 文字块完整落在窗口内
        var bounds = code.TransformToAncestor(dialog).TransformBounds(new Rect(new Size(code.ActualWidth, code.ActualHeight)));
        Assert.True(bounds.Top >= 0 && bounds.Left >= 0 && bounds.Bottom <= dialog.ActualHeight && bounds.Right <= dialog.ActualWidth,
            $"配对码文字块 {bounds} 超出窗口 {dialog.ActualWidth}x{dialog.ActualHeight}");

        // 100% 与 150% 两档光栅化：上半与下半的字形都画出来了
        foreach (var scale in new[] { 1.0, 1.5 })
        {
            var (top, bottom) = WizardTree.InkRows(dialog, code, scale);
            Assert.True(top > 0, $"{scale:0%}：配对码的上半没有画出来");
            Assert.True(bottom > 0, $"{scale:0%}：配对码的下半没有画出来");
        }

        Assert.StartsWith("有效 ", WizardTree.Get<TextBlock>(panel, "ValidityText").Text);
        Assert.Equal("192.168.1.204", WizardTree.Get<TextBlock>(panel, "AddressText").Text);
        var texts = WizardTree.Texts(dialog);
        Assert.Contains("配对码只能使用一次，30 分钟内有效。过期或遗失时点「重新生成」，旧配对码会立即作废。", texts);
        Assert.Contains(texts, t => t.Contains("导出的文件包含集群密钥，请用安全渠道传递，对端导入后请删除。")); // 与离线导入的链接写在同一段
        Assert.InRange(Tree.PrimarySolidButtonCount(dialog), 0, 1);
        return Task.CompletedTask;
    });

    [Fact]
    public Task 重新生成会签发新码并提示旧码作废() => OnUi(() =>
    {
        using var sc = new PairScenario();
        var panel = WizardTree.Get<PairCodePanel>(sc.Show(), "Panel");
        Assert.True(panel.HasValidCode); // 假通道不记录签发次数，以面板拿到有效码为准
        Assert.Equal("", panel.Hint);

        StaContext.InvokeAsync(() => panel.RefreshAsync(regenerate: true));
        Assert.Equal("已重新生成，旧配对码立即作废。", panel.Hint);
        Assert.True(panel.HasValidCode);
        return Task.CompletedTask;
    });

    [Fact]
    public Task 签发失败按失败种类如实说明_不留任何可用配对码() => OnUi(() =>
    {
        using var sc = new PairScenario();
        var rejected = sc.Show(new ServiceOverride(sc.Service, pairCode: () =>
            PipeResult<string>.Fail(new PipeFailure(PipeFailureKind.Rejected, "配对码服务没有就绪", null))));
        var panel = WizardTree.Get<PairCodePanel>(rejected, "Panel");
        StaContext.InvokeAsync(() => panel.RefreshAsync());
        StaContext.Pump();
        Assert.Null(panel.CurrentCode);
        Assert.Equal("配对码没有签发：服务没有接受这次请求（配对码服务没有就绪）。请按提示处理后重试。", panel.Hint);

        var down = sc.Show(new ServiceOverride(sc.Service, pairCode: () =>
            PipeResult<string>.Fail(new PipeFailure(PipeFailureKind.Unreachable, "", "", ServiceFailure.Stopped()))), "192.168.1.9");
        panel = WizardTree.Get<PairCodePanel>(down, "Panel");
        StaContext.InvokeAsync(() => panel.RefreshAsync());
        StaContext.Pump();
        Assert.Null(panel.CurrentCode);
        Assert.Equal("配对码没有签发：HotHA 服务没有运行。打开「服务」找到 HotHA 并启动，启动后状态会自动恢复。", panel.Hint);
        Assert.True(WizardTree.Get<CommandButton>(panel, "BtnRegen").IsEnabled); // 失败后可以重试
        Assert.False(WizardTree.Get<CommandButton>(panel, "BtnCopyCode").IsEnabled);

        var timeout = sc.Show(new ServiceOverride(sc.Service, pairCode: () =>
            PipeResult<string>.Fail(new PipeFailure(PipeFailureKind.Timeout, "等待 6 秒没有回应", null))));
        panel = WizardTree.Get<PairCodePanel>(timeout, "Panel");
        StaContext.InvokeAsync(() => panel.RefreshAsync());
        StaContext.Pump();
        Assert.Contains("等待回应超时", panel.Hint);
        Assert.Contains("不要重复操作", panel.Hint);
        Assert.DoesNotContain("服务没有接受", panel.Hint);
        return Task.CompletedTask;
    });

    [Fact]
    public Task 配对码到期后标记过期并提示重新生成() => OnUi(() =>
    {
        using var sc = new PairScenario();
        var panel = WizardTree.Get<PairCodePanel>(sc.Show(), "Panel");
        Assert.True(panel.HasValidCode);
        Assert.Contains("有效 29:", WizardTree.Get<TextBlock>(panel, "ValidityText").Text);

        panel.ExpireForTest();
        panel.TickNow();
        Assert.False(panel.HasValidCode);
        Assert.Null(panel.CurrentCode);
        Assert.Equal("已过期", WizardTree.Get<TextBlock>(panel, "ValidityText").Text);
        Assert.Equal("配对码已过期，点「重新生成」换一个新的。", panel.Hint);
        Assert.False(WizardTree.Get<CommandButton>(panel, "BtnCopyCode").IsEnabled);

        StaContext.InvokeAsync(() => panel.RefreshAsync(regenerate: true));
        Assert.True(panel.HasValidCode); // 重新生成后恢复可用
        return Task.CompletedTask;
    });

    [Fact]
    public Task 复制按钮写入剪贴板并短暂变为已复制() => OnUi(() =>
    {
        using var sc = new PairScenario();
        var panel = WizardTree.Get<PairCodePanel>(sc.Show(), "Panel");
        var copied = new List<string>();
        StaContext.Invoke(() =>
        {
            panel.CopyToClipboard = text => { copied.Add(text); return true; };
            WizardTree.Get<CommandButton>(panel, "BtnCopyCode").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WizardTree.Get<CommandButton>(panel, "BtnCopyAddress").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        Assert.Equal(new[] { "ABCD-1234", "192.168.1.204" }, copied);
        Assert.Equal("已复制", WizardTree.Get<CommandButton>(panel, "BtnCopyCode").Content as string);
        return Task.CompletedTask;
    });

    [Fact]
    public void 导出文件名按日期命名()
    {
        Assert.Equal("HotHA-对端配置-20261126.json", PeerConfigExport.DefaultFileName(new DateTime(2026, 11, 26)));
    }
}
