using System.Text;
using System.Text.Json.Nodes;

namespace TiaMcp.Server;

/// <summary>
/// Server 侧策略（环境变量，见 docs/内部协议-v0.2.md 策略表）。
/// Server 是第一道门：只读、允许根、输入上限、在线/下载/强制禁用、Safety 硬拒绝
/// 都在转发 Worker 之前执行；Worker 仍做自己的校验（纵深防御）。
/// 本轮在线/下载/强制真实执行不开放：即使对应开关为 1，Server 仍拒绝执行类请求。
/// Safety/F 域写入与安全下载不受任何开关放行，硬拒绝。
/// </summary>
public sealed class ServerPolicy
{
    public bool AllowMock { get; private init; }
    public bool ReadOnly { get; private init; }
    public IReadOnlyList<string> AllowedRoots { get; private init; } = Array.Empty<string>();
    public int MaxProjectCopyMb { get; private init; }
    public int MaxInputKb { get; private init; }
    public bool AllowOnline { get; private init; }
    public bool AllowDownload { get; private init; }
    public bool AllowForce { get; private init; }
    public int SessionTtlMin { get; private init; }
    public int MaxQueue { get; private init; }
    public int PlanTtlSec { get; private init; }
    public int TimeoutSec { get; private init; }
    public int MaxResponseKb { get; private init; }
    /// <summary>传输方式：stdio（默认，本地 Host 拉起）或 http（远程模式，见 HttpTransport）。</summary>
    public string Transport { get; private init; } = "stdio";
    /// <summary>远程（HTTP）模式：在线/下载/强制被强制关闭，环境变量不能放宽。</summary>
    public bool RemoteMode { get; private init; }
    /// <summary>串行门排队等待上限（秒）；未配置时等于 TimeoutSec，保持 stdio 旧行为。</summary>
    public int QueueTimeoutSec { get; private init; }

    public long MaxInputBytes => (long)MaxInputKb * 1024;
    public long MaxResponseBytes => (long)MaxResponseKb * 1024;
    /// <summary>单条 Worker 请求行上限：文本输入上限 + 元数据余量。</summary>
    public long MaxRequestBytes => MaxInputBytes + 256 * 1024;

    public static ServerPolicy FromEnvironment(bool remoteMode = false)
    {
        var timeoutSec = EnvInt("TIA_MCP_TIMEOUT_SEC", 600, 1, 86_400);
        return new ServerPolicy
        {
            AllowMock = EnvBool("TIA_MCP_ALLOW_MOCK"),
            ReadOnly = EnvBool("TIA_MCP_READ_ONLY"),
            AllowedRoots = ParseRoots(Environment.GetEnvironmentVariable("TIA_MCP_ALLOWED_ROOTS")),
            MaxProjectCopyMb = EnvInt("TIA_MCP_MAX_PROJECT_COPY_MB", 2048, 1, 1_048_576),
            MaxInputKb = EnvInt("TIA_MCP_MAX_INPUT_KB", 1024, 1, 65_536),
            AllowOnline = !remoteMode && EnvBool("TIA_MCP_ALLOW_ONLINE"),
            AllowDownload = !remoteMode && EnvBool("TIA_MCP_ALLOW_DOWNLOAD"),
            AllowForce = !remoteMode && EnvBool("TIA_MCP_ALLOW_FORCE"),
            SessionTtlMin = EnvInt("TIA_MCP_SESSION_TTL_MIN", 240, 1, 100_080),
            MaxQueue = EnvInt("TIA_MCP_MAX_QUEUE", 8, 0, 1024),
            PlanTtlSec = EnvInt("TIA_MCP_PLAN_TTL_SEC", 900, 10, 86_400),
            TimeoutSec = timeoutSec,
            MaxResponseKb = EnvInt("TIA_MCP_MAX_RESPONSE_KB", 16_384, 64, 262_144),
            Transport = remoteMode ? "http" : "stdio",
            RemoteMode = remoteMode,
            QueueTimeoutSec = EnvInt("TIA_MCP_QUEUE_TIMEOUT_SEC", timeoutSec, 1, 86_400)
        };
    }

    private static bool EnvBool(string name)
    {
        var v = Environment.GetEnvironmentVariable(name)?.Trim();
        return v is "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase)
               || string.Equals(v, "yes", StringComparison.OrdinalIgnoreCase);
    }

