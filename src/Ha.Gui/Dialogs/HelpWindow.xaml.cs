using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Ha.Gui.Services;

namespace Ha.Gui.Dialogs;

/// <summary>帮助窗口：左侧主题树（快速上手 / 主界面 / 菜单与操作 / 术语对照 / 功能范围说明），
/// 右侧 FlowDocument。内容按 HotHA 实际功能撰写；功能范围说明逐条列明本产品未提供的功能。</summary>
public partial class HelpWindow : Window
{
    private readonly Dictionary<string, FlowDocument> _docs = new();

    public HelpWindow()
    {
        InitializeComponent();
        BuildDocs();
        var root = new TreeViewItem { Header = "HotHA 帮助", IsExpanded = true };
        foreach (var key in _docs.Keys)
        {
            var item = new TreeViewItem { Header = key, Tag = key };
            item.Selected += (s, _) => { if (s is TreeViewItem { Tag: string k }) DocViewer.Document = _docs[k]; };
            root.Items.Add(item);
        }
        Topics.Items.Add(root);
        DocViewer.Document = _docs.Values.First();
    }

    private void Topics_Selected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is TreeViewItem { Tag: string k } && _docs.TryGetValue(k, out var doc))
            DocViewer.Document = doc;
    }

    private void BuildDocs()
    {
        _docs["快速上手"] = Doc(
            H1("快速上手"),
            P("1. 在两台服务器上分别安装 HotHA（同一安装包，主备均可）。"),
            P("2. 在第一台（将成为主机）运行配置向导：向导▸配置向导。预检通过后选择「优先作为主机」，"
              + "配置心跳地址（本机 IP、对端 IP、见证地址默认取默认网关）、虚拟 IP、同步任务与回切策略。"),
            P("3. 向导完成后弹出一对一配对码（30 分钟内有效、单次使用）。在第二台运行向导选择「加入现有集群」，"
              + "输入对端 IP 与配对码即完成双机组队。"),
            P("4. 主界面拓扑视图实时呈现两台主机与每个同步任务的复制连接：绿色=正常，红色=错误，灰色=停止，橙色=传输暂停。"),
            P("5. 日常操作入口：菜单栏与工具栏（切换/带入/带出/强制启动等），均需确认；危险操作有两段确认。"));

        _docs["主界面分区"] = Doc(
            H1("主界面分区"),
            P("· 菜单栏：系统/向导/主机/私有网/数据/应用服务/视图/工具/帮助九项。"),
            P("· 工具栏：常用操作的图标快捷入口，按钮随运行状态与选中对象启用/禁用。"),
            P("· 左侧作业树：集群→本机/对端→同步任务的层级导航，与拓扑视图选中联动。"),
            P("· 视图对象区（中央）：双主机拓扑，应用服务磁贴可拖动；任务间连线颜色表示复制状态。"),
            P("· 对象属性区（右侧）：随选中对象刷新的「属性|值」树，含数据连接的连接/镜像/复制分组。"),
            P("· 在线消息（底部）：双节点事件流（信息/警告/错误三色），右键可限制条数/保存/隐藏。"));

        _docs["术语对照"] = Doc(
            H1("术语对照"),
            Row("应用服务", "同步任务（MySQL / SQL Server / PostgreSQL / 文件目录）+ 集群级虚拟 IP 与受控服务"),
            Row("主机/备机", "Primary / Standby 节点"),
            Row("私有网", "附加心跳链路（Socket）与传输备选地址"),
            Row("带入/带出", "退出/进入维护模式（挂起自动接管与回切）"),
            Row("切换/转移", "手动主备倒换（failover，切换前做数据偏差校验）"),
            Row("强制启动", "强制接管（takeover，跳过仲裁与副本校验，两段确认）"),
            Row("选择数据源", "elect-source（以本机为数据权威端全量重推覆盖对端，须对端离线；入口：应用服务菜单与任务磁贴右键，CLI 亦可）"),
            Row("见证", "防脑裂的第三方可达性仲裁（通常为默认网关）"));

        _docs["高级配置"] = Doc(
            H1("高级配置（事件钩子）"),
            P("事件钩子：集群关键事件发生时执行你指定的命令（如发短信、接工单、写审计），"
              + "适合需要与外部运维体系联动的场景。配置方法：编辑本机配置文件 "
              + "%ProgramData%\\HotHA\\cluster.json，在顶层加入 EventHooks 数组，保存后服务自动热加载："),
            P("{ \"EventHooks\": [ { \"Trigger\": \"Takeover\", \"Command\": \"cmd /c echo 升主 >> C:\\\\ha.log\", \"TimeoutSec\": 30 } ] }"),
            P("可用触发器（Trigger，不区分大小写）："),
            Bullets(
                "Takeover —— 本机接管升主",
                "Demote —— 本机降级为备机",
                "IsolationStop —— 网络隔离停止服务（StopAppsWhenIsolated 开启时）",
                "IsolationRecovery —— 隔离解除恢复服务",
                "DualPrimaryLose —— 双主冲突仲裁本机让位",
                "Failback —— 自动回切完成"),
            P("命令经 shell 执行（Windows 为 cmd /c）；上下文经环境变量传递：HOTHA_EVENT（触发器名）、"
              + "HOTHA_NODE（节点名）、HOTHA_ROLE（角色）、HOTHA_DETAIL（事件描述）——不拼进命令行，无注入风险。"
              + "超时自动强杀并告警；同一命令运行中时新触发会被跳过。命令内容属管理员配置，与配置文件同权限级。"),
            P("相关开关：接管数据新鲜度门控（服务器属性▸见证区）——留空不启用；启用后备机接管前若数据副本"
              + "滞后超过设定秒数将暂缓接管（强制启动不受限），防止复制断开期间的陈旧数据对外服务。"));

        _docs["功能范围说明"] = Doc(
            H1("功能范围说明"),
            P("以下功能 HotHA 当前版本未提供。列出以供选型参考，"
              + "不在界面中放置无功能的占位入口："),
            Bullets(
                "卷快照（手动/计划/恢复快照）——无共享存储与卷快照层",
                "串口心跳链路——仅 Socket 链路",
                "磁盘心跳（仲裁盘）——以网络见证（ping）替代",
                "多集群管理（一个控制台管多套集群）——当前单集群",
                "数据库写缓存暂停（备机端缓冲池控制）——数据直写，无该缓存层",
                "多语言界面——当前仅中文",
                "许可证管理——免费开源，无许可证",
                "专用账户体系——使用 Windows 管理员权限 + 一次性配对码",
                "资源监控历史记录与阈值事件联动——暂无",
                "应用在线升级——暂无"),
            P("其余功能（心跳配置、双机切换、强制接管、维护模式、数据库同步、文件同步、"
              + "配置备份恢复、日志查看、配对组队等）均已按后端真实能力提供。"));
    }

    // ============ FlowDocument 构建辅助 ============

    private static FlowDocument Doc(params Block[] blocks)
    {
        var d = new FlowDocument();
        foreach (var b in blocks) d.Blocks.Add(b);
        return d;
    }

    private static Paragraph H1(string t) => new(new Run(t) { FontSize = 18, FontWeight = FontWeights.Bold })
    { Margin = new Thickness(0, 0, 0, 10) };

    private static Paragraph P(string t) => new(new Run(t)) { Margin = new Thickness(0, 4, 0, 4) };

    private static List Bullets(params string[] items)
    {
        var list = new List();
        foreach (var i in items) list.ListItems.Add(new ListItem(new Paragraph(new Run(i))));
        return list;
    }

    private static Block Row(string k, string v)
    {
        var p = new Paragraph { Margin = new Thickness(0, 3, 0, 3) };
        p.Inlines.Add(new Run(k + "：") { FontWeight = FontWeights.Bold });
        p.Inlines.Add(new Run(v));
        return p;
    }
}
