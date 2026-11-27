using Xunit;

// GUI 测试共用一条 STA 线程与进程级状态（配置目录环境变量、消息框拦截钩子），类之间不能并行
[assembly: CollectionBehavior(DisableTestParallelization = true)]
