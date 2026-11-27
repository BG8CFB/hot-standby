using System.Windows;
using System.Windows.Controls;
using Ha.Gui.Services;
using Microsoft.Win32;

namespace Ha.Gui.Wizard;

/// <summary>
/// 向导第 ③ 步（加入支）：连接主节点。三个字段都合法后自动连接；连接结果分三种（成功 / 主节点没有接受 / 连不上），
/// 修改任一字段都会作废上次的连接结果。连不通时可以导入主节点导出的对端配置文件。
/// </summary>
public partial class JoinConnectStep : WizardPage
{
    private IReadOnlyCollection<string> _local = Array.Empty<string>();
    private bool _suppress = true;
    private bool _loaded;
    private bool _connecting;

    /// <summary>连接成功时对应的「地址|端口」；字段改了就不再匹配，结果作废。</summary>
    private string? _grantKey;
    private bool _fromImport;

    public override WizardStep Step => WizardStep.JoinConnect;

    public JoinConnectStep()
    {
        InitializeComponent();
    }

    /// <summary>连接结果文字（测试读取）。</summary>
    internal string ResultText => ConnectResult.Text;

    public override async Task EnterAsync()
    {
        if (!_loaded)
        {
            _local = await Task.Run(Host.Probes.LocalAddresses);
            _loaded = true;
        }
        // XAML 里的初值（端口 5391）在解析期触发过 TextChanged，那时不记状态；从这里开始才把输入记进状态
        _suppress = false;
    }

    private string Key() => TbJoinAddress.Text.Trim() + "|" + TbJoinPort.Text.Trim();

    private void Field_Changed(object sender, TextChangedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        State.JoinAddress = TbJoinAddress.Text.Trim();
        State.JoinPort = TbJoinPort.Text;
        Invalidate();
        MarkDirty();
        Debounce("format", ValidateFormats);
        Debounce("connect", () => _ = AutoConnectAsync());
    }

    private void TbJoinCode_Changed(object sender, TextChangedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        // 自动转大写、忽略连字符，满四位后显示成两组
        var formatted = WizardRules.FormatPairCodeInput(TbJoinCode.Text, TbJoinCode.SelectionStart, out var caret);
        if (formatted is not null)
        {
            _suppress = true;
            TbJoinCode.Text = formatted;
            _suppress = false;
            TbJoinCode.SelectionStart = caret;
        }
        State.JoinCode = WizardRules.NormalizePairCode(TbJoinCode.Text);
        Invalidate();
        MarkDirty();
        Debounce("connect", () => _ = AutoConnectAsync());
    }

