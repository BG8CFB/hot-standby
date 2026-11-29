namespace Ha.Core.Support;

/// <summary>
/// 一次性配对码（向导「一端创建、一端加入」模式，对齐行业 join-token 惯例：kubeadm bootstrap
/// token / Docker Swarm join-token / Tailscale auth key）。主节点向导完成时经管道 op pair.code 签发，
/// 备节点在向导「加入现有集群」中提交到主节点 POST /hotha/pair 换取镜像配置+集群 Token。
/// 安全属性：8 字符 Crockford Base32（40 bit 熵，排除易混淆 I/L/O/U）；30 分钟 TTL；一次性（用后即废）；
/// 错误 5 次作废（在线爆破闸门）；单活跃码（新签发立即作废旧码）。
/// 仅进程内状态：Agent 重启即全部作废——配对是安装期一次性动作，无需跨重启持久化。
/// </summary>
public sealed class PairingService
{
    public const int CodeLength = 8;
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);
    private const int MaxFailedAttempts = 5;
    // 256 % 32 == 0：字节直接取模无偏
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    private sealed class ActiveCode
    {
        public ActiveCode(string code, DateTime expiresUtc) { Code = code; ExpiresUtc = expiresUtc; }
        public string Code;              // 已归一（大写、无分隔符）
        public DateTime ExpiresUtc;
        public int FailedAttempts;
        public bool Consumed;
    }

    private readonly Func<DateTime> _now;
    private readonly object _gate = new();
    private ActiveCode? _active;

    /// <param name="now">时钟注入（测试过期/过期边界用）；默认 UtcNow。</param>
    public PairingService(Func<DateTime>? now = null) => _now = now ?? (() => DateTime.UtcNow);

    /// <summary>签发新配对码（同时作废旧码——单活跃原则，防止历史码堆积成旁路）。返回码原文（大写 8 字符）。</summary>
    public string IssueCode()
    {
        var bytes = CryptoCompat.SecureRandomBytes(CodeLength);
        var chars = new char[CodeLength];
        for (var i = 0; i < CodeLength; i++) chars[i] = Alphabet[bytes[i] % Alphabet.Length];
        var code = new string(chars);
        lock (_gate)
        {
            _active = new ActiveCode(code, _now() + Ttl);
        }
        return code;
    }

    /// <summary>
    /// 校验并消费配对码。true=有效（本码立即作废，一次性）；false=无效（不存在/过期/已用/错误次数耗尽）。
    /// 失败计次在「码存在且未过期」时累计：防同一码在线穷举；不存在/已过期的码不计次（它们本就无效）。
    /// 比对用常量时间（FixedTimeEquals）——与管道 Token 门同一卫生标准。
    /// </summary>
    public bool TryConsume(string? code)
    {
        var normalized = Normalize(code);
        if (normalized.Length == 0) return false;
        lock (_gate)
        {
            if (_active is null) return false;
            var a = _active;
            if (_now() >= a.ExpiresUtc) { _active = null; return false; }
            if (a.Consumed) return false;
            var presented = System.Text.Encoding.UTF8.GetBytes(normalized);
            var expected = System.Text.Encoding.UTF8.GetBytes(a.Code);
            if (!CryptoCompat.FixedTimeEquals(presented, expected))
            {
                a.FailedAttempts++;
                if (a.FailedAttempts >= MaxFailedAttempts) _active = null; // 爆破闸门：作废整码
                return false;
            }
            a.Consumed = true; // 一次性：成功即作废（保留记录至过期/被新码替换，重放直接拒绝）
            return true;
        }
    }

    /// <summary>当前活跃配对码的只读快照：码原文、过期时刻（UTC）、剩余可输错次数。</summary>
    public sealed record PairingCodeInfo(string Code, DateTime ExpiresUtc, int RemainingAttempts);

    /// <summary>
    /// 只读查看当前活跃配对码（GUIS-08）：不签发、不作废、不计次——向导重开「显示配对码」窗口时回显
    /// 已签发的码用；重新走 pair.code 会作废旧码，对端正输入到一半的码随之作废，是破坏性副作用。
    /// null=当前没有可用码（从未签发 / 已过期 / 已被使用 / 输错次数耗尽）。过期判定顺带清理过期态。
    /// </summary>
    public PairingCodeInfo? PeekActiveCode()
    {
        lock (_gate)
        {
            var a = _active;
            if (a is null) return null;
            if (_now() >= a.ExpiresUtc) { _active = null; return null; }
            if (a.Consumed) return null;
            return new PairingCodeInfo(a.Code, a.ExpiresUtc, MaxFailedAttempts - a.FailedAttempts);
        }
    }

    /// <summary>归一化：去空白、去展示分隔符、转大写。用户从弹窗复制「XXXX-XXXX」或手输小写都应通过。</summary>
    private static string Normalize(string? code) =>
        (code ?? "").Replace("-", "").Replace(" ", "").Trim().ToUpperInvariant();
}
