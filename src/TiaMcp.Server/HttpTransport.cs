using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace TiaMcp.Server;

/// <summary>
/// HTTP（远程）传输的启动选项与安全中间件（P1）。
///
/// 边界（见 docs/部署与调用说明.md「HTTP 远程模式」）：
/// - 只绑定 127.0.0.1，拒绝任何非回环绑定配置；对外暴露靠 tailscale serve（P2，未做）。
/// - Bearer 密钥必填（TIA_MCP_API_KEY），缺失/过短拒绝启动；常量时间比较。
/// - 可选 Host 白名单（TIA_MCP_ALLOWED_HOSTS），不开 CORS，防 DNS rebinding。
/// - 审计日志只记时间/请求 ID/方法/工具名/状态/耗时，绝不记参数、密钥或工程内容。
/// - 远程模式下在线/下载/强制由 ServerPolicy 强制关闭，环境变量不能放宽。
/// 本文件不提供任何任意命令/脚本执行能力；HTTP 只是已有 MCP 工具的另一种传输。
/// </summary>
public sealed class HttpTransportOptions
{
    public required int Port { get; init; }
    public required string ApiKey { get; init; }
    public required IReadOnlyList<string> AllowedHosts { get; init; }
    public required string AuditLogPath { get; init; }

    /// <summary>
    /// 解析传输模式：--http 或 TIA_MCP_TRANSPORT=http 进入 HTTP 模式（返回选项）；
    /// 未指定返回 null（stdio 默认）；配置非法时 error 非空、返回 null，调用方应退出。
    /// </summary>
    public static HttpTransportOptions? TryParse(string[] args, out string? error)
    {
        error = null;
        var transport = Environment.GetEnvironmentVariable("TIA_MCP_TRANSPORT")?.Trim();
        var http = args.Any(a => string.Equals(a, "--http", StringComparison.OrdinalIgnoreCase))
                   || string.Equals(transport, "http", StringComparison.OrdinalIgnoreCase);
        if (!http)
        {
            if (!string.IsNullOrEmpty(transport)
                && !string.Equals(transport, "stdio", StringComparison.OrdinalIgnoreCase))
                error = $"TIA_MCP_TRANSPORT 只支持 stdio 或 http，当前值无效。";
            return null;
        }

        var bind = Environment.GetEnvironmentVariable("TIA_MCP_HTTP_BIND")?.Trim();
        if (!string.IsNullOrEmpty(bind)
            && bind is not ("127.0.0.1" or "localhost" or "::1" or "[::1]"))
        {
            error = "HTTP 模式只允许绑定回环地址 127.0.0.1，拒绝非回环绑定配置（TIA_MCP_HTTP_BIND）。" +
                    "对外暴露请用 tailscale serve 转发到 127.0.0.1。";
            return null;
        }

        var port = 8765;
        var portRaw = Environment.GetEnvironmentVariable("TIA_MCP_HTTP_PORT")?.Trim();
        if (!string.IsNullOrEmpty(portRaw)
            && (!int.TryParse(portRaw, out port) || port is < 1 or > 65535))
        {
            error = "TIA_MCP_HTTP_PORT 必须是 1-65535 的整数。";
            return null;
        }

        var apiKey = Environment.GetEnvironmentVariable("TIA_MCP_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Trim().Length < 16)
        {
            error = "HTTP 模式必须设置 TIA_MCP_API_KEY（至少 16 个字符的随机密钥），未设置则拒绝启动。";
            return null;
        }

        var hosts = (Environment.GetEnvironmentVariable("TIA_MCP_ALLOWED_HOSTS") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(h => h.ToLowerInvariant())
            .ToArray();

        var audit = Environment.GetEnvironmentVariable("TIA_MCP_AUDIT_LOG")?.Trim();
        if (string.IsNullOrEmpty(audit))
            audit = Path.Combine("logs", "audit.log");

        return new HttpTransportOptions
        {
            Port = port,
            ApiKey = apiKey.Trim(),
            AllowedHosts = hosts,
            AuditLogPath = audit
        };
    }
}

/// <summary>追加式审计日志：每行一个 JSON 对象。写入失败只报 stderr，不中断工具调用。</summary>
public sealed class AuditLog
{
    private readonly string _path;
    private readonly object _lock = new();

    public AuditLog(string path) => _path = path;

    public void Write(JsonObject entry)
    {
        try
        {
            lock (_lock)
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(_path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(_path, entry.ToJsonString() + "\n", Encoding.UTF8);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[tia-mcp] 审计日志写入失败：{ex.Message}");
        }
    }
}

public static class HttpTransportMiddleware
{
    /// <summary>Host 白名单 + Bearer 鉴权 + 审计。适用于 /mcp 与 /healthz 全部路径。</summary>
    public static IApplicationBuilder UseTiaHttpSecurity(
        this IApplicationBuilder app, HttpTransportOptions options, AuditLog audit)
    {
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(options.ApiKey));
        return app.Use(async (context, next) =>
        {
            var stopwatch = Stopwatch.StartNew();
            string? rpcMethod = null;
            string? toolName = null;
            string? rpcId = null;

            if (HttpMethods.IsPost(context.Request.Method)
                && context.Request.Path.StartsWithSegments("/mcp"))
            {
                // 只读一小段请求体提取 method/tool/id 供审计，随后复位给 MCP 传输层；
                // 参数内容绝不进入审计日志。
                context.Request.EnableBuffering();
                try
                {
                    using var reader = new StreamReader(
                        context.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
                        bufferSize: 4096, leaveOpen: true);
                    var buffer = new char[64 * 1024];
                    var read = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
                    var text = new string(buffer, 0, read);
                    if (JsonNode.Parse(text) is JsonObject rpc)
                    {
                        rpcMethod = JsonRead.GetString(rpc, "method");
                        rpcId = rpc["id"]?.ToJsonString();
                        if (rpcMethod == "tools/call" && rpc["params"] is JsonObject p)
                            toolName = JsonRead.GetString(p, "name");
                    }
                }
                catch
                {
                    // 审计解析失败不影响请求本身；method 记为 unknown。
                }
                finally
                {
                    context.Request.Body.Position = 0;
                }
            }

            var status = 200;
            try
            {
                if (options.AllowedHosts.Count > 0
                    && !options.AllowedHosts.Contains(
                        (context.Request.Host.Host ?? "").ToLowerInvariant()))
                {
                    status = StatusCodes.Status403Forbidden;
                    context.Response.StatusCode = status;
                    await context.Response.WriteAsJsonAsync(new { error = "host not allowed" });
                    return;
                }

                if (!IsAuthorized(context.Request, expectedHash))
                {
                    status = StatusCodes.Status401Unauthorized;
                    context.Response.StatusCode = status;
                    context.Response.Headers.WWWAuthenticate = "Bearer";
                    await context.Response.WriteAsJsonAsync(new { error = "unauthorized" });
                    return;
                }

                await next(context);
                status = context.Response.StatusCode;
            }
            finally
            {
                stopwatch.Stop();
                audit.Write(new JsonObject
                {
                    ["ts"] = DateTimeOffset.UtcNow.ToString("o"),
                    ["requestId"] = rpcId ?? context.TraceIdentifier,
                    ["path"] = context.Request.Path.Value,
                    ["method"] = rpcMethod,
                    ["tool"] = toolName,
                    ["status"] = status,
                    ["durationMs"] = stopwatch.ElapsedMilliseconds
                });
            }
        });
    }

    private static bool IsAuthorized(HttpRequest request, byte[] expectedHash)
    {
        var header = request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var presented = header[prefix.Length..].Trim();
        if (presented.Length == 0) return false;
        // 先哈希再常量时间比较，避免长度/前缀时序泄漏。
        var presentedHash = SHA256.HashData(Encoding.UTF8.GetBytes(presented));
        return CryptographicOperations.FixedTimeEquals(presentedHash, expectedHash);
    }
}
