using System.IO;
using Ha.Core.Contracts;

namespace Ha.Gui.Services;

/// <summary>
/// 系统托盘图标（控制台关闭即隐藏到通知区域，后台常驻）。
/// 用裸 System.Windows.Forms.NotifyIcon 而非第三方包：交付的 net48 轨已引用 System.Windows.Forms，零新增依赖；
/// net10 轨经 FrameworkReference 挂 WinForms 框架集。WinForms 类型一律全限定名（不用 using：
/// UseWindowsForms 的 global using 会与 WPF 类型 CS0104 撞名）。NotifyIcon 内部自处理 TaskbarCreated 广播。
/// 托盘菜单的「退出」与主窗口「更多 ▸ 退出」走同一个处理入口（ExitRequested），确认框只有一处（GUI-43）。
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly System.Windows.Forms.NotifyIcon _notify;
    private readonly System.Windows.Forms.ContextMenuStrip _menu;
    private string? _lastFailoverInfo;
    private bool _snapSeen;         // 首个快照只落 tooltip 不弹气泡（启动时的既有状态不算事件）

    /// <summary>托盘创建成功（Shell_NotifyIcon 可用）。false=宿主环境不支持（如测试进程），调用方应 Dispose 并退回「关闭即退出」。</summary>
    public bool IsAlive { get; }

    /// <summary>双击托盘 / 菜单「打开主界面」。</summary>
    public event Action? ShowRequested;

    /// <summary>菜单「退出」。</summary>
    public event Action? ExitRequested;

    public TrayIconService()
    {
        try
        {
            _menu = new System.Windows.Forms.ContextMenuStrip();
            _menu.Items.Add("打开主界面", null, (_, _) => ShowRequested?.Invoke());
            _menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            _menu.Items.Add("退出", null, (_, _) => ExitRequested?.Invoke());

            // 图标从 WPF Resource（Assets/hotha.ico）加载；程序集限定 URI（AssemblyName=HotHA.Gui，
            // 限定后与入口程序集无关，测试宿主里同样可解析）；复制到 MemoryStream 再交给 Icon
            var sri = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/HotHA.Gui;component/Assets/hotha.ico"));
            using var ms = new MemoryStream();
            sri!.Stream.CopyTo(ms);
            ms.Position = 0;

            _notify = new System.Windows.Forms.NotifyIcon
            {
                ContextMenuStrip = _menu,
                Icon = new System.Drawing.Icon(ms),
                Text = "HotHA 管理控制台",
                Visible = true,
            };
            _notify.DoubleClick += (_, _) => ShowRequested?.Invoke();
            IsAlive = true;
        }
        catch
        {
            // 任何一环失败都标记不可用；_notify/_menu 可能半初始化，Dispose 里逐个判空
            _menu = null!;
            _notify = null!;
            IsAlive = false;
        }
    }

    /// <summary>
    /// 按状态映射结果刷新提示文字（第一行总状态徽标、第二行一句话状态），并在本机角色变化时弹气泡
    /// （轮询驱动，延迟 = 轮询间隔）。view=null 表示连不上服务。切换记录的气泡另由 NotifyFailover 发出。
    /// </summary>
    public void Update(ClusterViewState? view, ServiceFailure? failure)
    {
        if (!IsAlive) return;
        // NotifyIcon.Text 上限 63 字符，超长抛异常——两行各自截断兜底
        string text;
        if (view is null)
        {
            text = "HotHA · 未保护·服务未运行\n" + Truncate(failure?.ReasonText ?? "无法连接本机 HotHA 服务", 40);
        }
        else
        {
            text = $"HotHA · {view.BadgeText}\n" + Truncate(view.Summary, Math.Max(8, 63 - view.BadgeText.Length - 9));
        }
        _notify.Text = text.Length <= 63 ? text : text[..63];

        if (view is null) return;
        var role = view.Self.RoleText;
        if (_snapSeen && _lastRoleText is not null && role != _lastRoleText)
            Balloon($"本机角色：{_lastRoleText} → {role}", "HotHA 角色变化");
        _lastRoleText = role;
        _snapSeen = true;
    }

    private string? _lastRoleText;

    /// <summary>有新的切换记录（引擎上报的「最近一次切换」文本变化）时弹气泡；reasonText 是切换原因的中文。</summary>
    public void NotifyFailover(string? failoverInfo, string? reasonText)
    {
        if (!IsAlive || string.IsNullOrEmpty(failoverInfo) || failoverInfo == _lastFailoverInfo) return;
        if (_snapSeen) Balloon($"{failoverInfo}（{reasonText}）", "HotHA 集群切换");
        _lastFailoverInfo = failoverInfo;
    }

    /// <summary>首次关闭到通知区域的一次性提示（会话内只弹一次）。</summary>
    public void ShowHiddenHint(bool protecting) => Balloon(
        protecting
            ? "控制台已收起到通知区域，HotHA 仍在保护。双击任务栏右下角的 HotHA 图标可以重新打开主界面。"
            : "控制台已收起到通知区域，HotHA 后台服务不受影响。双击任务栏右下角的 HotHA 图标可以重新打开主界面。",
        "HotHA 仍在后台运行");

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..Math.Max(0, max - 1)] + "…";

    private void Balloon(string body, string title) => _notify.ShowBalloonTip(4000, title, body, System.Windows.Forms.ToolTipIcon.Info);

    public void Dispose()
    {
        if (!IsAlive)
        {
            TryDisposeHalf();
            return;
        }
        try { _notify.Visible = false; } catch { /* explorer 已退出等场景 */ }
        _notify.Dispose();
        _menu.Dispose();
    }

    private void TryDisposeHalf()
    {
        try { _notify?.Dispose(); } catch { /* 半初始化兜底 */ }
        try { _menu?.Dispose(); } catch { /* 同上 */ }
    }
}