    private void Field_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppress || HostOrNull is null) return;
        CancelDebounced();
        ValidateFormats();
    }

    /// <summary>地址、端口、配对码是否都已填好（不显示错误）。</summary>
    private bool FormatsValid() =>
        WizardRules.IsIPv4(TbJoinAddress.Text)
        && WizardRules.PortError(TbJoinPort.Text) is null
        && WizardRules.PairCodeError(TbJoinCode.Text) is null;

    /// <summary>输入停顿时的格式类检查：地址与端口边填边查；配对码没输满 8 位不算错，留到失焦与提交时再查。</summary>
    private void ValidateFormats()
    {
        var address = TbJoinAddress.Text.Trim();
        AddressError.Error = address.Length == 0 ? "" : AddressProblem(address) ?? "";
        PortError.Error = WizardRules.PortError(TbJoinPort.Text) ?? "";
    }

    private string? AddressProblem(string address) =>
        !WizardRules.IsIPv4(address) ? "请输入主节点的 IPv4 地址"
        : _local.Contains(address) ? "主节点地址不能是本机地址"
        : null;

    private void Invalidate()
    {
        // 修改任一字段，上次的连接结果作废
        if (State.JoinGrant is not null) State.JoinGrant = null;
        _grantKey = null;
        _fromImport = false;
        ConnectResult.Clear();
    }

    public override bool ValidateAll()
    {
        CancelDebounced();
        var address = TbJoinAddress.Text.Trim();
        AddressError.Error = address.Length == 0
            ? (_fromImport ? "" : "请输入主节点的 IPv4 地址")
            : AddressProblem(address) ?? "";
        PortError.Error = WizardRules.PortError(TbJoinPort.Text) ?? "";
        CodeError.Error = WizardRules.PairCodeError(TbJoinCode.Text) ?? "";
        if (AddressError.Error.Length > 0 || PortError.Error.Length > 0 || CodeError.Error.Length > 0)
        {
            FocusFirst(AddressError.Error.Length > 0 ? TbJoinAddress : null,
                PortError.Error.Length > 0 ? TbJoinPort : null,
                CodeError.Error.Length > 0 ? TbJoinCode : null);
            return false;
        }
        return true;
    }

    private async Task AutoConnectAsync()
    {
        if (_connecting || !FormatsValid()) return;
        await ConnectAsync();
    }

    /// <summary>连接主节点并换取配置。结果写在按钮右侧；成功后「下一步」才放行。</summary>
    internal async Task ConnectAsync()
    {
        if (!FormatsValid())
        {
            ValidateFormats();
            CodeError.Error = WizardRules.PairCodeError(TbJoinCode.Text) ?? "";
            return;
        }
        var address = TbJoinAddress.Text.Trim();
        var port = int.Parse(TbJoinPort.Text.Trim(), System.Globalization.CultureInfo.InvariantCulture);
        _connecting = true;
        BtnConnect.IsEnabled = false;
        ConnectResult.Busy($"正在连接 {address}…");
        try
        {
            var result = await WizardJoin.ConnectAsync(Host.Service, address, port, State.JoinCode, Host.Join);
            // 等待期间字段改了：这次的结果作废
            if (Key() != address + "|" + port || State.JoinCode != WizardRules.NormalizePairCode(TbJoinCode.Text)) return;
            Show(result, imported: false, port);
        }
        finally
        {
            _connecting = false;
            BtnConnect.IsEnabled = true;
        }
    }

    private void Show(JoinResult result, bool imported, int? port = null)
    {
        if (result.Ok)
        {
            State.JoinGrant = result.Grant;
            _grantKey = Key();
            _fromImport = imported;
            // 离线导入时地址可能还没填：用文件里记录的主节点地址补上
            if (imported && !WizardRules.IsIPv4(TbJoinAddress.Text) && WizardRules.IsIPv4(result.Grant!.Peer.PeerAddress))
            {
                _suppress = true;
                TbJoinAddress.Text = result.Grant.Peer.PeerAddress;
                State.JoinAddress = result.Grant.Peer.PeerAddress;
                _suppress = false;
                _grantKey = Key();
            }
            var lead = imported ? "已读取配置文件。" : "已连接到主节点。";
            ConnectResult.Success($"{lead}将加入集群 {result.Grant!.Name}，本机为备节点，会继承 {result.Grant.SyncJobs.Count} 个同步任务。");
            return;
        }
        State.JoinGrant = null;
        _grantKey = null;
        if (result.Kind == JoinResultKind.Unreachable)
            ConnectResult.Error($"无法连接到主节点。请检查地址和端口 {port}，以及主节点防火墙是否放行。");
        else if (imported)
            ConnectResult.Error(result.Reason ?? "无法读取所选文件。");
        else
            ConnectResult.Error("主节点没有接受这次加入。" + Environment.NewLine + result.Reason);
    }

    public override async Task<bool> AdvanceAsync()
    {
        CancelDebounced();
        if (!ValidateAll()) return false;
        if (State.JoinGrant is null || _grantKey != Key())
        {
            // 字段都填好了但还没有连接结果：现在就连，连上了直接进入下一步
            ConnectResult.Info("请先连接主节点，或导入配置文件。");
            await ConnectAsync();
        }
        return State.JoinGrant is not null && _grantKey == Key();
    }

    private async void BtnConnect_Click(object sender, RoutedEventArgs e)
    {
        CancelDebounced();
        await GuardAsync(ConnectAsync, "连接主节点");
    }

    private void BtnImport_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "导入配置文件", Filter = "配置文件 (*.json)|*.json" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        Show(WizardJoin.ImportFile(dialog.FileName), imported: true);
    }
}
