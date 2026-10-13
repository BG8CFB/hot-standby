// FileSyncProvider 传输链路隔离探针：起一个 TransferServer（真实 HTTP）+ 一对目录，
// 直接驱动 Provider（Primary）写文件→验证对端目录收到。绕开引擎变量，专查 Provider↔TransferServer 接线。
using Ha.Net.Transfer;
using Ha.Core.Contracts;
using Ha.Core.Models;
using Ha.Sync.Files;

var baseDir = Path.Combine(Path.GetTempPath(), "hotha-probe-" + Guid.NewGuid().ToString("N")[..8]);
var dataA = Path.Combine(baseDir, "dataA");
var dataB = Path.Combine(baseDir, "dataB");
Directory.CreateDirectory(dataA);
Directory.CreateDirectory(dataB);

// 1) 起 TransferServer 模拟对端（收文件落 dataB 所在机器=本机）
var server = new TransferServer(27411, "probe-token");
server.Start();

// 2) 配置 SyncRuntime 指向"对端"（本机 27411）
SyncRuntime.Configure(new TransferClient("127.0.0.1", 27411, "probe-token"), "127.0.0.1", "PROBE-A");

// 3) Provider 以 Primary 启动
var provider = new FileSyncProvider();
var job = new SyncJobDefinition
{
    Id = "probe-job",
    Kind = SyncKind.Files,
    Name = "探针任务",
    Enabled = true,
    Settings = new Dictionary<string, string>
    {
        ["sourceDir"] = dataA,   // camelCase（GUI 契约）
        ["targetDir"] = dataB
    }
};

var verr = provider.ValidateSettings(job, onPrimary: true);
Console.WriteLine($"Validate: {verr ?? "OK"}");

var initErr = await provider.InitialSyncAsync(job, NodeRole.Primary, CancellationToken.None);
Console.WriteLine($"InitialSync: {initErr ?? "OK"}");

await provider.StartAsync(job, NodeRole.Primary, CancellationToken.None);
Console.WriteLine("Started(Primary)");

// 4) 写文件 → 等传播
var probe = Path.Combine(dataA, "probe-file.txt");
await File.WriteAllTextAsync(probe, "probe-content");

var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(25);
var ok = false;
while (DateTime.UtcNow < deadline)
{
    await Task.Delay(1000);
    var st = provider.GetStatus("probe-job");
    if (File.Exists(Path.Combine(dataB, "probe-file.txt"))) { ok = true; break; }
    if ((DateTime.UtcNow - deadline).TotalSeconds > -10)
        Console.WriteLine($"  status={st.State} lag={st.Lag} err={st.LastError}");
}

Console.WriteLine(ok ? "[PASS] 文件传播到对端目录" : "[FAIL] 未收到文件");
var status = provider.GetStatus("probe-job");
Console.WriteLine($"最终状态: {status.State} / {status.Lag} / {status.LastError}");

await provider.StopAsync(job);
await server.DisposeAsync();
try { Directory.Delete(baseDir, true); } catch { }
return ok ? 0 : 1;
