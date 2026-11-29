using System.Text.Json;
using Ha.Core.Support;

namespace Ha.Agent.Engine;

/// <summary>切换日志（transition.json）的一条记录：一次角色变更从开始到结束的身份与进度。</summary>
public sealed class TransitionJournalEntry
{
    /// <summary>本次变更的标识（计划内切换为会话 id，其余为 GUID）。</summary>
    public string Id { get; set; } = "";
    /// <summary>变更种类名（<see cref="TransitionKind"/> 的名字）。</summary>
    public string Kind { get; set; } = "";
    public string FromRole { get; set; } = "";
    public string ToRole { get; set; } = "";
    /// <summary>本次变更涉及的目标代次；尚未决出时为 null。</summary>
    public long? Epoch { get; set; }
    public DateTime StartedUtc { get; set; }
    /// <summary>已完成的最后一步的名字；Begin 表示刚开始。</summary>
    public string Step { get; set; } = "";
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>
/// 持久化切换日志：文件 <c>&lt;配置根目录&gt;\transition.json</c>，记录「正在进行、尚未做完」的角色变更。
/// 写入时机：变更开始前写一条（Step=Begin），之后每完成一步更新 Step；变更结束（成功或已回滚）删除文件。
/// 重启时读到它，说明上次在变更中途崩溃——引擎启动的固定动作是先解绑本机残留 VIP，并以「未完成变更」
/// 身份重建 Provider；读到损坏内容按「存在未完成变更」处理（最保守方向）。
/// 原子写复用 <see cref="AtomicFile"/>；写失败不抛，经构造时给定的日志出口留痕——日志写不进去时变更照常进行，
/// 代价只是崩溃后少一份「上次做到哪一步」的依据。
/// </summary>
public sealed class TransitionJournal
{
    public const string FileName = "transition.json";

    /// <summary>刚写入、尚未推进过任何一步的步名。</summary>
    public const string BeginStep = "Begin";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _lock = new();
    private readonly Action<string>? _onWriteError;
    private bool _writeErrorLogged;
    private bool _sealed;

    /// <param name="onWriteError">写日志失败时的错误日志出口（每条日志对象至多报一次，不刷屏）；null=不输出。</param>
    public TransitionJournal(Action<string>? onWriteError = null)
        : this(System.IO.Path.Combine(NodeStateStore.ConfigDirectory, FileName), onWriteError)
    {
    }

    public TransitionJournal(string path, Action<string>? onWriteError = null)
    {
        FilePath = path;
        _onWriteError = onWriteError;
    }

    /// <summary>切换日志文件的完整路径。</summary>
    public string FilePath { get; }

    /// <summary>
    /// 封存：此后的推进 / 清除一律无操作。引擎停止宽限超时后被遗弃的变更仍可能跑完它的续体——它写的是旧引擎的
    /// 这份日志对象，封存后它既改不了、也删不掉新引擎正在写的在途记录。
    /// </summary>
    public void Seal()
    {
        lock (_lock) _sealed = true;
    }

    /// <summary>同一引擎实例再次启动：重新启用写入（此前被遗弃的变更已随旧执行器线程结束）。</summary>
    public void Reopen()
    {
        lock (_lock) _sealed = false;
    }

    /// <summary>
    /// 读取当前日志。Entry=null 表示没有未完成的变更。Corrupt=true 表示文件存在但读不出来（半截 / 被独占），
    /// 调用方必须按「存在未完成变更」处理。
    /// </summary>
    public (TransitionJournalEntry? Entry, bool Corrupt) Read()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(FilePath)) return (null, false);
                var entry = JsonSerializer.Deserialize<TransitionJournalEntry>(File.ReadAllText(FilePath), JsonOpts);
                return entry is null || string.IsNullOrEmpty(entry.Kind) ? (null, true) : (entry, false);
            }
            catch
            {
                return (null, true);
            }
        }
    }

    /// <summary>变更开始：写入新记录（Step=Begin）。同一时刻只有一个变更在执行，直接覆盖即可。</summary>
    public void Begin(TransitionJournalEntry entry)
    {
        entry.Step = BeginStep;
        entry.StartedUtc = DateTime.UtcNow;
        entry.UpdatedUtc = entry.StartedUtc;
        Write(entry);
    }

    /// <summary>推进到下一步。日志不存在（写失败或已被清除）时无操作。</summary>
    public void Update(string step, long? epoch = null)
    {
        lock (_lock)
        {
            if (_sealed) return;
            var (entry, _) = Read();
            if (entry is null) return;
            entry.Step = step;
            if (epoch.HasValue) entry.Epoch = epoch.Value;
            entry.UpdatedUtc = DateTime.UtcNow;
            Write(entry);
        }
    }

    /// <summary>变更已结束（成功或已回滚）：删除日志。文件不存在视为成功。</summary>
    public void Clear()
    {
        lock (_lock)
        {
            if (_sealed) return;
            try
            {
                if (File.Exists(FilePath)) File.Delete(FilePath);
            }
            catch (Exception ex)
            {
                ReportWriteError($"删除切换日志失败（{FilePath}）: {ex.Message}——下次启动会按「上次变更未完成」处理并先解绑残留 VIP");
            }
        }
    }

    private void Write(TransitionJournalEntry entry)
    {
        try
        {
            AtomicFile.Write(FilePath, JsonSerializer.Serialize(entry, JsonOpts), protect: false);
        }
        catch (Exception ex)
        {
            ReportWriteError($"写入切换日志失败（{FilePath}）: {ex.Message}——本次变更照常进行，但中途崩溃后将缺少进度依据");
        }
    }

    private void ReportWriteError(string message)
    {
        if (_onWriteError is null || _writeErrorLogged) return;
        _writeErrorLogged = true;
        try { _onWriteError(message); } catch { /* 日志出口异常不影响变更 */ }
    }
}
