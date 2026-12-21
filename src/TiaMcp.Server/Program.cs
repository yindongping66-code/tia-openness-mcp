using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TiaMcp.Server;

// 传输模式：默认 stdio（本地 MCP Host 拉起子进程）；--http 或 TIA_MCP_TRANSPORT=http
// 进入 Streamable HTTP 远程模式（只绑定 127.0.0.1 + Bearer 鉴权，见 HttpTransport.cs）。
var httpOptions = HttpTransportOptions.TryParse(args, out var parseError);
if (parseError is not null)
{
    Console.Error.WriteLine("[tia-mcp] 启动配置错误：" + parseError);
    return 2;
}

static void ConfigureMcp(McpServerOptions options)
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
}

static void AddTiaServices(IServiceCollection services, bool remoteMode)
{
    // 工厂注册让容器负责 Dispose（关闭 Worker 子进程）。
    services.AddSingleton(_ => new WorkerClient(remoteMode));
    services.AddSingleton<TiaTools>();
    services.AddSingleton<TiaPrompts>();
    services.AddSingleton<TiaResources>();
}

if (httpOptions is null)
{
    var builder = Host.CreateApplicationBuilder(args);

    // stdio 传输下 stdout 只能走 MCP 协议，所有日志强制到 stderr
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

    AddTiaServices(builder.Services, remoteMode: false);
    builder.Services
        .AddMcpServer(ConfigureMcp)
        .WithStdioServerTransport()
        .WithToolsFromAssembly()
        .WithPromptsFromAssembly()
        .WithResourcesFromAssembly();

    await builder.Build().RunAsync();
    return 0;
}
else
{
    // 不把 --http 等参数传给 WebApplication 的配置系统。
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions());
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
    // 只绑定回环：对外暴露靠 tailscale serve 转发（P2），本进程永不监听局域网/公网。
    builder.WebHost.UseUrls($"http://127.0.0.1:{httpOptions.Port}");

    AddTiaServices(builder.Services, remoteMode: true);
    builder.Services
        .AddMcpServer(ConfigureMcp)
        .WithHttpTransport(options => options.Stateless = true)
        .WithToolsFromAssembly()
        .WithPromptsFromAssembly()
        .WithResourcesFromAssembly();

    var app = builder.Build();
    app.UseTiaHttpSecurity(httpOptions, new AuditLog(httpOptions.AuditLogPath));
    app.MapGet("/healthz", () => Results.Json(new
    {
        ok = true,
        version = TiaContract.ProductVersion,
        transport = "http"
    }));
    app.MapMcp("/mcp");

    Console.Error.WriteLine(
        $"[tia-mcp] HTTP 模式监听 http://127.0.0.1:{httpOptions.Port}/mcp（Bearer 鉴权，远程策略：在线/下载/强制强制关闭）");
    await app.RunAsync();
    return 0;
}
