namespace Ha.Gui.Services;

/// <summary>状态色调（规格 2/2 §8.1 语义色）。颜色只是辅助：每个色调在界面上都同时配图标或文字。
/// 状态映射器与界面控件共用这一套色调，别处不得另造颜色含义。</summary>
public enum StatusTone
{
    /// <summary>主色：进行中、信息、当前项。</summary>
    Primary,
    /// <summary>正常：保护中、已同步、通过。</summary>
    Success,
    /// <summary>注意：需要注意、延迟告警、降级、等待对端加入。</summary>
    Warning,
    /// <summary>错误：未保护、同步中断、失联、危险。</summary>
    Danger,
    /// <summary>维护模式。</summary>
    Maintenance,
    /// <summary>未知：读不到状态、已暂停、等待对端。</summary>
    Muted,
    /// <summary>未配置。</summary>
    Unconfigured,
}

/// <summary>状态图标里的符号。</summary>
public enum StatusGlyph
{
    /// <summary>不画符号（纯色圆点）。</summary>
    None,
    Check,
    Alert,
    Close,
    Wrench,
    Link,
    /// <summary>缺口圆环 + 箭头：进行中 / 协商中。</summary>
    Spin,
    Pause,
    /// <summary>空心小圆：尚未开始 / 等待。</summary>
    Circle,
    Info,
}
