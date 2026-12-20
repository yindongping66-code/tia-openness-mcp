using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using TiaMcp.Server;

var builder = Host.CreateApplicationBuilder(args);

// stdio 传输下 stdout 只能走 MCP 协议，所有日志强制到 stderr
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

builder.Services.AddSingleton<WorkerClient>();
builder.Services.AddSingleton<TiaTools>();
builder.Services.AddSingleton<TiaPrompts>();
builder.Services.AddSingleton<TiaResources>();
builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation
        {
            Name = TiaContract.ServerName,
            Title = "TIA Portal Openness MCP",
            Version = TiaContract.ProductVersion,
            Description =
                "Siemens TIA Portal V20 Openness MCP 网关（v0.2.0-dev）：工程探查、SCL 编程闭环、" +
                "硬件/网络/工艺/驱动/HMI/库清单、对象浏览与计划/应用/回滚。" +
                "V21 仅版本探测与双宿主架构预留；Safety 硬拒绝；在线/下载/强制本轮不开放；Runtime API 独立。"
        };
        options.ServerInstructions =
            "先调用 tia_capabilities 确认 mode（real/mock）与策略；mock 结果只是模拟。" +
            "写操作分级 R0-R4：R2 先 tia_operation_plan 看 preview 再 confirm=true 应用；" +
            "R3 在线/下载/强制本轮不开放；R4 Safety 硬拒绝转人工流程。" +
            "工具返回 JSON 信封，先看 ok/mode/mock/risk/warnings，ok=false 时读 error 与 outcomeUnknown。";
    })
    .WithStdioServerTransport()
    .WithToolsFromAssembly()
    .WithPromptsFromAssembly()
    .WithResourcesFromAssembly();

await builder.Build().RunAsync();
