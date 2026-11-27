using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

// 指定测试框架入口：xunit 在发现/执行任何测试之前构造它（类定义见下）
[assembly: TestFramework("Ha.Tests.HotHaTestFramework", "Ha.Tests")]

namespace Ha.Tests;

/// <summary>
/// 测试框架入口：xunit 在发现/执行任何测试之前构造本类（文件顶部的 [assembly: TestFramework] 指定），
/// 在这里建立进程级默认隔离（见 TestEnv）。net10 与 net48 两轨用同一入口——.NET Framework 上模块初始化器
/// 何时执行由 CLR 实现决定（懒执行，不保证早于首个用例），不能当入口用。
/// </summary>
public sealed class HotHaTestFramework : XunitTestFramework
{
    public HotHaTestFramework(IMessageSink messageSink) : base(messageSink)
    {
        TestEnv.EnsureProcessIsolation();
    }
}