    private static int EnvInt(string name, int fallback, int min, int max)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (!int.TryParse(raw, out var v)) return fallback;
        return Math.Clamp(v, min, max);
    }

    private static IReadOnlyList<string> ParseRoots(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
        var roots = new List<string>();
        foreach (var part in raw.Split(';'))
        {
            var p = part.Trim();
            if (p.Length == 0) continue;
            try { roots.Add(NormalizePath(p)); } catch { /* 忽略无法规范化的根 */ }
        }
        return roots;
    }

    /// <summary>规范化为绝对路径（不访问文件系统解析符号链接）。</summary>
    public static string NormalizePath(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        var root = Path.GetPathRoot(full) ?? "";
        if (full.Length > root.Length)
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full;
    }

    public JsonObject ToJson() => new()
    {
        ["allowMock"] = AllowMock,
        ["readOnly"] = ReadOnly,
        ["allowedRoots"] = JsonRead.Strings(AllowedRoots),
        ["maxProjectCopyMb"] = MaxProjectCopyMb,
        ["maxInputKb"] = MaxInputKb,
        ["maxResponseKb"] = MaxResponseKb,
        ["allowOnline"] = AllowOnline,
        ["allowDownload"] = AllowDownload,
        ["allowForce"] = AllowForce,
        ["onlineExecution"] = "disabled-this-run",
        ["downloadExecution"] = "disabled-this-run",
        ["forceExecution"] = "disabled-this-run",
        ["safetyWrite"] = "hard-denied",
        ["safetyDownload"] = "hard-denied",
        ["transport"] = Transport,
        ["remoteMode"] = RemoteMode,
        ["queueTimeoutSec"] = QueueTimeoutSec,
        ["sessionTtlMin"] = SessionTtlMin,
        ["maxQueue"] = MaxQueue,
        ["planTtlSec"] = PlanTtlSec,
        ["timeoutSec"] = TimeoutSec
    };

    // ---------- 强制检查 ----------

    /// <summary>只读模式：拒绝工程写。project_open（沙箱副本）、operation_plan（不改工程）由调用方豁免。</summary>
    public void CheckWritable(string operation, string risk)
    {
        if (ReadOnly && TiaContract.RiskLevel(risk) > 0)
            throw TiaErrorException.PolicyDenied(
                $"只读模式（TIA_MCP_READ_ONLY=1）拒绝写操作 {operation}（风险 {risk}）。",
                new JsonObject { ["operation"] = operation, ["risk"] = risk, ["readOnly"] = true });
    }

    public void CheckInputSize(string? text, string field)
    {
        if (text is null) return;
        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes > MaxInputBytes)
            throw TiaErrorException.Validation(
                $"{field} 输入 {bytes} 字节超过上限 {MaxInputBytes} 字节（TIA_MCP_MAX_INPUT_KB={MaxInputKb}）。",
                new JsonObject { ["field"] = field, ["bytes"] = bytes, ["maxBytes"] = MaxInputBytes });
    }

    /// <summary>
    /// 路径必须为绝对路径、无 .. 段；配置了允许根时必须位于某个根之内。
    /// 返回规范化路径。
    /// </summary>
    public string CheckPath(string path, string field)
    {
        Validation.CheckNoTraversal(path, field);
        if (!Path.IsPathRooted(path) && !IsWindowsDrivePath(path))
            throw TiaErrorException.Validation($"{field} 必须是绝对路径：{path}",
                new JsonObject { ["field"] = field });
        string normalized;
        try { normalized = NormalizePath(path); }
        catch (Exception ex)
        {
            throw TiaErrorException.Validation($"{field} 路径无效：{ex.Message}",
                new JsonObject { ["field"] = field });
        }
        if (AllowedRoots.Count > 0 && !AllowedRoots.Any(r => IsUnderRoot(normalized, r)))
            throw TiaErrorException.PolicyDenied(
                $"{field} 不在允许的项目根内（TIA_MCP_ALLOWED_ROOTS）：{normalized}",
                new JsonObject
                {
                    ["field"] = field,
                    ["path"] = normalized,
                    ["allowedRoots"] = JsonRead.Strings(AllowedRoots)
                });
        return normalized;
    }

    private static bool IsWindowsDrivePath(string path) =>
        path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/');

    private static bool IsUnderRoot(string path, string root)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(path, root, cmp)) return true;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) || root.EndsWith(Path.AltDirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        // Windows 路径在 Linux 上规范化时分隔符不同，做一次归一比较
        var p = path.Replace('\\', '/');
        var r = prefix.Replace('\\', '/');
        return p.StartsWith(r, cmp) || path.StartsWith(prefix, cmp);
    }

    /// <summary>
    /// 扫描计划/应用的结构化字段与参数 JSON，拦截 Safety、在线、下载、强制与凭据类成员。
    /// 只看结构化字段（kind/action/domain/member/目标路径段）与参数的键名/$enum/$objectPath，
    /// 不对自由文本做关键词误杀。
    /// </summary>
    public void ScreenOperation(string? kind, string? action, string? domain, string? member,
        IReadOnlyList<string>? targetPath, JsonNode? value, JsonNode? arguments, JsonNode? parameters)
    {
        var fields = new List<string>();
        foreach (var f in new[] { kind, action, domain, member })
            if (!string.IsNullOrWhiteSpace(f)) fields.Add(f!);
        if (targetPath != null) fields.AddRange(targetPath);

        foreach (var f in fields)
        {
            if (Validation.IsSafetyToken(f))
                throw TiaErrorException.SafetyDenied(
                    $"Safety/F 域写入硬拒绝（命中：{f}）。请走人工 TIA Portal 安全流程。",
                    new JsonObject { ["matched"] = f, ["risk"] = "R4" });
            if (Validation.IsForbiddenMember(f))
                throw TiaErrorException.PolicyDenied(
                    $"禁止访问内部/凭据成员：{f}",
                    new JsonObject { ["matched"] = f });
        }

        foreach (var f in fields)
        {
            var lower = f.ToLowerInvariant();
            if (lower.Contains("download"))
                throw TiaErrorException.PolicyDenied(
                    "下载执行本轮不开放（TIA_MCP_ALLOW_DOWNLOAD 不放行真实下载；安全下载永远硬拒绝）。",
                    new JsonObject { ["matched"] = f, ["risk"] = "R3" });
            if (lower.Contains("online") || lower.Contains("force") || lower.Contains("forcing"))
                throw TiaErrorException.PolicyDenied(
                    "在线/强制执行本轮不开放（Runtime API 为独立面，不在本 Server 内）。",
                    new JsonObject { ["matched"] = f, ["risk"] = "R3" });
        }

        ScreenJson(value);
        ScreenJson(arguments);
        ScreenJson(parameters);
        CheckParamPaths(parameters, action);
    }

    private void ScreenJson(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, val) in obj)
                {
                    if (Validation.IsSafetyToken(key))
                        throw TiaErrorException.SafetyDenied(
                            $"Safety/F 域写入硬拒绝（参数键：{key}）。请走人工 TIA Portal 安全流程。",
                            new JsonObject { ["matched"] = key, ["risk"] = "R4" });
                    if (Validation.IsForbiddenMember(key))
                        throw TiaErrorException.PolicyDenied(
                            $"禁止传递凭据/内部成员参数：{key}",
                            new JsonObject { ["matched"] = key });
                    if (key == "$enum" && val is JsonValue ev && ev.TryGetValue<string>(out var enumType))
                    {
                        if (Validation.IsSafetyToken(enumType))
                            throw TiaErrorException.SafetyDenied(
                                $"Safety 枚举硬拒绝：{enumType}",
                                new JsonObject { ["matched"] = enumType, ["risk"] = "R4" });
                        var lt = enumType.ToLowerInvariant();
                        if (lt.Contains("download") || lt.Contains("online") || lt.Contains("force"))
                            throw TiaErrorException.PolicyDenied(
                                $"在线/下载/强制相关枚举本轮不开放：{enumType}",
                                new JsonObject { ["matched"] = enumType, ["risk"] = "R3" });
                    }
                    if (key == "$objectPath" && val is JsonArray pathArr)
                    {
                        foreach (var seg in pathArr)
                        {
                            if (seg is JsonValue sv && sv.TryGetValue<string>(out var s))
                            {
                                if (Validation.IsSafetyToken(s))
                                    throw TiaErrorException.SafetyDenied(
                                        $"Safety/F 域对象引用硬拒绝：{s}",
                                        new JsonObject { ["matched"] = s, ["risk"] = "R4" });
                                if (Validation.IsForbiddenMember(s))
                                    throw TiaErrorException.PolicyDenied(
                                        $"禁止引用内部/凭据成员：{s}",
                                        new JsonObject { ["matched"] = s });
                            }
                        }
                    }
                    ScreenJson(val);
                }
                break;
            case JsonArray arr:
                foreach (var item in arr) ScreenJson(item);
                break;
        }
    }

    /// <summary>import/export 等动作的参数里，路径类键必须绝对且位于允许根内。</summary>
    private void CheckParamPaths(JsonNode? node, string? action)
    {
        var strict = action is "import" or "export" or "instantiate_library";
        Walk(node);

        void Walk(JsonNode? n)
        {
            switch (n)
            {
                case JsonObject obj:
                    foreach (var (key, val) in obj)
                    {
                        if (val is JsonValue v && v.TryGetValue<string>(out var s)
                            && IsPathKey(key) && s.Length > 0)
                        {
                            if (Path.IsPathRooted(s) || IsWindowsDrivePath(s))
                                CheckPath(s, $"params.{key}");
                            else if (strict)
                                throw TiaErrorException.Validation(
                                    $"params.{key} 必须是绝对路径：{s}",
                                    new JsonObject { ["field"] = $"params.{key}" });
                            else
                                Validation.CheckNoTraversal(s, $"params.{key}");
                        }
                        Walk(val);
                    }
                    break;
                case JsonArray arr:
                    foreach (var item in arr) Walk(item);
                    break;
            }
        }
    }

    private static bool IsPathKey(string key)
    {
        var k = key.ToLowerInvariant();
        return k is "path" or "directory" or "dir" or "file" or "filepath" or "filename"
               or "exportpath" or "importpath" or "sourcepath" or "targetpath" or "outputpath"
               || k.EndsWith("path", StringComparison.Ordinal);
    }
}
