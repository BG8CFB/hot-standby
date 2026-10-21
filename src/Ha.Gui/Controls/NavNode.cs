using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace Ha.Gui.Controls;

/// <summary>左侧作业树节点（群集→主机→应用服务层级）。
/// Kind 决定选中联动行为（属性树呈现目标），Id 为任务 Id（主机节点空）。
/// 实现 INotifyPropertyChanged：轮询在位 Refresh 时 HierarchicalDataTemplate 绑定即时生效；
/// IsExpanded 经 ItemContainerStyle 双向绑到 TreeViewItem 容器，重建 ItemsSource 不丢展开态。</summary>
public sealed class NavNode : INotifyPropertyChanged
{
    public const string KindCluster = "cluster";
    public const string KindSelf = "self";
    public const string KindPeer = "peer";
    public const string KindJob = "job";

    public string Kind { get; init; } = KindCluster;
    public string Id { get; init; } = "";

    private string _label = "";
    private Brush _dotColor = Brushes.Gray;
    private bool _isExpanded;

    public string Label { get => _label; set => Set(ref _label, value); }
    public Brush DotColor { get => _dotColor; set => Set(ref _dotColor, value); }
    public bool IsExpanded { get => _isExpanded; set => Set(ref _isExpanded, value); }
    public List<NavNode> Children { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>更新展示字段（轮询刷新时在位更新，保持展开状态不重建树）。</summary>
    public void Refresh(string label, Brush dot)
    {
        Label = label;
        DotColor = dot;
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
