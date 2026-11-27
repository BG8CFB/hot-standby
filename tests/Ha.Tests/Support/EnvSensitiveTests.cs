using Xunit;

namespace Ha.Tests;

/// <summary>环境敏感测试串行集合：这些类读写进程级环境变量（HOTHA_CONFIG_DIR/HOTHA_TOKEN）
/// 或依赖 NodeStateStore 的进程内共享状态（ephemeral Token），并行运行会互相污染 Token 解析
/// （实测教训：PairingTokenTests 并行改 HOTHA_CONFIG_DIR 导致引擎集成测试心跳 HMAC 互拒、
/// 管道鉴权测试两侧 Token 不一致）。同一 Collection 内串行执行。</summary>
[CollectionDefinition("EnvSensitive")]
public class EnvSensitiveCollection { }
