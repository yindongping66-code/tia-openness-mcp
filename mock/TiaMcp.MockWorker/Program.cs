using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// MockWorker v0.2：与 TiaMcp.Worker 相同的 stdio JSON-RPC 协议（docs/内部协议-v0.2.md），
// 用内存假对象图实现全部方法。每个结果都带 mock:true / mode:"mock"，绝不冒充真实 TIA。
// stdout 只走协议（一行一个 JSON-RPC 响应），日志全部 stderr。

var host = new MockHost();
var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
var writeLock = new object();

void WriteResponse(JsonNode? id, JsonObject result)
{
    var resp = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };
    lock (writeLock) stdout.WriteLine(resp.ToJsonString());
}
void WriteError(JsonNode? id, RpcException ex)
{
    var resp = new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject
        {
            ["code"] = ex.NumericCode,
            ["message"] = ex.Message,
            ["data"] = new JsonObject
            {
                ["code"] = ex.Code,
                ["message"] = ex.Message,
                ["retryable"] = ex.Retryable,
                ["outcomeUnknown"] = ex.OutcomeUnknown,
                ["mock"] = true,
                ["mode"] = "mock",
                ["details"] = ex.Details.DeepClone()
            }
        }
    };
    lock (writeLock) stdout.WriteLine(resp.ToJsonString());
}

Console.Error.WriteLine("[mock-worker] started (v0.2.0-dev, protocol 2, mock)");
string? line;
while ((line = await stdin.ReadLineAsync()) is not null)
{
    if (string.IsNullOrWhiteSpace(line)) continue;
    // Payload 上限：超限不解析整包（仅尽力提取 id 以便回错误），防止无界输入。
    if (Encoding.UTF8.GetByteCount(line) > host.PayloadLimitBytes)
    {
        JsonNode? bigId = null;
        var m = Regex.Match(line[..Math.Min(line.Length, 4096)], "\"id\"\\s*:\\s*(\"[^\"]*\"|-?\\d+)");
        if (m.Success) { try { bigId = JsonNode.Parse(m.Groups[1].Value); } catch { /* ignore */ } }
        WriteError(bigId, new RpcException("POLICY_DENIED",
            $"payload exceeds limit of {host.PayloadLimitBytes} bytes (mock)",
            details: new JsonObject { ["reason"] = "payload_too_large", ["limitBytes"] = host.PayloadLimitBytes }));
        continue;
    }
    JsonNode? req;
    try { req = JsonNode.Parse(line); }
    catch (Exception ex)
    {
        WriteError(null, new RpcException("VALIDATION_ERROR", "invalid JSON: " + ex.Message) { NumericCode = -32700 });
        continue;
    }
    var id = req?["id"];
    var method = req?["method"]?.GetValue<string>();
    if (string.IsNullOrWhiteSpace(method))
    {
        WriteError(id, new RpcException("VALIDATION_ERROR", "method is required") { NumericCode = -32600 });
        continue;
    }
    if (method == "shutdown")
    {
        WriteResponse(id, host.ShutdownResult());
        break;
    }
    try
    {
        // 测试专用：TIA_MCP_MOCK_DELAY_MS 让每次调用（握手除外）延迟，
        // 用于验证 Server 串行门/队列超时。生产 Mock 部署不要设置。
        if (method != "handshake"
            && int.TryParse(Environment.GetEnvironmentVariable("TIA_MCP_MOCK_DELAY_MS"), out var delayMs)
            && delayMs > 0)
            await Task.Delay(delayMs);
        var p = req?["params"] as JsonObject ?? new JsonObject();
        WriteResponse(id, host.Handle(method, p));
    }
    catch (RpcException ex)
    {
        Console.Error.WriteLine("[mock-worker] " + method + " -> " + ex.Code + ": " + ex.Message);
        WriteError(id, ex);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("[mock-worker] ERROR " + method + ": " + ex);
        WriteError(id, new RpcException("INTERNAL_ERROR", ex.GetType().Name + ": " + ex.Message));
    }
}
Console.Error.WriteLine("[mock-worker] exit");

// ---------------------------------------------------------------- errors / policy

sealed class RpcException : Exception
{
    public string Code { get; }
    public bool Retryable { get; init; }
    public bool OutcomeUnknown { get; init; }
    public JsonObject Details { get; }
    public int NumericCode { get; init; }
    public RpcException(string code, string message, bool retryable = false, bool outcomeUnknown = false, JsonObject? details = null)
        : base(message)
    {
        Code = code; Retryable = retryable; OutcomeUnknown = outcomeUnknown;
        Details = details ?? new JsonObject();
        NumericCode = code switch
        {
            "VALIDATION_ERROR" => -32602,
            "POLICY_DENIED" => -32001,
            "SAFETY_DENIED" => -32002,
            "NOT_FOUND" => -32004,
            "AMBIGUOUS_TARGET" => -32005,
            "CONFLICT" => -32009,
            "UNSUPPORTED" => -32010,
            "TIMEOUT_UNKNOWN" => -32011,
            "WORKER_UNAVAILABLE" => -32012,
            _ => -32000
        };
    }
}

sealed class Policy
{
    public bool AllowMock;
    public bool ReadOnly;
    public List<string> AllowedRoots = new();
    public double MaxProjectCopyMb = 2048;
    public double MaxInputKb = 1024;
    public bool AllowOnline;
    public bool AllowDownload;
    public bool AllowForce;
    public double SessionTtlMin = 240;
    public double PlanTtlSec = 900;

    private static bool EnvBool(string name, bool def = false)
    {
        var v = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(v)) return def;
        return v.Trim() is "1" or "true" or "True" or "TRUE" or "yes";
    }
    private static double EnvNum(string name, double def)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return double.TryParse(v, System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out var d) && d > 0 ? d : def;
    }

    public static Policy FromEnv()
    {
        var p = new Policy
        {
            AllowMock = EnvBool("TIA_MCP_ALLOW_MOCK"),
            ReadOnly = EnvBool("TIA_MCP_READ_ONLY"),
            MaxProjectCopyMb = EnvNum("TIA_MCP_MAX_PROJECT_COPY_MB", 2048),
            MaxInputKb = EnvNum("TIA_MCP_MAX_INPUT_KB", 1024),
            AllowOnline = EnvBool("TIA_MCP_ALLOW_ONLINE"),
            AllowDownload = EnvBool("TIA_MCP_ALLOW_DOWNLOAD"),
            AllowForce = EnvBool("TIA_MCP_ALLOW_FORCE"),
            SessionTtlMin = EnvNum("TIA_MCP_SESSION_TTL_MIN", 240),
            PlanTtlSec = EnvNum("TIA_MCP_PLAN_TTL_SEC", 900)
        };
        var roots = Environment.GetEnvironmentVariable("TIA_MCP_ALLOWED_ROOTS");
        if (!string.IsNullOrWhiteSpace(roots))
            p.AllowedRoots = roots.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        return p;
    }

    // handshake 传入的 policy 只能收紧、不能放宽环境策略（取更严格者）。
    public void MergeHandshake(JsonObject? hp)
    {
        if (hp is null) return;
        bool? B(params string[] keys)
        {
            foreach (var k in keys)
                if (hp[k] is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
            return null;
        }
        double? N(params string[] keys)
        {
            foreach (var k in keys)
                if (hp[k] is JsonValue v && v.TryGetValue<double>(out var d) && d > 0) return d;
            return null;
        }
        if (B("readOnly", "read_only", "TIA_MCP_READ_ONLY") == true) ReadOnly = true;
        if (B("allowOnline", "allow_online", "TIA_MCP_ALLOW_ONLINE") == false) AllowOnline = false;
        if (B("allowDownload", "allow_download", "TIA_MCP_ALLOW_DOWNLOAD") == false) AllowDownload = false;
        if (B("allowForce", "allow_force", "TIA_MCP_ALLOW_FORCE") == false) AllowForce = false;
        if (N("maxInputKb", "max_input_kb", "TIA_MCP_MAX_INPUT_KB") is { } mi) MaxInputKb = Math.Min(MaxInputKb, mi);
        if (N("maxProjectCopyMb", "TIA_MCP_MAX_PROJECT_COPY_MB") is { } mc) MaxProjectCopyMb = Math.Min(MaxProjectCopyMb, mc);
        if (N("sessionTtlMin", "session_ttl_min", "TIA_MCP_SESSION_TTL_MIN") is { } st) SessionTtlMin = Math.Min(SessionTtlMin, st);
        if (N("planTtlSec", "plan_ttl_sec", "TIA_MCP_PLAN_TTL_SEC") is { } pt) PlanTtlSec = Math.Min(PlanTtlSec, pt);
        List<string>? roots = null;
        foreach (var k in new[] { "allowedRoots", "allowed_roots", "TIA_MCP_ALLOWED_ROOTS" })
        {
            if (hp[k] is JsonArray arr)
                roots = arr.Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList();
            else if (hp[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0)
                roots = s.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (roots is not null) break;
        }
        if (roots is { Count: > 0 })
        {
            if (AllowedRoots.Count == 0) AllowedRoots = roots;
            else
            {
                // 交集：只保留位于环境根之内的 handshake 根；为空则用不可能命中的根（全拒，不放宽）。
                var inter = roots.Where(r => AllowedRoots.Any(er => MockHost.PathWithin(r, er))).ToList();
                AllowedRoots = inter.Count > 0 ? inter : new List<string> { "\0no-allowed-root" };
            }
        }
    }

    public JsonObject ToJson() => new()
    {
        ["allowMock"] = AllowMock,
        ["readOnly"] = ReadOnly,
        ["allowedRoots"] = MockHost.StrArr(AllowedRoots),
        ["maxProjectCopyMb"] = MaxProjectCopyMb,
        ["maxInputKb"] = MaxInputKb,
        ["allowOnline"] = AllowOnline,
        ["allowDownload"] = AllowDownload,
        ["allowForce"] = AllowForce,
        // v0.2 本轮不实现真实在线/下载/强制执行，Safety 永远硬拒绝（与开关无关）。
        ["onlineExecution"] = false,
        ["downloadExecution"] = false,
        ["forceExecution"] = false,
        ["safetyWrite"] = false,
        ["safetyDownload"] = false,
        ["sessionTtlMin"] = SessionTtlMin,
        ["planTtlSec"] = PlanTtlSec
    };

    public string Fingerprint() => ToJson().ToJsonString();
}

// ---------------------------------------------------------------- host

sealed class MockHost
{
    public const string WorkerVersion = "0.2.0-dev";
    public const int ProtocolVersion = 2;

    private readonly Policy _policy = Policy.FromEnv();
    private readonly Dictionary<string, SessionState> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<JsonObject> _expiredSessions = new();
    private readonly List<JsonObject> _closedSessions = new();
    private readonly Dictionary<string, PlanState> _plans = new(StringComparer.OrdinalIgnoreCase);
    // 幂等缓存（有界 FIFO）：key -> (请求指纹, 首次结果)
    private readonly Dictionary<string, (string Fingerprint, JsonObject Result)> _idem = new(StringComparer.Ordinal);
    private readonly Queue<string> _idemOrder = new();
    private const int IdemCapacity = 256;

    public long PayloadLimitBytes =>
        Math.Min(16L * 1024 * 1024, Math.Max(64L * 1024, (long)((_policy.MaxInputKb * 4 + 256) * 1024)));

    public static readonly string[] AllMethods =
    {
        "handshake", "capabilities", "env_check", "session_list",
        "project_create", "project_open", "project_info", "project_context",
        "list_blocks", "list_tags", "list_types", "create_tags", "export_block",
        "generate_from_scl", "compile", "project_save", "project_close",
        "list_hardware", "list_networks", "list_technology_objects", "catalog_find", "probe_to_network", "list_drives",
        "list_hmi", "list_libraries",
        "object_browse", "object_get", "attribute_get",
        "operation_plan", "operation_apply", "operation_status", "operation_rollback",
        "shutdown"
    };

    private static readonly HashSet<string> WriteMethods = new(StringComparer.Ordinal)
    {
        "project_create", "project_open", "create_tags", "generate_from_scl", "compile",
        "project_save", "project_close", "operation_apply", "operation_rollback"
    };
    // 只读模式下仍允许：建立会话以便读取、编译校验（mock 不落盘）、不保存关闭、计划预览。
    private static readonly HashSet<string> ReadOnlyDenied = new(StringComparer.Ordinal)
    {
        "create_tags", "generate_from_scl", "project_save", "operation_apply", "operation_rollback"
    };

    private static string MethodRisk(string method) => method switch
    {
        "handshake" or "capabilities" or "env_check" or "session_list" or "project_info"
            or "project_context" or "object_browse" or "object_get" or "attribute_get"
            or "operation_status" or "operation_plan" => "R0",
        _ when method.StartsWith("list_") || method == "export_block" => "R0",
        _ => "R1"
    };

    // ---------- small JSON helpers ----------
    public static JsonArray StrArr(IEnumerable<string> items)
    {
        var a = new JsonArray();
        foreach (var i in items) a.Add(i);
        return a;
    }
    internal static string S(JsonObject p, string key, string def = "")
        => p[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : def;
    internal static bool B(JsonObject p, string key, bool def = false)
        => p[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : def;
    internal static bool Has(JsonObject p, string key) => p[key] is not null;
    internal static int I(JsonObject p, string key, int def = 0)
        => p[key] is JsonValue v && v.TryGetValue<double>(out var d) ? (int)d : def;
    internal static JsonNode? Clone(JsonNode? n) => n?.DeepClone();
    internal static string NowIso() => DateTimeOffset.UtcNow.ToString("o");
    internal static string Iso(DateTimeOffset t) => t.ToString("o");
    internal static string NewId128() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    internal static string Sha256Hex(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    internal static RpcException Err(string code, string msg, JsonObject? details = null, bool retryable = false)
        => new(code, msg, retryable, false, details);
    internal static RpcException Validation(string msg, JsonObject? d = null) => Err("VALIDATION_ERROR", msg, d);
    internal static RpcException NotFound(string msg, JsonObject? d = null) => Err("NOT_FOUND", msg, d);
    internal static RpcException Conflict(string msg, JsonObject? d = null) => Err("CONFLICT", msg, d);
    internal static RpcException PolicyDenied(string msg, JsonObject? d = null) => Err("POLICY_DENIED", msg, d);
    internal static RpcException SafetyDenied(string msg, JsonObject? d = null)
    {
        d ??= new JsonObject();
        d["risk"] = "R4";
        d["manualProcedure"] = "Safety/F 域写入与安全下载硬拒绝：请在 TIA Portal 中由具备资质的人员按安全流程人工处理（mock 不执行）。";
        return Err("SAFETY_DENIED", msg, d);
    }
    internal static RpcException Unsupported(string msg, JsonObject? d = null) => Err("UNSUPPORTED", msg, d);

    private JsonObject Base(SessionState? s = null, string risk = "R0", List<string>? warnings = null)
    {
        var o = new JsonObject
        {
            ["ok"] = true,
            ["mock"] = true,
            ["mode"] = "mock",
            ["risk"] = risk,
            ["warnings"] = StrArr(warnings ?? new List<string>())
        };
        if (warnings is { Count: > 0 }) o["warning"] = warnings[0];
        if (s is not null) o["sessionId"] = s.Id;
        return o;
    }

    // ---------- dispatch: _meta / deadline / idempotency / policy ----------
    public JsonObject Handle(string method, JsonObject p)
    {
        if (!AllMethods.Contains(method))
            throw Unsupported("unknown method: " + method,
                new JsonObject { ["method"] = method, ["methods"] = StrArr(AllMethods) });

        var meta = p["_meta"] as JsonObject;
        var operationId = meta is null ? "" : S(meta, "operationId");
        var idemKey = meta is null ? "" : S(meta, "idempotencyKey");
        var isWrite = WriteMethods.Contains(method);

        // 幂等：重复写请求返回首次结果（先于 deadline 检查——已执行的写不因重试过期而改判）。
        string? idemCacheKey = null;
        string? requestFingerprint = null;
        if (isWrite && idemKey.Length > 0)
        {
            var fpObj = (JsonObject)p.DeepClone();
            fpObj.Remove("_meta");
            requestFingerprint = Sha256Hex(method + "\n" + fpObj.ToJsonString());
            idemCacheKey = method + "\n" + idemKey;
            if (_idem.TryGetValue(idemCacheKey, out var hit))
            {
                if (hit.Fingerprint != requestFingerprint)
                    throw Conflict("idempotencyKey reused with different request parameters",
                        new JsonObject { ["idempotencyKey"] = idemKey, ["method"] = method });
                var replay = (JsonObject)hit.Result.DeepClone();
                replay["idempotentReplay"] = true;
                if (operationId.Length > 0) replay["operationId"] = operationId;
                return replay;
            }
        }

        if (isWrite && meta is not null)
        {
            // deadline：已过期的排队写操作不得执行（尚未执行，outcomeUnknown=false）。
            if (meta["deadlineUnixMs"] is JsonValue dv && dv.TryGetValue<double>(out var deadline)
                && deadline > 0 && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > deadline)
                throw new RpcException("TIMEOUT_UNKNOWN",
                    "write request deadline expired before execution; not executed (mock)",
                    retryable: true, outcomeUnknown: false,
                    details: new JsonObject { ["reason"] = "deadline_expired_before_execution", ["deadlineUnixMs"] = deadline });
            var metaRisk = S(meta, "risk");
            if (metaRisk == "R4")
                throw SafetyDenied("R4 (Safety/F) write hard-denied");
            if (metaRisk == "R3")
                throw PolicyDenied("R3 (online/download/force) execution disabled in v0.2 (mock)",
                    new JsonObject { ["risk"] = "R3" });
            if (B(meta, "readOnly") && ReadOnlyDenied.Contains(method))
                throw PolicyDenied("read-only request (_meta.readOnly) denies write method " + method,
                    new JsonObject { ["reason"] = "read_only" });
        }
        if (_policy.ReadOnly && ReadOnlyDenied.Contains(method))
            throw PolicyDenied("TIA_MCP_READ_ONLY=1 denies write method " + method + " (mock)",
                new JsonObject { ["reason"] = "read_only" });

        var result = method switch
        {
            "handshake" => Handshake(p),
            "capabilities" => Capabilities(),
            "env_check" => EnvCheck(),
            "session_list" => SessionList(),
            "project_create" => ProjectCreate(p),
            "project_open" => ProjectOpen(p),
            "project_info" => ProjectInfo(p),
            "project_context" => ProjectContext(p),
            "list_blocks" => ListBlocks(p),
            "list_tags" => ListTags(p),
            "list_types" => ListTypes(p),
            "create_tags" => CreateTags(p),
            "export_block" => ExportBlock(p),
            "generate_from_scl" => GenerateFromScl(p),
            "compile" => Compile(p),
            "project_save" => ProjectSave(p),
            "project_close" => ProjectClose(p),
            "list_hardware" => DomainList(p, "hardware"),
            "catalog_find" => CatalogFind(p),
            "probe_to_network" => ProbeToNetwork(p),
            "list_networks" => DomainList(p, "network"),
            "list_technology_objects" => DomainList(p, "technology"),
            "list_drives" => DomainList(p, "drive"),
            "list_hmi" => DomainList(p, "hmi"),
            "list_libraries" => DomainList(p, "library"),
            "object_browse" => ObjectBrowse(p),
            "object_get" => ObjectGet(p),
            "attribute_get" => AttributeGet(p),
            "operation_plan" => OperationPlan(p),
            "operation_apply" => OperationApply(p),
            "operation_status" => OperationStatus(p),
            "operation_rollback" => OperationRollback(p),
            _ => throw Unsupported("unknown method: " + method)
        };
        result["mock"] = true;
        result["mode"] = "mock";
        if (!Has(result, "ok")) result["ok"] = true;
        if (!Has(result, "warnings")) result["warnings"] = new JsonArray();
        if (!Has(result, "risk")) result["risk"] = MethodRisk(method);
        if (operationId.Length > 0) result["operationId"] = operationId;

        if (idemCacheKey is not null && requestFingerprint is not null)
        {
            _idem[idemCacheKey] = (requestFingerprint, (JsonObject)result.DeepClone());
            _idemOrder.Enqueue(idemCacheKey);
            while (_idemOrder.Count > IdemCapacity)
                _idem.Remove(_idemOrder.Dequeue());
        }
        return result;
    }

    public JsonObject ShutdownResult() => new()
    {
        ["ok"] = true, ["mock"] = true, ["mode"] = "mock",
        ["message"] = "MockWorker shutting down (mock)"
    };

    // ---------- handshake / capabilities / env ----------
    private JsonObject Handshake(JsonObject p)
    {
        var pvNode = p["protocolVersion"];
        int? pv = pvNode switch
        {
            JsonValue v when v.TryGetValue<double>(out var d) => (int)d,
            JsonValue v when v.TryGetValue<string>(out var s) && int.TryParse(s, out var i) => i,
            _ => null
        };
        if (pv is not null && pv != ProtocolVersion)
            throw Validation($"unsupported protocolVersion {pv}; worker supports {ProtocolVersion} (mock)",
                new JsonObject { ["supportedProtocolVersions"] = new JsonArray(ProtocolVersion) });
        _policy.MergeHandshake(p["policy"] as JsonObject);
        var o = Base(risk: "R0");
        o["protocolVersion"] = ProtocolVersion;
        o["workerVersion"] = WorkerVersion;
        o["productVersion"] = WorkerVersion;
        o["tiaVersion"] = "V20 (mock)";
        o["client"] = Clone(p["client"]);
        o["domains"] = StrArr(Domains);
        o["policy"] = _policy.ToJson();
        o["methods"] = StrArr(AllMethods);
        o["message"] = "MockWorker handshake ok — 未连接真实 TIA，所有结果均为 mock";
        return o;
    }

    internal static readonly string[] Domains =
        { "plc", "hardware", "network", "technology", "drive", "hmi", "library", "import_export", "safety" };

    private JsonObject Capabilities()
    {
        var methods = new JsonArray();
        foreach (var m in AllMethods)
            methods.Add(new JsonObject
            {
                ["name"] = m,
                ["risk"] = MethodRisk(m),
                ["write"] = WriteMethods.Contains(m),
                ["readOnly"] = !WriteMethods.Contains(m)
            });
        var o = Base();
        o["protocolVersion"] = ProtocolVersion;
        o["workerVersion"] = WorkerVersion;
        o["productVersion"] = WorkerVersion;
        o["tiaVersion"] = "V20 (mock)";
        o["tiaVersionsDetected"] = new JsonArray("V20 (mock)");
        o["domains"] = StrArr(Domains);
        o["methods"] = methods;
        o["methodNames"] = StrArr(AllMethods);
        o["policy"] = _policy.ToJson();
        o["features"] = new JsonObject
        {
            ["objectGraph"] = true,
            ["operationPlan"] = true,
            ["operationRollback"] = true,
            ["pagination"] = true,
            ["idempotency"] = true,
            ["multiPlc"] = true,
            ["safetyRead"] = true,
            ["safetyWrite"] = false,
            ["online"] = false,
            ["download"] = false,
            ["force"] = false,
            ["safetyDownload"] = false
        };
        o["limits"] = new JsonObject
        {
            ["maxInputKb"] = _policy.MaxInputKb,
            ["payloadLimitBytes"] = PayloadLimitBytes,
            ["sessionTtlMin"] = _policy.SessionTtlMin,
            ["planTtlSec"] = _policy.PlanTtlSec,
            ["maxPageLimit"] = 500
        };
        o["message"] = "MockWorker capabilities (mock; V21/V21.1 仅版本探测预留，不宣称真实支持)";
        return o;
    }

    private JsonObject EnvCheck()
    {
        var o = Base();
        o["tiaVersion"] = "V20 (mock)";
        o["protocolVersion"] = ProtocolVersion;
        o["workerVersion"] = WorkerVersion;
        o["domains"] = StrArr(Domains);
        o["policy"] = _policy.ToJson();
        o["tiaInstalled"] = false;
        o["tiaInstanceRunning"] = false;
        o["checks"] = new JsonArray(
            new JsonObject { ["name"] = "mockWorker", ["ok"] = true, ["detail"] = "MockWorker 运行中（未连接真实 TIA）" },
            new JsonObject { ["name"] = "tiaPortal", ["ok"] = false, ["detail"] = "mock: 未探测/未启动真实 TIA Portal" },
            new JsonObject { ["name"] = "safetyWrite", ["ok"] = false, ["detail"] = "Safety/F 写入硬拒绝 (R4)" },
            new JsonObject { ["name"] = "onlineDownloadForce", ["ok"] = false, ["detail"] = "v0.2 不实现在线/下载/强制执行 (R3 disabled)" });
        o["message"] = "MockWorker 运行中（未连接真实 TIA）";
        return o;
    }

    // ---------- validation / paths / policy checks ----------
    private static readonly Regex IdentRe = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
    private static readonly Regex BlockNameRe = new(@"^[A-Za-z_][A-Za-z0-9_.]*$", RegexOptions.Compiled);
    private static readonly Regex SourceNameRe = new(@"^[A-Za-z0-9_][A-Za-z0-9_.-]*$", RegexOptions.Compiled);
    private static readonly Regex DisplayNameRe = new(@"^[A-Za-z0-9_][A-Za-z0-9_ .-]*$", RegexOptions.Compiled);

    internal static bool IsSafetyName(string name) =>
        name.StartsWith("F_", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("F-", StringComparison.OrdinalIgnoreCase)
        || name.Equals("F_EStop", StringComparison.OrdinalIgnoreCase);

    internal static void ValidateDisplayName(string name, string field)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name != name.Trim()
            || name.Contains("..") || name.Contains('/') || name.Contains('\\')
            || name.Any(char.IsControl) || !DisplayNameRe.IsMatch(name)
            || name.EndsWith('.') || name.EndsWith(' '))
            throw Validation($"invalid {field}: '{name}' (1-128 chars, no path separators/traversal/control chars)",
                new JsonObject { ["field"] = field, ["value"] = name });
    }

    internal static void ValidateSourceName(string sourceName)
    {
        // 外部源名禁止路径穿越：不允许分隔符、..、前导点、绝对路径形态。
        if (string.IsNullOrWhiteSpace(sourceName) || sourceName.Length > 128
            || sourceName.Contains("..") || sourceName.Contains('/') || sourceName.Contains('\\')
            || sourceName.Contains(':') || sourceName.Any(char.IsControl)
            || !SourceNameRe.IsMatch(sourceName) || sourceName.EndsWith('.'))
            throw Validation($"invalid source_name: '{sourceName}' (no path separators, '..', drive or traversal allowed)",
                new JsonObject { ["field"] = "sourceName", ["value"] = sourceName });
    }

    // 词法规范化（兼容 Windows/Unix 分隔符，不访问文件系统）：解析 . 与 .. 段。
    internal static string NormalizePath(string path)
    {
        var p = path.Trim().Replace('\\', '/');
        var prefix = "";
        var rest = p;
        var drive = Regex.Match(p, @"^[A-Za-z]:");
        if (drive.Success) { prefix = drive.Value.ToLowerInvariant(); rest = p[2..]; }
        else if (p.StartsWith("//")) { prefix = "//"; rest = p[2..]; }
        else if (p.StartsWith("/")) { prefix = "/"; rest = p[1..]; }
        var segs = new List<string>();
        foreach (var seg in rest.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".") continue;
            if (seg == "..") { if (segs.Count > 0 && segs[^1] != "..") segs.RemoveAt(segs.Count - 1); else if (prefix.Length == 0) segs.Add(".."); }
            else segs.Add(seg);
        }
        var joined = string.Join("/", segs);
        if (prefix == "/") return "/" + joined;
        if (prefix == "//") return "//" + joined;
        if (prefix.Length == 2) return prefix + "/" + joined;
        return joined;
    }

    internal static bool PathWithin(string path, string root)
    {
        var np = NormalizePath(path);
        var nr = NormalizePath(root).TrimEnd('/');
        if (nr.Length == 0) return false;
        return np.Equals(nr, StringComparison.OrdinalIgnoreCase)
            || np.StartsWith(nr + "/", StringComparison.OrdinalIgnoreCase);
    }

    private void CheckAllowedRoots(string path, string field)
    {
        if (_policy.AllowedRoots.Count == 0) return;
        if (path.StartsWith("mock://", StringComparison.OrdinalIgnoreCase)) return; // mock 虚拟路径不落盘
        if (!_policy.AllowedRoots.Any(r => PathWithin(path, r)))
            throw PolicyDenied($"{field} path is outside TIA_MCP_ALLOWED_ROOTS (mock): {path}",
                new JsonObject
                {
                    ["reason"] = "outside_allowed_roots", ["field"] = field, ["path"] = path,
                    ["allowedRoots"] = StrArr(_policy.AllowedRoots)
                });
    }

    private void CheckMaxInput(string text, string field)
    {
        var bytes = Encoding.UTF8.GetByteCount(text);
        var limit = (long)(_policy.MaxInputKb * 1024);
        if (bytes > limit)
            throw PolicyDenied($"{field} exceeds TIA_MCP_MAX_INPUT_KB={_policy.MaxInputKb} (mock)",
                new JsonObject
                {
                    ["reason"] = "max_input_exceeded", ["field"] = field,
                    ["bytes"] = bytes, ["limitBytes"] = limit
                });
    }

    internal static void CheckDangerousName(string name, string what)
    {
        var n = name.ToLowerInvariant();
        if (n.Contains("safety") && (n.Contains("download") || n.Contains("write") || n.Contains("force")))
            throw SafetyDenied($"{what} '{name}' is a safety operation and hard-denied (R4)");
        if (n is "download" or "downloadto" or "goonline" or "online" or "force" or "forcevalue"
            or "startplc" or "stopplc" or "warmrestart" or "coldrestart"
            || n.Contains("download") || n.Contains("goonline") || n.StartsWith("force"))
            throw PolicyDenied($"{what} '{name}' is online/download/force (R3) and disabled in v0.2 (mock)",
                new JsonObject { ["risk"] = "R3", ["reason"] = "online_download_force_disabled" });
        if (n.Contains("password") || n.Contains("credential") || n.Contains("token")
            || n.Contains("secret") || n.Contains("privatekey"))
            throw PolicyDenied($"{what} '{name}' references credential/internal members and is forbidden",
                new JsonObject { ["reason"] = "credential_member_forbidden" });
    }

    // ---------- sessions ----------
    private void CleanupExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var s in _sessions.Values.Where(s => now > s.ExpiresAt).ToList())
        {
            _sessions.Remove(s.Id);
            s.Status = "expired";
            _expiredSessions.Add(SessionSummary(s));
            foreach (var plan in _plans.Values.Where(pl => pl.SessionId == s.Id && pl.Status == "planned"))
                plan.Status = "expired";
            Console.Error.WriteLine("[mock-worker] session expired: " + s.Id);
        }
    }

    private SessionState GetSession(JsonObject p, bool touch = true)
    {
        var id = S(p, "sessionId");
        if (id.Length == 0) id = S(p, "session_id");
        if (id.Length == 0) throw Validation("sessionId is required");
        CleanupExpired();
        if (!_sessions.TryGetValue(id, out var s))
        {
            var expired = _expiredSessions.Any(e => S(e, "sessionId").Equals(id, StringComparison.OrdinalIgnoreCase));
            throw NotFound("unknown or expired sessionId: " + id,
                new JsonObject { ["sessionId"] = id, ["expired"] = expired });
        }
        if (touch) s.LastAccessAt = DateTimeOffset.UtcNow;
        return s;
    }

    private JsonObject Manifest(SessionState s) => new()
    {
        ["mock"] = true,
        ["sessionId"] = s.Id,
        ["name"] = s.Name,
        ["sourcePath"] = s.SourcePath is null ? null : JsonValue.Create(s.SourcePath),
        ["sandboxPath"] = s.SandboxPath,
        ["projectPath"] = s.ProjectPath,
        ["manifestPath"] = "mock://sessions/" + s.Id + "/manifest.json",
        ["createdAt"] = Iso(s.CreatedAt),
        ["lastAccessAt"] = Iso(s.LastAccessAt),
        ["lastSavedAt"] = s.LastSavedAt is null ? null : JsonValue.Create(Iso(s.LastSavedAt.Value)),
        ["ttlMinutes"] = _policy.SessionTtlMin,
        ["expiresAt"] = Iso(s.ExpiresAt),
        ["status"] = s.Status,
        ["copiedBytes"] = s.CopiedBytes,
        ["dirty"] = s.Dirty
    };

    private JsonObject SessionSummary(SessionState s)
    {
        var o = Manifest(s);
        o["mode"] = "mock";
        o["plcs"] = StrArr(s.Plcs.Select(x => x.Name));
        return o;
    }

    private JsonObject SessionList()
    {
        CleanupExpired();
        var arr = new JsonArray();
        foreach (var s in _sessions.Values.OrderBy(s => s.CreatedAt))
            arr.Add(SessionSummary(s));
        var o = Base();
        o["count"] = arr.Count;
        o["sessions"] = arr;
        o["items"] = arr.DeepClone();
        o["expiredSessions"] = new JsonArray(_expiredSessions.Select(e => (JsonNode)e.DeepClone()).ToArray());
        o["closedSessions"] = new JsonArray(_closedSessions.Select(e => (JsonNode)e.DeepClone()).ToArray());
        return o;
    }

    private SessionState NewSession(string name, string projectPath, string? sourcePath, long copiedBytes)
    {
        var multi = name.Contains("MultiPLC", StringComparison.OrdinalIgnoreCase);
        var s = new SessionState
        {
            Id = NewId128(), // 128 位随机十六进制（32 字符）
            Name = name,
            ProjectPath = projectPath,
            SourcePath = sourcePath,
            CopiedBytes = copiedBytes,
            CreatedAt = DateTimeOffset.UtcNow,
            LastAccessAt = DateTimeOffset.UtcNow,
            Status = "active",
            TtlMinutes = _policy.SessionTtlMin
        };
        s.SandboxPath = "mock://sessions/" + s.Id;
        SeedProject(s, multi);
        _sessions[s.Id] = s;
        return s;
    }

    private JsonObject ProjectCreate(JsonObject p)
    {
        var name = S(p, "name");
        var dir = S(p, "directory");
        if (dir.Length == 0) dir = S(p, "path");
        ValidateDisplayName(name, "name");
        if (dir.Length == 0) throw Validation("directory is required");
        if (dir.Any(char.IsControl)) throw Validation("invalid directory");
        var sep = dir.Contains('\\') ? "\\" : "/";
        var projectPath = dir.TrimEnd('\\', '/') + sep + name + sep + name + ".ap20";
        CheckAllowedRoots(projectPath, "project_create");
        var s = NewSession(name, projectPath, null, 0);
        var o = Base(s, "R1");
        o["name"] = s.Name;
        o["projectPath"] = s.ProjectPath;
        o["path"] = s.ProjectPath;
        o["sandboxPath"] = s.SandboxPath;
        o["version"] = "V20 (mock)";
        o["status"] = s.Status;
        o["createdAt"] = Iso(s.CreatedAt);
        o["expiresAt"] = Iso(s.ExpiresAt);
        o["ttlMinutes"] = _policy.SessionTtlMin;
        o["plcs"] = StrArr(s.Plcs.Select(x => x.Name));
        o["manifest"] = Manifest(s);
        o["note"] = "mock: 未创建真实 TIA 项目";
        return o;
    }

    private JsonObject ProjectOpen(JsonObject p)
    {
        var path = S(p, "path");
        if (path.Length == 0) throw Validation("path is required");
        if (path.Any(char.IsControl)) throw Validation("invalid path");
        CheckAllowedRoots(path, "project_open");
        var fileName = path.TrimEnd('\\', '/').Split('\\', '/')[^1];
        var name = Path.GetFileNameWithoutExtension(fileName);
        if (name.Length == 0) throw Validation("cannot derive project name from path: " + path);
        // mock 不读真实文件；复制字节数为确定性假值，并受复制上限策略约束语义。
        var copied = Math.Min((long)(_policy.MaxProjectCopyMb * 1024 * 1024), 12_345_678L);
        var s = NewSession(name, path, path, copied);
        var sandboxProject = s.SandboxPath + "/" + name + ".ap20";
        s.ProjectPath = sandboxProject;
        var o = Base(s, "R1");
        o["name"] = s.Name;
        o["sourcePath"] = path;
        o["projectPath"] = sandboxProject;
        o["path"] = sandboxProject;
        o["sandboxPath"] = s.SandboxPath;
        o["sandboxDir"] = s.SandboxPath;
        o["version"] = "V20 (mock)";
        o["status"] = s.Status;
        o["createdAt"] = Iso(s.CreatedAt);
        o["expiresAt"] = Iso(s.ExpiresAt);
        o["ttlMinutes"] = _policy.SessionTtlMin;
        o["copiedBytes"] = copied;
        o["plcs"] = StrArr(s.Plcs.Select(x => x.Name));
        o["manifest"] = Manifest(s);
        o["note"] = "mock: 模拟沙箱副本，未打开真实工程，源工程未修改";
        return o;
    }

    // PLC 解析：写/编译多 PLC 无 plc -> AMBIGUOUS_TARGET；读可默认首个但必须带 warning。
    private PlcState ResolvePlc(SessionState s, JsonObject p, bool write, List<string> warnings, string? explicitPlc = null)
    {
        var plcName = explicitPlc ?? S(p, "plc");
        if (plcName.Length == 0) plcName = S(p, "plcName");
        if (plcName.Length > 0)
        {
            var found = s.Plcs.FirstOrDefault(x => x.Name.Equals(plcName, StringComparison.OrdinalIgnoreCase));
            if (found is null)
                throw NotFound("PLC not found: " + plcName,
                    new JsonObject { ["plc"] = plcName, ["availablePlcs"] = StrArr(s.Plcs.Select(x => x.Name)) });
            return found;
        }
        if (s.Plcs.Count == 0) throw NotFound("project has no PLC (mock)");
        if (s.Plcs.Count > 1)
        {
            if (write)
                throw Err("AMBIGUOUS_TARGET",
                    "project has multiple PLCs; specify plc explicitly for writes/compiles (mock)",
                    new JsonObject { ["availablePlcs"] = StrArr(s.Plcs.Select(x => x.Name)) });
            warnings.Add($"multiple PLCs present; defaulted to {s.Plcs[0].Name} for this read — specify plc to be explicit (mock)");
        }
        return s.Plcs[0];
    }

    private JsonObject ProjectInfo(JsonObject p)
    {
        var s = GetSession(p);
        var devices = new JsonArray();
        foreach (var d in s.Devices)
        {
            var plc = s.Plcs.FirstOrDefault(x => x.Name.Equals(d.Name, StringComparison.OrdinalIgnoreCase));
            devices.Add(new JsonObject
            {
                ["name"] = d.Name,
                ["type"] = d.Type,
                ["domain"] = d.Domain,
                ["hasPlc"] = plc is not null,
                ["plc"] = plc is null ? null : JsonValue.Create(plc.Name),
                ["blockCount"] = plc?.Blocks.Count ?? 0,
                ["path"] = PathArr(DevicePath(d.Name)),
                ["risk"] = "R0"
            });
        }
        var plcs = new JsonArray();
        foreach (var plc in s.Plcs)
            plcs.Add(new JsonObject
            {
                ["name"] = plc.Name,
                ["blockCount"] = plc.Blocks.Count,
                ["tagCount"] = plc.Tags.Count,
                ["typeCount"] = plc.Types.Count,
                ["technologyObjectCount"] = plc.Technology.Count,
                ["path"] = PathArr(SoftwarePath(plc.Name))
            });
        var o = Base(s);
        o["name"] = s.Name;
        o["path"] = s.ProjectPath;
        o["projectPath"] = s.ProjectPath;
        o["sourcePath"] = s.SourcePath is null ? null : JsonValue.Create(s.SourcePath);
        o["sandboxPath"] = s.SandboxPath;
        o["version"] = "V20 (mock)";
        o["status"] = s.Status;
        o["dirty"] = s.Dirty;
        o["createdAt"] = Iso(s.CreatedAt);
        o["lastAccessAt"] = Iso(s.LastAccessAt);
        o["expiresAt"] = Iso(s.ExpiresAt);
        o["devices"] = devices;
        o["plcs"] = plcs;
        o["plcNames"] = StrArr(s.Plcs.Select(x => x.Name));
        o["tiaInstanceRunning"] = false;
        o["manifest"] = Manifest(s);
        return o;
    }

    private JsonObject ProjectContext(JsonObject p)
    {
        var s = GetSession(p);
        var warnings = new List<string>();
        var plcFilter = S(p, "plc");
        var plcs = new JsonArray();
        foreach (var plc in s.Plcs.Where(x => plcFilter.Length == 0
                     || x.Name.Equals(plcFilter, StringComparison.OrdinalIgnoreCase)))
        {
            plcs.Add(new JsonObject
            {
                ["name"] = plc.Name,
                ["path"] = PathArr(SoftwarePath(plc.Name)),
                ["blocks"] = new JsonArray(plc.Blocks.Select(b => (JsonNode)new JsonObject
                {
                    ["name"] = b.Name, ["number"] = b.Number, ["language"] = b.Language,
                    ["kind"] = b.Kind, ["group"] = b.Group, ["safety"] = b.Safety,
                    ["risk"] = b.Safety ? "R4" : "R0",
                    ["path"] = PathArr(BlockPath(plc.Name, b.Name))
                }).ToArray()),
                ["tags"] = new JsonArray(plc.Tags.Select(t => (JsonNode)new JsonObject
                {
                    ["name"] = t.Name, ["type"] = t.Type, ["address"] = t.Address, ["table"] = t.Table,
                    ["path"] = PathArr(TagPath(plc.Name, t.Table, t.Name))
                }).ToArray()),
                ["tagTables"] = StrArr(plc.TagTables),
                ["types"] = new JsonArray(plc.Types.Select(t => (JsonNode)new JsonObject
                {
                    ["name"] = t.Name, ["namespace"] = t.Namespace, ["group"] = t.Group,
                    ["path"] = PathArr(TypePath(plc.Name, t.Name))
                }).ToArray()),
                ["externalSources"] = StrArr(plc.ExternalSources.Select(x => x.Name)),
                ["technologyObjects"] = new JsonArray(plc.Technology.Select(t => (JsonNode)new JsonObject
                {
                    ["name"] = t.Name, ["type"] = t.Type, ["safety"] = t.Safety,
                    ["risk"] = t.Safety ? "R4" : "R0",
                    ["path"] = PathArr(TechPath(plc.Name, t.Name))
                }).ToArray())
            });
        }
        if (plcFilter.Length > 0 && plcs.Count == 0)
            throw NotFound("PLC not found: " + plcFilter,
                new JsonObject { ["availablePlcs"] = StrArr(s.Plcs.Select(x => x.Name)) });

        var o = Base(s, "R0", warnings);
        o["name"] = s.Name;
        o["projectPath"] = s.ProjectPath;
        o["sourcePath"] = s.SourcePath is null ? null : JsonValue.Create(s.SourcePath);
        o["version"] = "V20 (mock)";
        o["status"] = s.Status;
        o["plcs"] = plcs;
        o["plcNames"] = StrArr(s.Plcs.Select(x => x.Name));
        o["summary"] = new JsonObject
        {
            ["deviceCount"] = s.Devices.Count,
            ["plcCount"] = s.Plcs.Count,
            ["subnetCount"] = s.Subnets.Count,
            ["networkNodeCount"] = s.Nodes.Count,
            ["ioSystemCount"] = s.IoSystems.Count,
            ["driveCount"] = s.Devices.Count(d => d.Domain == "drive"),
            ["hmiCount"] = s.Devices.Count(d => d.Domain == "hmi"),
            ["libraryCount"] = s.Libraries.Count,
            ["safetyBlockCount"] = s.Plcs.Sum(x => x.Blocks.Count(b => b.Safety))
        };
        o["domains"] = StrArr(Domains);
        o["policy"] = _policy.ToJson();
        o["manifest"] = Manifest(s);
        o["objectRoot"] = PathArr(new List<string> { "Project" });
        o["note"] = "mock context: 全部为假对象图数据";
        return o;
    }

    private JsonObject ProjectSave(JsonObject p)
    {
        var s = GetSession(p);
        s.Dirty = false;
        s.LastSavedAt = DateTimeOffset.UtcNow;
        var o = Base(s, "R1");
        o["projectPath"] = s.ProjectPath;
        o["saved"] = true;
        o["savedAt"] = Iso(s.LastSavedAt.Value);
        o["status"] = s.Status;
        o["manifest"] = Manifest(s);
        o["note"] = "mock: 未写入真实工程文件";
        return o;
    }

    private JsonObject ProjectClose(JsonObject p)
    {
        var s = GetSession(p);
        var save = B(p, "save", false);
        if (save && _policy.ReadOnly)
            throw PolicyDenied("TIA_MCP_READ_ONLY=1 denies project_close with save=true (mock)",
                new JsonObject { ["reason"] = "read_only" });
        if (save) { s.Dirty = false; s.LastSavedAt = DateTimeOffset.UtcNow; }
        s.Status = "closed";
        _sessions.Remove(s.Id);
        foreach (var plan in _plans.Values.Where(pl => pl.SessionId == s.Id && pl.Status == "planned"))
            plan.Status = "expired";
        var summary = SessionSummary(s);
        _closedSessions.Add(summary);
        var o = Base(s, save ? "R1" : "R0");
        o["projectPath"] = s.ProjectPath;
        o["sandboxDir"] = s.SandboxPath;
        o["sandboxPath"] = s.SandboxPath;
        o["saved"] = save;
        o["status"] = "closed";
        o["sandboxRetained"] = true; // 关闭不自动删除沙箱副本
        o["manifest"] = Manifest(s);
        o["note"] = "mock: 会话已关闭，沙箱副本保留（未删除）";
        return o;
    }

    // ---------- pagination ----------
    private (int Offset, int Limit, List<string> Warnings) PageParams(JsonObject p)
    {
        var warnings = new List<string>();
        var offset = I(p, "offset", 0);
        var limit = Has(p, "limit") ? I(p, "limit", 100) : 100;
        if (offset < 0) throw Validation("offset must be >= 0");
        if (limit <= 0) throw Validation("limit must be > 0");
        if (limit > 500) { warnings.Add("limit clamped to 500 (mock)"); limit = 500; }
        return (offset, limit, warnings);
    }

    private static JsonArray Page<T>(IReadOnlyList<T> all, int offset, int limit, Func<T, JsonObject> map)
    {
        var arr = new JsonArray();
        foreach (var item in all.Skip(offset).Take(limit)) arr.Add(map(item));
        return arr;
    }

    private JsonObject PagedResult(SessionState s, string risk, List<string> warnings,
        int total, int offset, int limit, JsonArray items)
    {
        var o = Base(s, risk, warnings);
        o["count"] = total;
        o["totalCount"] = total;
        o["returnedCount"] = items.Count;
        o["offset"] = offset;
        o["limit"] = limit;
        o["truncated"] = offset + items.Count < total;
        o["items"] = items;
        return o;
    }

    // ---------- canonical object paths ----------
    internal static JsonArray PathArr(IEnumerable<string> path) => StrArr(path);
    internal static List<string> DevicePath(string device) => new() { "Project", $"Devices[{device}]" };
    internal static List<string> ItemPath(string device, string item) =>
        new() { "Project", $"Devices[{device}]", $"DeviceItems[{item}]" };
    internal static List<string> SoftwarePath(string plc) =>
        new() { "Project", $"Devices[{plc}]", $"Software[{plc}]" };
    internal static List<string> BlockPath(string plc, string block) =>
        new() { "Project", $"Devices[{plc}]", $"Software[{plc}]", "BlockGroup", $"Blocks[{block}]" };
    internal static List<string> TagTablePath(string plc, string table) =>
        new() { "Project", $"Devices[{plc}]", $"Software[{plc}]", "TagTableGroup", $"TagTables[{table}]" };
    internal static List<string> TagPath(string plc, string table, string tag) =>
        new() { "Project", $"Devices[{plc}]", $"Software[{plc}]", "TagTableGroup", $"TagTables[{table}]", $"Tags[{tag}]" };
    internal static List<string> TypePath(string plc, string type) =>
        new() { "Project", $"Devices[{plc}]", $"Software[{plc}]", "TypeGroup", $"Types[{type}]" };
    internal static List<string> SourcePath(string plc, string source) =>
        new() { "Project", $"Devices[{plc}]", $"Software[{plc}]", "ExternalSourceGroup", $"ExternalSources[{source}]" };
    internal static List<string> TechPath(string plc, string tech) =>
        new() { "Project", $"Devices[{plc}]", $"Software[{plc}]", $"TechnologyObjects[{tech}]" };

    // ---------- legacy PLC lists ----------
    private JsonObject ListBlocks(JsonObject p)
    {
        var s = GetSession(p);
        var warnings = new List<string>();
        var plc = ResolvePlc(s, p, write: false, warnings);
        var (offset, limit, pw) = PageParams(p);
        warnings.AddRange(pw);
        var blocks = Page(plc.Blocks, offset, limit, b => new JsonObject
        {
            ["name"] = b.Name, ["number"] = b.Number, ["language"] = b.Language,
            ["group"] = b.Group, ["kind"] = b.Kind, ["safety"] = b.Safety,
            ["type"] = b.Kind, ["domain"] = b.Safety ? "safety" : "plc",
            ["risk"] = b.Safety ? "R4" : "R0",
            ["path"] = PathArr(BlockPath(plc.Name, b.Name))
        });
        var o = PagedResult(s, "R0", warnings, plc.Blocks.Count, offset, limit, (JsonArray)blocks.DeepClone());
        o["plc"] = plc.Name;
        o["blocks"] = blocks;
        return o;
    }

    private JsonObject ListTags(JsonObject p)
    {
        var s = GetSession(p);
        var warnings = new List<string>();
        var plc = ResolvePlc(s, p, write: false, warnings);
        var (offset, limit, pw) = PageParams(p);
        warnings.AddRange(pw);
        var tables = new JsonArray();
        foreach (var table in plc.TagTables)
        {
            var tags = plc.Tags.Where(t => t.Table.Equals(table, StringComparison.OrdinalIgnoreCase)).ToList();
            tables.Add(new JsonObject
            {
                ["name"] = table,
                ["group"] = "",
                ["tagCount"] = tags.Count,
                ["path"] = PathArr(TagTablePath(plc.Name, table)),
                ["tags"] = new JsonArray(tags.Select(t => (JsonNode)new JsonObject
                {
                    ["name"] = t.Name, ["type"] = t.Type, ["address"] = t.Address, ["table"] = t.Table,
                    ["path"] = PathArr(TagPath(plc.Name, t.Table, t.Name))
                }).ToArray())
            });
        }
        var flat = Page(plc.Tags, offset, limit, t => new JsonObject
        {
            ["name"] = t.Name, ["type"] = t.Type, ["address"] = t.Address, ["table"] = t.Table,
            ["domain"] = "plc", ["risk"] = "R0",
            ["path"] = PathArr(TagPath(plc.Name, t.Table, t.Name))
        });
        var o = PagedResult(s, "R0", warnings, plc.Tags.Count, offset, limit, flat);
        o["plc"] = plc.Name;
        o["tableCount"] = tables.Count;
        o["tagCount"] = plc.Tags.Count;
        o["tables"] = tables;
        return o;
    }

    private JsonObject ListTypes(JsonObject p)
    {
        var s = GetSession(p);
        var warnings = new List<string>();
        var plc = ResolvePlc(s, p, write: false, warnings);
        var (offset, limit, pw) = PageParams(p);
        warnings.AddRange(pw);
        var types = Page(plc.Types, offset, limit, t => new JsonObject
        {
            ["name"] = t.Name, ["namespace"] = t.Namespace, ["group"] = t.Group,
            ["type"] = "UDT", ["domain"] = "plc", ["risk"] = t.Safety ? "R4" : "R0",
            ["safety"] = t.Safety,
            ["path"] = PathArr(TypePath(plc.Name, t.Name))
        });
        var o = PagedResult(s, "R0", warnings, plc.Types.Count, offset, limit, (JsonArray)types.DeepClone());
        o["plc"] = plc.Name;
        o["types"] = types;
        return o;
    }

    // ---------- create_tags (prevalidated, atomic) ----------
    private static readonly HashSet<string> KnownTagTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Bool", "Byte", "Char", "SInt", "USInt", "Word", "Int", "UInt", "WChar",
        "DWord", "DInt", "UDInt", "Real", "Time", "LWord", "LInt", "ULInt", "LReal",
        "String", "WString", "Date", "TimeOfDay", "TOD", "DTL", "IEC_TIMER", "IEC_COUNTER"
    };

    internal static void ValidateTagAddress(string type, string address, string name)
    {
        var a = address.Trim();
        if (type.Equals("Bool", StringComparison.OrdinalIgnoreCase))
        {
            if (!Regex.IsMatch(a, @"^%[IQM]\d+\.[0-7]$", RegexOptions.IgnoreCase))
                throw Validation($"tag '{name}': Bool address must look like %I0.0 / %Q0.0 / %M0.0, got '{address}'");
            return;
        }
        var m = Regex.Match(a, @"^%[IQM]([BWDL])\d+$", RegexOptions.IgnoreCase);
        if (!m.Success)
            throw Validation($"tag '{name}': address must look like %MW10 / %ID4 / %QB0, got '{address}'");
        var size = char.ToUpperInvariant(m.Groups[1].Value[0]);
        var expected = type.ToLowerInvariant() switch
        {
            "byte" or "char" or "sint" or "usint" => "B",
            "word" or "int" or "uint" or "wchar" => "W",
            "dword" or "dint" or "udint" or "real" or "time" => "D",
            "lword" or "lint" or "ulint" or "lreal" => "DL",
            _ => "BWDL" // UDT/String 等复合类型不强校验宽度
        };
        if (!expected.Contains(size))
            throw Validation($"tag '{name}': type {type} does not match address width '{address}'");
    }

    private JsonObject CreateTags(JsonObject p)
    {
        var s = GetSession(p);
        var warnings = new List<string>();
        var plc = ResolvePlc(s, p, write: true, warnings);
        var table = S(p, "table");
        if (table.Length == 0) table = "AI_Tags";
        ValidateDisplayName(table, "table");
        if (IsSafetyName(table)) throw SafetyDenied("creating tags in safety table '" + table + "' is hard-denied (R4)");
        var arr = p["tags"] as JsonArray
            ?? throw Validation("tags is required (array of {name, type, address})");
        if (arr.Count == 0) throw Validation("tags is required (array of {name, type, address})");
        if (arr.Count > 1000) throw Validation("tags batch too large (max 1000)");
        CheckMaxInput(arr.ToJsonString(), "tags");

        // 预校验整批：任何一项非法/冲突都不落任何一项（原子）。
        var batch = new List<TagState>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenAddrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in arr)
        {
            var o = item as JsonObject ?? throw Validation("each tag must be an object {name, type, address}");
            var name = S(o, "name").Trim();
            var type = S(o, "type").Trim();
            var addr = S(o, "address").Trim();
            if (name.Length == 0 || type.Length == 0 || addr.Length == 0)
                throw Validation("each tag needs name, type, address");
            if (name.Length > 128 || name.Any(char.IsControl) || name.Contains('/') || name.Contains('\\')
                || !Regex.IsMatch(name, @"^[A-Za-z_][A-Za-z0-9_ ]*$"))
                throw Validation($"invalid tag name: '{name}'");
            if (IsSafetyName(name))
                throw SafetyDenied("creating safety tag '" + name + "' is hard-denied (R4)");
            if (!KnownTagTypes.Contains(type)
                && !plc.Types.Any(t => t.Name.Equals(type, StringComparison.OrdinalIgnoreCase)))
                throw Validation($"tag '{name}': unknown data type '{type}'",
                    new JsonObject { ["tag"] = name, ["type"] = type });
            ValidateTagAddress(type, addr, name);
            if (!seenNames.Add(name))
                throw Conflict($"duplicate tag name in batch: '{name}'",
                    new JsonObject { ["tag"] = name, ["reason"] = "duplicate_in_batch" });
            if (seenAddrs.TryGetValue(addr, out var other) && !other.Equals(name, StringComparison.OrdinalIgnoreCase))
                throw Conflict($"address {addr} used by both '{other}' and '{name}' in batch",
                    new JsonObject { ["address"] = addr, ["reason"] = "address_conflict_in_batch" });
            seenAddrs[addr] = name;

            var existing = plc.Tags.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null
                && (!existing.Type.Equals(type, StringComparison.OrdinalIgnoreCase)
                    || !existing.Address.Equals(addr, StringComparison.OrdinalIgnoreCase)))
                throw Conflict($"tag '{name}' already exists with different type/address ({existing.Type} {existing.Address}); refusing to overwrite",
                    new JsonObject
                    {
                        ["tag"] = name, ["reason"] = "existing_tag_conflict",
                        ["existing"] = new JsonObject { ["type"] = existing.Type, ["address"] = existing.Address, ["table"] = existing.Table }
                    });
            var addrOwner = plc.Tags.FirstOrDefault(t => t.Address.Equals(addr, StringComparison.OrdinalIgnoreCase)
                && !t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (addrOwner is not null)
                throw Conflict($"address {addr} already used by tag '{addrOwner.Name}'",
                    new JsonObject { ["address"] = addr, ["owner"] = addrOwner.Name, ["reason"] = "address_conflict" });
            batch.Add(new TagState { Name = name, Type = type, Address = addr, Table = table });
        }

        var tableCreated = !plc.TagTables.Any(t => t.Equals(table, StringComparison.OrdinalIgnoreCase));
        if (tableCreated) plc.TagTables.Add(table);
        var created = new JsonArray();
        var existingArr = new JsonArray();
        foreach (var t in batch)
        {
            if (plc.Tags.Any(x => x.Name.Equals(t.Name, StringComparison.OrdinalIgnoreCase)))
            {
                existingArr.Add(t.Name);
                continue;
            }
            plc.Tags.Add(t);
            created.Add(new JsonObject
            {
                ["name"] = t.Name, ["type"] = t.Type, ["address"] = t.Address, ["table"] = t.Table,
                ["path"] = PathArr(TagPath(plc.Name, t.Table, t.Name))
            });
        }
        if (created.Count > 0) s.Dirty = true;
        var o2 = Base(s, "R1", warnings);
        o2["plc"] = plc.Name;
        o2["table"] = table;
        o2["tableCreated"] = tableCreated;
        o2["created"] = created;
        o2["existing"] = existingArr;
        o2["createdCount"] = created.Count;
        o2["note"] = "mock: 变量仅存在于假对象图";
        return o2;
    }

    private JsonObject ExportBlock(JsonObject p)
    {
        var s = GetSession(p);
        var warnings = new List<string>();
        var plc = ResolvePlc(s, p, write: false, warnings);
        var name = S(p, "blockName");
        if (name.Length == 0) name = S(p, "name");
        if (name.Length == 0) throw Validation("blockName is required");
        var b = plc.Blocks.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw NotFound("找不到块: " + name,
                new JsonObject { ["blockName"] = name, ["plc"] = plc.Name });
        var esc = System.Security.SecurityElement.Escape(b.Name);
        var o = Base(s, "R0", warnings);
        o["plc"] = plc.Name;
        o["name"] = b.Name;
        o["number"] = b.Number;
        o["language"] = b.Language;
        o["kind"] = b.Kind;
        o["safety"] = b.Safety;
        o["path"] = PathArr(BlockPath(plc.Name, b.Name));
        o["xml"] = $"<!-- mock export: not real SimaticML --><Document><SW.Blocks.Block><AttributeList><Name>{esc}</Name><Number>{b.Number}</Number><ProgrammingLanguage>{b.Language}</ProgrammingLanguage></AttributeList></SW.Blocks.Block></Document>";
        return o;
    }

    // ---------- generate_from_scl ----------
    private static readonly Regex BlockDecl = new(
        @"(?im)^\s*(FUNCTION_BLOCK|FUNCTION|ORGANIZATION_BLOCK|DATA_BLOCK|TYPE)\s+""?([A-Za-z_][A-Za-z0-9_.]*)""?",
        RegexOptions.Compiled);

    private JsonObject GenerateFromScl(JsonObject p)
    {
        var s = GetSession(p);
        var warnings = new List<string>();
        var plc = ResolvePlc(s, p, write: true, warnings);
        var scl = S(p, "scl");
        if (scl.Length == 0) throw Validation("scl is required");
        CheckMaxInput(scl, "scl");
        var overwrite = B(p, "overwrite");
        var sourceName = S(p, "sourceName");
        if (sourceName.Length == 0) sourceName = S(p, "source_name");
        if (sourceName.Length == 0)
            sourceName = "AI_Source_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff");
        ValidateSourceName(sourceName);
        if (IsSafetyName(sourceName))
            throw SafetyDenied("external source '" + sourceName + "' is in the Safety/F domain; hard-denied (R4)");

        var declared = new List<(string Keyword, string Name)>();
        var dupes = new List<string>();
        foreach (Match m in BlockDecl.Matches(scl))
        {
            var kw = m.Groups[1].Value.ToUpperInvariant();
            var n = m.Groups[2].Value;
            if (declared.Any(d => d.Name.Equals(n, StringComparison.OrdinalIgnoreCase)))
            {
                if (!dupes.Contains(n, StringComparer.OrdinalIgnoreCase)) dupes.Add(n);
                continue;
            }
            declared.Add((kw, n));
        }
        if (declared.Count == 0)
            throw Validation("no block/TYPE declaration found in SCL (expected FUNCTION_BLOCK/FUNCTION/ORGANIZATION_BLOCK/DATA_BLOCK/TYPE)",
                new JsonObject { ["reason"] = "no_declaration" });
        if (dupes.Count > 0)
            throw Validation("duplicate SCL declarations: " + string.Join(", ", dupes),
                new JsonObject { ["reason"] = "duplicate_declaration", ["duplicates"] = StrArr(dupes) });
        foreach (var (kw, n) in declared)
        {
            if (n.Length > 128 || n.Contains("..") || !BlockNameRe.IsMatch(n))
                throw Validation($"invalid declared name: '{n}'");
            if (IsSafetyName(n) || plc.Blocks.Any(b => b.Safety && b.Name.Equals(n, StringComparison.OrdinalIgnoreCase))
                || plc.Types.Any(t => t.Safety && t.Name.Equals(n, StringComparison.OrdinalIgnoreCase)))
                throw SafetyDenied($"declaring/overwriting Safety/F object '{n}' is hard-denied (R4)",
                    new JsonObject { ["name"] = n, ["keyword"] = kw });
        }

        // 外部源冲突：同名外部源已存在且未 overwrite -> CONFLICT（不静默复用/覆盖）。
        var existingSource = plc.ExternalSources.FirstOrDefault(
            x => x.Name.Equals(sourceName, StringComparison.OrdinalIgnoreCase));
        if (existingSource is not null && !overwrite)
            throw Conflict($"external source '{sourceName}' already exists; pass overwrite=true to replace it",
                new JsonObject { ["reason"] = "external_source_conflict", ["sourceName"] = sourceName, ["plc"] = plc.Name });

        // 块/TYPE 冲突（含 TYPE 与块同名、块与 UDT 同名）。
        var conflicts = new List<string>();
        foreach (var (kw, n) in declared)
        {
            var blockHit = plc.Blocks.Any(b => b.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
            var typeHit = plc.Types.Any(t => t.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
            if (kw == "TYPE" ? (typeHit || blockHit) : (blockHit || typeHit))
                conflicts.Add(n);
        }
        if (conflicts.Count > 0 && !overwrite)
            throw Conflict("以下块/类型已存在，拒绝覆盖（确认后可传 overwrite=true）: " + string.Join(", ", conflicts),
                new JsonObject { ["reason"] = "block_conflict", ["conflicts"] = StrArr(conflicts), ["plc"] = plc.Name });

        var backups = new JsonArray();
        if (overwrite)
        {
            foreach (var c in conflicts)
            {
                var bp = "mock://sessions/" + s.Id + "/backups/" + c + "_"
                    + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff") + ".xml";
                s.Backups.Add(bp);
                backups.Add(new JsonObject { ["name"] = c, ["backupPath"] = bp });
            }
            plc.Blocks.RemoveAll(b => conflicts.Any(c => c.Equals(b.Name, StringComparison.OrdinalIgnoreCase)));
            plc.Types.RemoveAll(t => conflicts.Any(c => c.Equals(t.Name, StringComparison.OrdinalIgnoreCase)));
            if (existingSource is not null) plc.ExternalSources.Remove(existingSource);
        }

        var syntaxError = scl.Contains("SYNTAX_ERROR", StringComparison.OrdinalIgnoreCase);
        var hasWarning = scl.Contains("MOCK_WARNING", StringComparison.OrdinalIgnoreCase);
        if (syntaxError) warnings.Add("mock: SCL contains SYNTAX_ERROR marker; compile will report an error");
        foreach (var (kw, n) in declared)
        {
            if (kw == "TYPE")
            {
                plc.Types.Add(new TypeState { Name = n, Namespace = "", Group = "" });
                continue;
            }
            var kind = kw switch
            {
                "FUNCTION_BLOCK" => "FB",
                "FUNCTION" => "FC",
                "ORGANIZATION_BLOCK" => "OB",
                "DATA_BLOCK" => "DB",
                _ => "FB"
            };
            plc.Blocks.Add(new BlockState
            {
                Name = n,
                Number = (100 + plc.Blocks.Count + plc.Types.Count).ToString(),
                Language = "SCL",
                Kind = kind,
                Group = "",
                HasSyntaxError = syntaxError,
                HasWarning = hasWarning
            });
        }
        plc.ExternalSources.Add(new SourceState { Name = sourceName, Declared = declared.Select(d => d.Name).ToList() });
        s.Dirty = true;

        var blocksNow = new JsonArray();
        var typesNow = new JsonArray();
        foreach (var (kw, n) in declared)
        {
            if (kw == "TYPE")
            {
                var t = plc.Types.FirstOrDefault(x => x.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
                if (t is not null)
                    typesNow.Add(new JsonObject { ["name"] = t.Name, ["path"] = PathArr(TypePath(plc.Name, t.Name)) });
            }
            else
            {
                var b = plc.Blocks.FirstOrDefault(x => x.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
                if (b is not null)
                    blocksNow.Add(new JsonObject
                    {
                        ["name"] = b.Name, ["number"] = b.Number, ["language"] = b.Language, ["kind"] = b.Kind,
                        ["path"] = PathArr(BlockPath(plc.Name, b.Name))
                    });
            }
        }
        var o = Base(s, overwrite && conflicts.Count > 0 ? "R2" : "R1", warnings);
        o["plc"] = plc.Name;
        o["sourceName"] = sourceName;
        o["sourceFile"] = "mock://sessions/" + s.Id + "/sources/" + sourceName + ".scl";
        o["sourcePath"] = PathArr(SourcePath(plc.Name, sourceName));
        o["declared"] = StrArr(declared.Select(d => d.Name));
        o["declarations"] = new JsonArray(declared.Select(d => (JsonNode)new JsonObject
        {
            ["keyword"] = d.Keyword, ["name"] = d.Name,
            ["kind"] = d.Keyword == "TYPE" ? "UDT" : d.Keyword
        }).ToArray());
        o["blocksNowExisting"] = blocksNow;
        o["typesNowExisting"] = typesNow;
        o["backups"] = backups;
        o["overwrite"] = overwrite;
        o["note"] = "mock: 块已生成（假对象图），请调用 tia_compile 检查编译错误";
        return o;
    }

    // ---------- compile ----------
    private JsonObject Compile(JsonObject p)
    {
        var s = GetSession(p);
        var warnings = new List<string>();
        var blockName = S(p, "blockName");
        if (blockName.Length == 0) blockName = S(p, "name");
        var scope = S(p, "scope").ToLowerInvariant();
        if (scope.Length == 0) scope = blockName.Length > 0 ? "block" : "plc";
        if (scope is not ("block" or "plc" or "software" or "hardware" or "project" or "all"))
            throw Validation("invalid compile scope: " + scope,
                new JsonObject { ["allowedScopes"] = StrArr(new[] { "block", "plc", "software", "hardware", "project" }) });

        var targets = new List<string>();
        var blocks = new List<(PlcState Plc, BlockState Block)>();
        string? plcName = null;

        if (scope is "project" or "all")
        {
            // 整工程编译目标明确，多 PLC 也不歧义。
            foreach (var plc in s.Plcs)
            {
                targets.Add(plc.Name);
                blocks.AddRange(plc.Blocks.Select(b => (plc, b)));
            }
            if (s.Plcs.Count == 0)
                throw NotFound("compile target not found: project has no PLC (mock)");
        }
        else if (scope == "hardware")
        {
            var deviceName = S(p, "plc");
            if (deviceName.Length == 0) deviceName = S(p, "device");
            if (deviceName.Length == 0)
            {
                if (s.Devices.Count != 1)
                    throw Err("AMBIGUOUS_TARGET", "hardware compile needs an explicit device/plc (mock)",
                        new JsonObject { ["availableDevices"] = StrArr(s.Devices.Select(d => d.Name)) });
                deviceName = s.Devices[0].Name;
            }
            var dev = s.Devices.FirstOrDefault(d => d.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase))
                ?? throw NotFound("hardware compile target not found: " + deviceName,
                    new JsonObject { ["device"] = deviceName });
            targets.Add(dev.Name);
            plcName = dev.Name;
        }
        else
        {
            // plc/software/block 编译属于写类目标解析：多 PLC 无 plc -> AMBIGUOUS_TARGET。
            var plc = ResolvePlc(s, p, write: true, warnings);
            plcName = plc.Name;
            if (scope == "block" || blockName.Length > 0)
            {
                if (blockName.Length == 0) throw Validation("blockName is required for block compile scope");
                var b = plc.Blocks.FirstOrDefault(x => x.Name.Equals(blockName, StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("找不到块: " + blockName,
                        new JsonObject { ["blockName"] = blockName, ["plc"] = plc.Name });
                targets.Add(b.Name);
                blocks.Add((plc, b));
            }
            else
            {
                if (plc.Blocks.Count == 0)
                    throw NotFound($"compile target '{plc.Name}' has no blocks; refusing false success (mock)",
                        new JsonObject { ["plc"] = plc.Name, ["reason"] = "empty_compile_target" });
                targets.Add(plc.Name);
                blocks.AddRange(plc.Blocks.Select(b => (plc, b)));
            }
        }
        if (targets.Count == 0)
            throw NotFound("compile target not found; refusing false success (mock)");

        var msgs = new JsonArray();
        int err = 0, warn = 0;
        foreach (var (plc, b) in blocks)
        {
            if (b.HasSyntaxError)
            {
                err++;
                msgs.Add(new JsonObject
                {
                    ["state"] = "Error",
                    ["path"] = plc.Name + "/程序块/" + b.Name,
                    ["objectPath"] = PathArr(BlockPath(plc.Name, b.Name)),
                    ["description"] = "Mock 编译错误：SYNTAX_ERROR 标记触发（模拟未定义标识符/语法错误）",
                    ["errorCount"] = 1,
                    ["warningCount"] = 0
                });
            }
            if (b.HasWarning)
            {
                warn++;
                msgs.Add(new JsonObject
                {
                    ["state"] = "Warning",
                    ["path"] = plc.Name + "/程序块/" + b.Name,
                    ["objectPath"] = PathArr(BlockPath(plc.Name, b.Name)),
                    ["description"] = "Mock 编译警告：MOCK_WARNING 标记触发",
                    ["errorCount"] = 0,
                    ["warningCount"] = 1
                });
            }
        }
        var o = Base(s, "R1", warnings);
        if (plcName is not null) o["plc"] = plcName;
        o["scope"] = scope;
        o["targets"] = StrArr(targets);
        o["state"] = err > 0 ? "Error" : "Success";
        o["success"] = err == 0;
        o["errorCount"] = err;
        o["warningCount"] = warn;
        o["messages"] = msgs;
        o["note"] = "mock compile: 仅 SYNTAX_ERROR 标记触发错误，其余已存在目标成功";
        return o;
    }

    // ---------- domain lists ----------
    private JsonObject CatalogFind(JsonObject p)
    {
        string query = S(p, "query");
        var all = new[]
        {
            ("OrderNumber:6ES7 511-1AL03-0AB0/V4.0", "6ES7 511-1AL03-0AB0", "CPU 1511-1 PN"),
            ("GSD:GSDML-V2.32-SIEMENS-SINAMICS_V90-20250306.XML/DAP/IDD_V90PN-V4.7", "6SL3 210-5Fxxx-xxFx", "SINAMICS V90 PN"),
            ("OrderNumber:6ES7 523-1BL00-0AA0/V2.1", "6ES7 523-1BL00-0AA0", "DI 16/DQ 16x24VDC/0.5A"),
            ("OrderNumber:6AV2 123-2GB03-0AX0/17.0.0.0", "6AV2 123-2GB03-0AX0", "KTP700 Basic PN"),
            ("GSD:GSDML-V2.32-SIEMENS-SINAMICS_V90-20250306.XML/SM/IDS_TEL105", "telegram 105", "SIEMENS telegram 105, PZD-10/10"),
        };
        var entries = new JsonArray();
        foreach (var (typeId, article, name) in all)
        {
            if (query.Length == 0 || typeId.Contains(query, StringComparison.OrdinalIgnoreCase)
                || article.Contains(query, StringComparison.OrdinalIgnoreCase)
                || name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || query.Split(' ').Any(w => w.Length > 2 && (name.Contains(w, StringComparison.OrdinalIgnoreCase) || article.Contains(w, StringComparison.OrdinalIgnoreCase))))
                entries.Add(new JsonObject { ["TypeIdentifier"] = typeId, ["ArticleNumber"] = article, ["Name"] = name });
        }
        return new JsonObject { ["ok"] = true, ["query"] = query, ["count"] = entries.Count, ["entries"] = entries };
    }

    private JsonObject ProbeToNetwork(JsonObject p)
    {
        var s = GetSession(p);
        var axes = new JsonArray();
        foreach (var plc in s.Plcs)
            foreach (var t in plc.Technology)
                axes.Add(new JsonObject { ["name"] = t.Name, ["type"] = t.Type, ["parameterCount"] = 5,
                    ["parameters"] = new JsonArray(
                        new JsonObject { ["name"] = "Mechanics.LeadScrew", ["value"] = 10.0, ["valueType"] = "System.Double" },
                        new JsonObject { ["name"] = "PositionLimits_SW.Active", ["value"] = false, ["valueType"] = "System.Boolean" },
                        new JsonObject { ["name"] = "DynamicDefaults.Velocity", ["value"] = 100.0, ["valueType"] = "System.Double" },
                        new JsonObject { ["name"] = "_Sensor[1].ActiveHoming.DigitalInput", ["value"] = null, ["valueType"] = "Siemens.Engineering.SW.Tags.PlcTag" },
                        new JsonObject { ["name"] = "Sensor[1].ActiveHoming.SwitchLevel", ["value"] = true, ["valueType"] = "System.Boolean" }) });
        var devs = new JsonArray();
        foreach (var d in s.Devices)
            devs.Add(new JsonObject { ["device"] = d.Name, ["items"] = new JsonArray(
                new JsonObject { ["item"] = "PROFINET interface", ["isInterface"] = true, ["isPort"] = false,
                    ["attributes"] = new JsonObject { ["node.PnDeviceName"] = d.Name.ToLowerInvariant(), ["node.PnDeviceNameAutoGeneration"] = true, ["PnSendClock"] = 4000000, ["IsochronousMode"] = true, ["ioConnector.RtClass"] = "IRT" } }) });
        return new JsonObject { ["ok"] = true, ["readOnly"] = true, ["mock"] = true,
            ["technologyObjects"] = axes, ["devices"] = devs, ["subnets"] = new JsonArray(),
            ["mcServo"] = new JsonObject { ["Factor"] = 1.0, ["DataExchangeMode"] = "Synchronous",
                ["SynchronousApplicationCycleTime"] = 4.0, ["CycleTimeDistributedIO"] = 4.0 } };
    }

    private JsonObject DomainList(JsonObject p, string domain)
    {
        var s = GetSession(p);
        var warnings = new List<string>();
        var (offset, limit, pw) = PageParams(p);
        warnings.AddRange(pw);
        var plcFilter = S(p, "plc");
        if (plcFilter.Length > 0 && domain is "technology")
            ResolvePlc(s, p, write: false, warnings); // 校验存在
        else if (plcFilter.Length > 0 && domain is "hardware" or "drive" or "hmi" or "network" or "library")
        {
            // 这些域的 plc 参数作设备过滤；不存在的设备名直接 NOT_FOUND，避免假空成功。
            if (!s.Devices.Any(d => d.Name.Equals(plcFilter, StringComparison.OrdinalIgnoreCase))
                && !s.Plcs.Any(x => x.Name.Equals(plcFilter, StringComparison.OrdinalIgnoreCase)))
                throw NotFound("device/plc not found: " + plcFilter,
                    new JsonObject { ["plc"] = plcFilter });
        }

        var all = new List<JsonObject>();
        JsonObject Item(string name, string type, List<string> path, string dom, string risk,
            JsonObject attrs, bool safety = false) => new()
            {
                ["name"] = name, ["type"] = type, ["path"] = PathArr(path),
                ["domain"] = dom, ["risk"] = risk, ["safety"] = safety,
                ["attributes"] = attrs
            };

        switch (domain)
        {
            case "hardware":
                foreach (var d in s.Devices.Where(d => plcFilter.Length == 0
                             || d.Name.Equals(plcFilter, StringComparison.OrdinalIgnoreCase)))
                {
                    all.Add(Item(d.Name, d.Type, DevicePath(d.Name), "hardware", "R0", new JsonObject
                    {
                        ["deviceDomain"] = d.Domain,
                        ["itemCount"] = d.Items.Count,
                        ["comment"] = d.Comment
                    }));
                    foreach (var it in d.Items)
                        all.Add(Item(it.Name, it.Type, ItemPath(d.Name, it.Name), "hardware",
                            it.Safety ? "R4" : "R0", new JsonObject
                            {
                                ["device"] = d.Name,
                                ["orderNumber"] = it.OrderNumber,
                                ["firmware"] = it.Firmware,
                                ["ipAddress"] = it.Attributes.TryGetValue("IpAddress", out var ip) ? ip : ""
                            }, it.Safety));
                }
                break;
            case "network":
                foreach (var sn in s.Subnets)
                    all.Add(Item(sn.Name, "Subnet", new List<string> { "Project", $"Subnets[{sn.Name}]" },
                        "network", "R0", new JsonObject { ["ipRange"] = sn.IpRange, ["subnetMask"] = sn.SubnetMask }));
                foreach (var n in s.Nodes.Where(n => plcFilter.Length == 0
                             || n.DeviceName.Equals(plcFilter, StringComparison.OrdinalIgnoreCase)))
                    all.Add(Item(n.Name, "NetworkNode", new List<string> { "Project", $"Nodes[{n.Name}]" },
                        "network", n.Safety ? "R4" : "R0", new JsonObject
                        {
                            ["device"] = n.DeviceName,
                            ["subnet"] = n.SubnetName is null ? null : JsonValue.Create(n.SubnetName),
                            ["ipAddress"] = n.IpAddress,
                            ["connected"] = n.SubnetName is not null
                        }, n.Safety));
                foreach (var io in s.IoSystems)
                    all.Add(Item(io.Name, "IoSystem", new List<string> { "Project", $"IoSystems[{io.Name}]" },
                        "network", "R0", new JsonObject
                        {
                            ["controller"] = io.Controller,
                            ["devices"] = StrArr(io.Devices)
                        }));
                break;
            case "technology":
            {
                var plcs = plcFilter.Length > 0
                    ? s.Plcs.Where(x => x.Name.Equals(plcFilter, StringComparison.OrdinalIgnoreCase)).ToList()
                    : s.Plcs;
                if (plcFilter.Length == 0 && s.Plcs.Count > 1)
                {
                    // 读默认：只列首个 PLC 并带 warning（与其它读一致）。
                    warnings.Add($"multiple PLCs present; defaulted to {s.Plcs[0].Name} for this read — specify plc to be explicit (mock)");
                    plcs = new List<PlcState> { s.Plcs[0] };
                }
                foreach (var plc in plcs)
                    foreach (var t in plc.Technology)
                        all.Add(Item(t.Name, t.Type, TechPath(plc.Name, t.Name), "technology",
                            t.Safety ? "R4" : "R0", new JsonObject
                            {
                                ["plc"] = plc.Name,
                                ["comment"] = t.Comment
                            }, t.Safety));
                break;
            }
            case "drive":
                foreach (var d in s.Devices.Where(d => d.Domain == "drive"
                             && (plcFilter.Length == 0 || d.Name.Equals(plcFilter, StringComparison.OrdinalIgnoreCase)
                                 || plcFilter.Equals("PLC_1", StringComparison.OrdinalIgnoreCase))))
                {
                    all.Add(Item(d.Name, d.Type, DevicePath(d.Name), "drive", "R0", new JsonObject
                    {
                        ["comment"] = d.Comment, ["itemCount"] = d.Items.Count
                    }));
                    foreach (var it in d.Items)
                        all.Add(Item(it.Name, it.Type, ItemPath(d.Name, it.Name), "drive",
                            it.Safety ? "R4" : "R0", new JsonObject
                            {
                                ["device"] = d.Name, ["orderNumber"] = it.OrderNumber, ["firmware"] = it.Firmware
                            }, it.Safety));
                }
                break;
            case "hmi":
                foreach (var d in s.Devices.Where(d => d.Domain == "hmi"
                             && (plcFilter.Length == 0 || d.Name.Equals(plcFilter, StringComparison.OrdinalIgnoreCase))))
                {
                    var unified = d.Type.Contains("Unified", StringComparison.OrdinalIgnoreCase);
                    all.Add(Item(d.Name, d.Type, DevicePath(d.Name), "hmi", "R0", new JsonObject
                    {
                        ["runtime"] = unified ? "Unified" : "Classic",
                        ["screenCount"] = d.Screens.Count,
                        ["comment"] = d.Comment
                    }));
                    foreach (var screen in d.Screens)
                        all.Add(Item(screen, unified ? "UnifiedScreen" : "HmiScreen",
                            new List<string> { "Project", $"Devices[{d.Name}]", $"Software[{d.SoftwareName}]", $"Screens[{screen}]" },
                            "hmi", "R0", new JsonObject { ["device"] = d.Name, ["runtime"] = unified ? "Unified" : "Classic" }));
                }
                break;
            case "library":
                foreach (var lib in s.Libraries)
                {
                    var libPath = lib.Kind == "project"
                        ? new List<string> { "Project", "ProjectLibrary" }
                        : new List<string> { "Project", $"GlobalLibraries[{lib.Name}]" };
                    all.Add(Item(lib.Name, lib.Kind == "project" ? "ProjectLibrary" : "GlobalLibrary",
                        libPath, "library", "R0", new JsonObject
                        {
                            ["kind"] = lib.Kind,
                            ["masterCopyCount"] = lib.MasterCopies.Count,
                            ["typeCount"] = lib.Types.Count
                        }));
                    foreach (var mc in lib.MasterCopies)
                        all.Add(Item(mc.Name, mc.Type,
                            new List<string>(libPath) { $"MasterCopies[{mc.Name}]" },
                            "library", mc.Safety ? "R4" : "R0", new JsonObject
                            {
                                ["library"] = lib.Name, ["version"] = mc.Version, ["kind"] = "masterCopy"
                            }, mc.Safety));
                    foreach (var lt in lib.Types)
                        all.Add(Item(lt.Name, lt.Type,
                            new List<string>(libPath) { $"Types[{lt.Name}]" },
                            "library", lt.Safety ? "R4" : "R0", new JsonObject
                            {
                                ["library"] = lib.Name, ["version"] = lt.Version, ["kind"] = "libraryType"
                            }, lt.Safety));
                }
                break;
            default:
                throw Unsupported("unknown domain list: " + domain);
        }

        var items = Page(all, offset, limit, x => (JsonObject)x.DeepClone());
        var o = PagedResult(s, "R0", warnings, all.Count, offset, limit, items);
        o["domain"] = domain;
        if (plcFilter.Length > 0) o["plc"] = plcFilter;
        else if (domain == "technology" && s.Plcs.Count > 0) o["plc"] = s.Plcs[0].Name;
        return o;
    }

    // ---------- generic object graph ----------
    private Node BuildGraph(SessionState s)
    {
        Node Mk(string name, string type, string domain, string kind = "object", bool safety = false,
            string? targetKey = null, JsonObject? attrs = null, string[]? writable = null, string[]? methods = null)
        {
            var n = new Node
            {
                Name = name, Type = type, Domain = domain, Kind = kind, Safety = safety,
                TargetKey = targetKey, Attributes = attrs ?? new JsonObject(),
                Risk = safety ? "R4" : "R0"
            };
            if (writable is not null) n.WritableAttrs.UnionWith(writable);
            if (methods is not null) n.Methods.AddRange(methods);
            return n;
        }
        Node Add(Node parent, Node child, string? segment = null)
        {
            child.Parent = parent;
            child.Segment = segment ?? child.Name;
            child.Path = new List<string>(parent.Path) { child.Segment };
            parent.Children.Add(child);
            return child;
        }
        Node Collection(Node parent, string name, string type, string domain)
            => Add(parent, Mk(name, type, domain, kind: "collection"));
        Node Item(Node collection, Node item)
        {
            // 集合项的规范路径段为 Collection[Name]（不含中间集合段），与契约示例一致。
            item.Parent = collection;
            item.Segment = $"{collection.Name}[{item.Name}]";
            item.Path = new List<string>(collection.Parent!.Path) { item.Segment };
            collection.Children.Add(item);
            return item;
        }

        var root = Mk("Project", "Project", "plc", targetKey: "project",
            attrs: new JsonObject
            {
                ["Name"] = s.Name, ["Path"] = s.ProjectPath, ["Version"] = "V20 (mock)",
                ["Author"] = s.Author, ["Comment"] = s.Comment,
                ["CreationDate"] = Iso(s.CreatedAt), ["Mock"] = true
            },
            writable: new[] { "Comment", "Author" }, methods: new[] { "Save" });
        root.Segment = "Project";
        root.Path = new List<string> { "Project" };

        var devices = Collection(root, "Devices", "DeviceCollection", "hardware");
        foreach (var d in s.Devices)
        {
            var devNode = Item(devices, Mk(d.Name, d.Type, d.Domain, targetKey: "device|" + d.Name,
                attrs: new JsonObject
                {
                    ["Name"] = d.Name, ["Type"] = d.Type, ["Comment"] = d.Comment,
                    ["Domain"] = d.Domain, ["Mock"] = true
                },
                writable: new[] { "Comment" },
                methods: d.Domain == "plc" ? new[] { "Compile", "Delete" } : new[] { "Delete" }));
            var items = Collection(devNode, "DeviceItems", "DeviceItemCollection", "hardware");
            foreach (var it in d.Items)
            {
                var attrs = new JsonObject
                {
                    ["Name"] = it.Name, ["Type"] = it.Type,
                    ["OrderNumber"] = it.OrderNumber, ["Firmware"] = it.Firmware,
                    ["Safety"] = it.Safety, ["Mock"] = true
                };
                foreach (var kv in it.Attributes) attrs[kv.Key] = kv.Value;
                Item(items, Mk(it.Name, it.Type, it.Safety ? "safety" : d.Domain,
                    safety: it.Safety, targetKey: $"item|{d.Name}|{it.Name}", attrs: attrs,
                    writable: it.Safety ? Array.Empty<string>() : new[] { "Comment", "IpAddress", "SubnetMask", "Gateway" },
                    methods: it.Safety ? Array.Empty<string>() : new[] { "Delete" }));
            }

            var plc = s.Plcs.FirstOrDefault(x => x.Name.Equals(d.Name, StringComparison.OrdinalIgnoreCase));
            if (plc is not null)
            {
                var software = Collection(devNode, "Software", "SoftwareCollection", "plc");
                var sw = Item(software, Mk(plc.Name, "PlcSoftware", "plc",
                    targetKey: "plc|" + plc.Name,
                    attrs: new JsonObject
                    {
                        ["Name"] = plc.Name, ["BlockCount"] = plc.Blocks.Count,
                        ["TagCount"] = plc.Tags.Count, ["Mock"] = true
                    },
                    writable: new[] { "Comment" }, methods: new[] { "Compile" }));

                var blockGroup = Add(sw, Mk("BlockGroup", "PlcBlockGroup", "plc"));
                var blocks = Collection(blockGroup, "Blocks", "PlcBlockCollection", "plc");
                foreach (var b in plc.Blocks)
                    Item(blocks, Mk(b.Name, b.Kind + "Block", b.Safety ? "safety" : "plc",
                        safety: b.Safety, targetKey: $"block|{plc.Name}|{b.Name}",
                        attrs: new JsonObject
                        {
                            ["Name"] = b.Name, ["Number"] = b.Number, ["Language"] = b.Language,
                            ["Kind"] = b.Kind, ["Group"] = b.Group, ["Safety"] = b.Safety,
                            ["Comment"] = b.Comment, ["Mock"] = true
                        },
                        writable: b.Safety ? Array.Empty<string>() : new[] { "Comment" },
                        methods: b.Safety ? new[] { "Export" } : new[] { "Compile", "Export", "Delete" }));

                var tagGroup = Add(sw, Mk("TagTableGroup", "PlcTagTableGroup", "plc"));
                var tables = Collection(tagGroup, "TagTables", "PlcTagTableCollection", "plc");
                foreach (var table in plc.TagTables)
                {
                    var tableNode = Item(tables, Mk(table, "PlcTagTable", "plc",
                        targetKey: $"tagTable|{plc.Name}|{table}",
                        attrs: new JsonObject { ["Name"] = table, ["Mock"] = true },
                        writable: new[] { "Comment" }, methods: new[] { "CreateTag", "Delete" }));
                    var tags = Collection(tableNode, "Tags", "PlcTagCollection", "plc");
                    foreach (var t in plc.Tags.Where(t => t.Table.Equals(table, StringComparison.OrdinalIgnoreCase)))
                        Item(tags, Mk(t.Name, "PlcTag", "plc",
                            targetKey: $"tag|{plc.Name}|{t.Name}",
                            attrs: new JsonObject
                            {
                                ["Name"] = t.Name, ["DataType"] = t.Type, ["Type"] = t.Type,
                                ["Address"] = t.Address, ["Table"] = t.Table,
                                ["Comment"] = t.Comment, ["Mock"] = true
                            },
                            writable: new[] { "Comment", "Address" }, methods: new[] { "Delete" }));
                }

                var typeGroup = Add(sw, Mk("TypeGroup", "PlcTypeGroup", "plc"));
                var types = Collection(typeGroup, "Types", "PlcTypeCollection", "plc");
                foreach (var t in plc.Types)
                    Item(types, Mk(t.Name, "UDT", t.Safety ? "safety" : "plc", safety: t.Safety,
                        targetKey: $"type|{plc.Name}|{t.Name}",
                        attrs: new JsonObject
                        {
                            ["Name"] = t.Name, ["Namespace"] = t.Namespace, ["Group"] = t.Group,
                            ["Safety"] = t.Safety, ["Mock"] = true
                        },
                        writable: t.Safety ? Array.Empty<string>() : new[] { "Comment" },
                        methods: t.Safety ? Array.Empty<string>() : new[] { "Delete" }));

                var srcGroup = Add(sw, Mk("ExternalSourceGroup", "ExternalSourceGroup", "plc"));
                var sources = Collection(srcGroup, "ExternalSources", "ExternalSourceCollection", "plc");
                foreach (var src in plc.ExternalSources)
                    Item(sources, Mk(src.Name, "ExternalSource", "plc",
                        targetKey: $"source|{plc.Name}|{src.Name}",
                        attrs: new JsonObject
                        {
                            ["Name"] = src.Name, ["Declared"] = StrArr(src.Declared), ["Mock"] = true
                        },
                        methods: new[] { "Delete" }));

                var tech = Collection(sw, "TechnologyObjects", "TechnologyObjectCollection", "technology");
                foreach (var t in plc.Technology)
                    Item(tech, Mk(t.Name, t.Type, t.Safety ? "safety" : "technology", safety: t.Safety,
                        targetKey: $"tech|{plc.Name}|{t.Name}",
                        attrs: new JsonObject
                        {
                            ["Name"] = t.Name, ["Type"] = t.Type, ["Comment"] = t.Comment,
                            ["Safety"] = t.Safety, ["Mock"] = true
                        },
                        writable: t.Safety ? Array.Empty<string>() : new[] { "Comment", "Velocity", "Setpoint" },
                        methods: t.Safety ? Array.Empty<string>() : new[] { "Delete" }));
            }
            else if (d.Domain == "hmi")
            {
                var software = Collection(devNode, "Software", "SoftwareCollection", "hmi");
                var unified = d.Type.Contains("Unified", StringComparison.OrdinalIgnoreCase);
                var sw = Item(software, Mk(d.SoftwareName, unified ? "HmiUnifiedSoftware" : "HmiSoftware", "hmi",
                    targetKey: "hmiSoftware|" + d.Name,
                    attrs: new JsonObject
                    {
                        ["Name"] = d.SoftwareName, ["Runtime"] = unified ? "Unified" : "Classic", ["Mock"] = true
                    },
                    writable: new[] { "Comment" }));
                var screens = Collection(sw, "Screens", "ScreenCollection", "hmi");
                foreach (var screen in d.Screens)
                    Item(screens, Mk(screen, unified ? "UnifiedScreen" : "HmiScreen", "hmi",
                        targetKey: $"screen|{d.Name}|{screen}",
                        attrs: new JsonObject { ["Name"] = screen, ["Mock"] = true },
                        writable: new[] { "Comment" }, methods: new[] { "Delete" }));
            }
        }

        var subnets = Collection(root, "Subnets", "SubnetCollection", "network");
        foreach (var sn in s.Subnets)
            Item(subnets, Mk(sn.Name, "Subnet", "network", targetKey: "subnet|" + sn.Name,
                attrs: new JsonObject
                {
                    ["Name"] = sn.Name, ["IpRange"] = sn.IpRange, ["SubnetMask"] = sn.SubnetMask,
                    ["Comment"] = sn.Comment, ["Mock"] = true
                },
                writable: new[] { "Comment", "IpRange" }, methods: new[] { "Delete" }));

        var nodes = Collection(root, "Nodes", "NetworkNodeCollection", "network");
        foreach (var n in s.Nodes)
            Item(nodes, Mk(n.Name, "NetworkNode", n.Safety ? "safety" : "network", safety: n.Safety,
                targetKey: "node|" + n.Name,
                attrs: new JsonObject
                {
                    ["Name"] = n.Name, ["Device"] = n.DeviceName,
                    ["Subnet"] = n.SubnetName is null ? null : JsonValue.Create(n.SubnetName),
                    ["IpAddress"] = n.IpAddress, ["Connected"] = n.SubnetName is not null,
                    ["Safety"] = n.Safety, ["Mock"] = true
                },
                writable: n.Safety ? Array.Empty<string>() : new[] { "Comment", "IpAddress" },
                methods: n.Safety ? Array.Empty<string>() : new[] { "Delete" }));

        var ioSystems = Collection(root, "IoSystems", "IoSystemCollection", "network");
        foreach (var io in s.IoSystems)
            Item(ioSystems, Mk(io.Name, "IoSystem", "network", targetKey: "iosystem|" + io.Name,
                attrs: new JsonObject
                {
                    ["Name"] = io.Name, ["Controller"] = io.Controller,
                    ["Devices"] = StrArr(io.Devices), ["Mock"] = true
                },
                writable: new[] { "Comment" }, methods: new[] { "Delete" }));

        foreach (var lib in s.Libraries)
        {
            Node libNode;
            if (lib.Kind == "project")
            {
                libNode = Add(root, Mk("ProjectLibrary", "ProjectLibrary", "library",
                    targetKey: "library|" + lib.Name,
                    attrs: new JsonObject { ["Name"] = lib.Name, ["Kind"] = "project", ["Mock"] = true },
                    writable: new[] { "Comment" }));
            }
            else
            {
                var globals = root.Children.FirstOrDefault(c => c.Name == "GlobalLibraries" && c.Kind == "collection")
                    ?? Collection(root, "GlobalLibraries", "GlobalLibraryCollection", "library");
                libNode = Item(globals, Mk(lib.Name, "GlobalLibrary", "library",
                    targetKey: "library|" + lib.Name,
                    attrs: new JsonObject { ["Name"] = lib.Name, ["Kind"] = "global", ["Mock"] = true },
                    writable: new[] { "Comment" }, methods: new[] { "Delete" }));
            }
            var mcs = Collection(libNode, "MasterCopies", "MasterCopyCollection", "library");
            foreach (var mc in lib.MasterCopies)
                Item(mcs, Mk(mc.Name, mc.Type, mc.Safety ? "safety" : "library", safety: mc.Safety,
                    targetKey: $"libMaster|{lib.Name}|{mc.Name}",
                    attrs: new JsonObject
                    {
                        ["Name"] = mc.Name, ["Type"] = mc.Type, ["Version"] = mc.Version,
                        ["Library"] = lib.Name, ["Safety"] = mc.Safety, ["Mock"] = true
                    },
                    writable: mc.Safety ? Array.Empty<string>() : new[] { "Comment" },
                    methods: mc.Safety ? Array.Empty<string>() : new[] { "Delete" }));
            var ltypes = Collection(libNode, "Types", "LibraryTypeCollection", "library");
            foreach (var lt in lib.Types)
                Item(ltypes, Mk(lt.Name, lt.Type, lt.Safety ? "safety" : "library", safety: lt.Safety,
                    targetKey: $"libType|{lib.Name}|{lt.Name}",
                    attrs: new JsonObject
                    {
                        ["Name"] = lt.Name, ["Type"] = lt.Type, ["Version"] = lt.Version,
                        ["Library"] = lib.Name, ["Safety"] = lt.Safety, ["Mock"] = true
                    },
                    writable: lt.Safety ? Array.Empty<string>() : new[] { "Comment" },
                    methods: lt.Safety ? Array.Empty<string>() : new[] { "Delete" }));
        }

        // 应用 attribute_set 覆盖（按规范路径+属性名）。
        void ApplyOverrides(Node n)
        {
            foreach (var kv in s.AttributeOverrides)
            {
                var sep = kv.Key.LastIndexOf('|');
                if (sep < 0) continue;
                var pathKey = kv.Key[..sep];
                var attr = kv.Key[(sep + 1)..];
                if (pathKey == string.Join("\u001f", n.Path))
                    n.Attributes[attr] = kv.Value.DeepClone();
            }
            foreach (var c in n.Children) ApplyOverrides(c);
        }
        ApplyOverrides(root);
        return root;
    }

    private static readonly Regex SegmentRe = new(
        @"^([A-Za-z_][A-Za-z0-9_ ]*?)(?:\[([^\[\]]+)\])?$", RegexOptions.Compiled);

    internal static List<string> ParsePath(JsonObject p, string key = "path", bool required = false)
    {
        var node = p[key];
        if (node is null)
        {
            if (required) throw Validation(key + " is required (array of path segments)");
            return new List<string> { "Project" };
        }
        if (node is JsonValue v && v.TryGetValue<string>(out var str))
        {
            // 容忍 "Project/Devices[PLC_1]" 字符串形态，规范化为段数组。
            if (str.Length == 0) return new List<string> { "Project" };
            node = new JsonArray(str.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => (JsonNode)JsonValue.Create(x.Trim())).ToArray());
        }
        if (node is not JsonArray arr)
            throw Validation(key + " must be an array of path segments");
        if (arr.Count == 0) return new List<string> { "Project" };
        if (arr.Count > 12) throw Validation(key + " too deep (max 12 segments)");
        var path = new List<string>();
        foreach (var segNode in arr)
        {
            var seg = segNode is JsonValue sv && sv.TryGetValue<string>(out var s2) ? s2 : "";
            if (seg.Length == 0 || seg.Length > 160 || seg.Contains("..")
                || seg.Contains('/') || seg.Contains('\\') || seg.Any(char.IsControl))
                throw Validation($"invalid path segment: '{seg}'");
            var m = SegmentRe.Match(seg);
            if (!m.Success) throw Validation($"invalid path segment: '{seg}'");
            var member = m.Groups[1].Value.Trim();
            CheckDangerousName(member, "path segment");
            if (member.StartsWith("__") || member.Equals("internal", StringComparison.OrdinalIgnoreCase))
                throw PolicyDenied("internal members are forbidden in object paths: " + seg);
            if (m.Groups[2].Success)
            {
                var keyPart = m.Groups[2].Value;
                if (keyPart.Length > 128 || keyPart.Contains(".."))
                    throw Validation($"invalid collection key in segment: '{seg}'");
            }
            path.Add(seg);
        }
        if (!path[0].Equals("Project", StringComparison.OrdinalIgnoreCase))
            path.Insert(0, "Project");
        else
            path[0] = "Project";
        return path;
    }

    private Node ResolvePath(SessionState s, List<string> path)
    {
        var node = BuildGraph(s);
        for (var i = 1; i < path.Count; i++)
        {
            var seg = path[i];
            var m = SegmentRe.Match(seg);
            var member = m.Groups[1].Value.Trim();
            var keyPart = m.Groups[2].Success ? m.Groups[2].Value : null;
            Node? next = null;
            if (keyPart is not null)
            {
                var coll = node.Children.FirstOrDefault(c => c.Kind == "collection"
                    && c.Name.Equals(member, StringComparison.OrdinalIgnoreCase));
                if (coll is not null)
                {
                    if (keyPart.StartsWith("#"))
                    {
                        if (!int.TryParse(keyPart[1..], out var idx) || idx < 0 || idx >= coll.Children.Count)
                            throw NotFound($"object not found at segment '{seg}'",
                                new JsonObject { ["path"] = PathArr(path), ["segment"] = seg });
                        next = coll.Children[idx];
                    }
                    else
                    {
                        next = coll.Children.FirstOrDefault(c =>
                            c.Name.Equals(keyPart, StringComparison.OrdinalIgnoreCase));
                    }
                }
            }
            else
            {
                next = node.Children.FirstOrDefault(c =>
                    c.Segment.Equals(seg, StringComparison.OrdinalIgnoreCase)
                    || c.Name.Equals(seg, StringComparison.OrdinalIgnoreCase));
                // 容忍直接用项名跳过集合段，如 ["Project","PLC_1"]。
                if (next is null)
                    next = node.Children.Where(c => c.Kind == "collection")
                        .SelectMany(c => c.Children)
                        .FirstOrDefault(c => c.Name.Equals(seg, StringComparison.OrdinalIgnoreCase));
            }
            if (next is null)
                throw NotFound($"object not found at segment '{seg}'",
                    new JsonObject
                    {
                        ["path"] = PathArr(path), ["segment"] = seg,
                        ["available"] = StrArr(node.Children.Select(c => c.Segment))
                    });
            node = next;
        }
        return node;
    }

    private static JsonObject ChildSummary(Node c) => new()
    {
        ["segment"] = c.Segment,
        ["name"] = c.Name,
        ["type"] = c.Type,
        ["kind"] = c.Kind,
        ["path"] = PathArr(c.Path),
        ["domain"] = c.Domain,
        ["risk"] = c.Risk,
        ["safety"] = c.Safety,
        ["readable"] = true,
        ["writable"] = !c.Safety && (c.WritableAttrs.Count > 0 || c.Methods.Count > 0)
    };

    private JsonObject ObjectBrowse(JsonObject p)
    {
        var s = GetSession(p);
        var path = ParsePath(p);
        var node = ResolvePath(s, path);
        var (offset, limit, warnings) = PageParams(p);
        var children = Page(node.Children, offset, limit, ChildSummary);
        var o = PagedResult(s, "R0", warnings, node.Children.Count, offset, limit,
            (JsonArray)children.DeepClone());
        o["path"] = PathArr(node.Path);
        o["name"] = node.Name;
        o["type"] = node.Type;
        o["domain"] = node.Domain;
        o["kind"] = node.Kind;
        o["safety"] = node.Safety;
        o["children"] = children;
        return o;
    }

    private JsonObject ObjectGet(JsonObject p)
    {
        var s = GetSession(p);
        var path = ParsePath(p);
        var node = ResolvePath(s, path);
        var o = Base(s);
        o["path"] = PathArr(node.Path);
        o["name"] = node.Name;
        o["type"] = node.Type;
        o["domain"] = node.Domain;
        o["kind"] = node.Kind;
        o["objectRisk"] = node.Risk;
        o["safety"] = node.Safety;
        o["readable"] = true;
        o["writable"] = !node.Safety && (node.WritableAttrs.Count > 0 || node.Methods.Count > 0);
        o["attributes"] = node.Attributes.DeepClone();
        o["dynamicAttributes"] = new JsonObject
        {
            ["childCount"] = node.Children.Count,
            ["children"] = StrArr(node.Children.Select(c => c.Segment)),
            ["writableAttributes"] = StrArr(node.WritableAttrs.OrderBy(x => x)),
            ["methods"] = StrArr(node.Methods),
            ["mock"] = true
        };
        o["childrenCount"] = node.Children.Count;
        o["methods"] = StrArr(node.Methods);
        return o;
    }

    private JsonObject AttributeGet(JsonObject p)
    {
        var s = GetSession(p);
        var path = ParsePath(p);
        var attribute = S(p, "attribute");
        if (attribute.Length == 0) attribute = S(p, "member");
        if (attribute.Length == 0) throw Validation("attribute is required");
        if (attribute.Length > 128 || attribute.Any(c => !char.IsLetterOrDigit(c) && c != '_'))
            throw Validation("invalid attribute name: " + attribute);
        CheckDangerousName(attribute, "attribute");
        var node = ResolvePath(s, path);
        var key = node.Attributes.Select(kv => kv.Key)
            .FirstOrDefault(k => k.Equals(attribute, StringComparison.OrdinalIgnoreCase));
        if (key is null)
        {
            var child = node.Children.FirstOrDefault(c =>
                c.Name.Equals(attribute, StringComparison.OrdinalIgnoreCase)
                || c.Segment.Equals(attribute, StringComparison.OrdinalIgnoreCase));
            if (child is not null)
            {
                var oc = Base(s);
                oc["path"] = PathArr(node.Path);
                oc["attribute"] = attribute;
                oc["value"] = ChildSummary(child);
                oc["kind"] = child.Kind;
                return oc;
            }
            throw NotFound($"attribute '{attribute}' not found on {node.Name}",
                new JsonObject
                {
                    ["path"] = PathArr(node.Path), ["attribute"] = attribute,
                    ["availableAttributes"] = StrArr(node.Attributes.Select(kv => kv.Key))
                });
        }
        var o = Base(s);
        o["path"] = PathArr(node.Path);
        o["attribute"] = key;
        o["value"] = Clone(node.Attributes[key]);
        o["writable"] = !node.Safety && node.WritableAttrs.Contains(key);
        o["safety"] = node.Safety;
        return o;
    }

    // ---------- operation plan / apply / status / rollback ----------
    private static readonly HashSet<string> CuratedActions = new(StringComparer.Ordinal)
    {
        "create_device", "plug_module", "delete_item", "create_subnet", "connect_node",
        "create_io_system", "connect_io", "create_technology_object", "delete_technology_object", "connect_technology_object_drive",
        "set_to_parameters", "set_profinet_names_irt",
        "instantiate_library", "import", "export",
        // 容忍的别名（契约外但无害）：驱动/HMI/画面创建归一到通用创建。
        "create_drive", "create_hmi", "create_screen"
    };
    private static readonly HashSet<string> KnownDomains = new(StringComparer.Ordinal)
    {
        "hardware", "network", "technology", "drive", "hmi", "library", "import_export", "plc", "safety"
    };
    private static readonly HashSet<string> TechTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "TO_PositioningAxis", "TO_SynchronousAxis", "TO_SpeedAxis", "PositioningAxis", "SynchronousAxis", "SpeedAxis", "PID_Compact", "PID_3Step",
        "OutputCam", "Cam", "CamTrack", "MeasuringInput", "ExternalEncoder", "Kinematics",
        "LeadingValueProxy", "TechnologyObject"
    };

    private static string ParamStr(PlanState plan, params string[] names)
    {
        foreach (var n in names)
        {
            var v = S(plan.Params, n);
            if (v.Length > 0) return v;
        }
        return "";
    }
    private static bool ParamBool(PlanState plan, string name, bool def = false) => B(plan.Params, name, def);

    private void ValidateJsonArgument(SessionState s, JsonNode? node, int depth = 0)
    {
        if (depth > 8) throw Validation("argument nesting too deep");
        switch (node)
        {
            case JsonObject o:
                foreach (var kv in o)
                {
                    if (kv.Key == "$objectPath")
                    {
                        var holder = new JsonObject { ["path"] = kv.Value?.DeepClone() };
                        ResolvePath(s, ParsePath(holder, "path", required: true));
                    }
                    else if (kv.Key == "$enum")
                    {
                        var t = kv.Value?.GetValue<string>() ?? "";
                        if (!t.StartsWith("Siemens.Engineering.", StringComparison.Ordinal)
                            || !Regex.IsMatch(t, @"^[A-Za-z_][A-Za-z0-9_.]*$"))
                            throw Validation("restricted $enum type must be a Siemens.Engineering.* type: " + t);
                        var val = S(o, "value");
                        if (!IdentRe.IsMatch(val)) throw Validation("invalid $enum value: " + val);
                    }
                    else if (kv.Key.StartsWith("$"))
                        throw Validation("unsupported argument directive: " + kv.Key);
                    else
                    {
                        CheckDangerousName(kv.Key, "argument member");
                        ValidateJsonArgument(s, kv.Value, depth + 1);
                    }
                }
                break;
            case JsonArray a:
                if (a.Count > 1000) throw Validation("argument array too large");
                foreach (var item in a) ValidateJsonArgument(s, item, depth + 1);
                break;
        }
    }

    private PlcState ResolvePlcForPlan(SessionState s, PlanState plan, List<string> warnings)
    {
        var plcName = ParamStr(plan, "plc", "plcName");
        if (plcName.Length == 0)
        {
            // 从 targetPath 的 Devices[PLC_x] 推断。
            foreach (var seg in plan.TargetPath)
            {
                var m = SegmentRe.Match(seg);
                if (m.Success && m.Groups[1].Value.Equals("Devices", StringComparison.OrdinalIgnoreCase)
                    && m.Groups[2].Success
                    && s.Plcs.Any(x => x.Name.Equals(m.Groups[2].Value, StringComparison.OrdinalIgnoreCase)))
                    plcName = m.Groups[2].Value;
            }
        }
        var holder = new JsonObject();
        if (plcName.Length > 0) holder["plc"] = plcName;
        return ResolvePlc(s, holder, write: true, warnings);
    }

    private (JsonObject Preview, JsonObject Snapshot, bool RollbackSupported, string Risk, string Fingerprint)
        ValidatePlan(SessionState s, PlanState plan, List<string> warnings)
    {
        JsonObject Preview(string summary, JsonObject change) => new()
        {
            ["summary"] = summary,
            ["kind"] = plan.Kind,
            ["domain"] = plan.Domain,
            ["action"] = plan.Action,
            ["member"] = plan.Member,
            ["targetPath"] = PathArr(plan.TargetPath),
            ["changes"] = new JsonArray(change),
            ["mock"] = true
        };
        string Fp(JsonObject snapshot) => Sha256Hex(
            plan.Kind + "|" + plan.Domain + "|" + plan.Action + "|" + plan.Member + "|"
            + string.Join("/", plan.TargetPath) + "|" + plan.Params.ToJsonString() + "|"
            + (plan.Value?.ToJsonString() ?? "") + "|" + plan.Arguments.ToJsonString() + "|"
            + snapshot.ToJsonString());

        if (plan.Kind == "attribute_set")
        {
            if (plan.Member.Length == 0) throw Validation("member (attribute name) is required for attribute_set");
            CheckDangerousName(plan.Member, "attribute");
            if (plan.Value is null) throw Validation("value is required for attribute_set");
            if (plan.Value is JsonObject or JsonArray)
                throw Validation("attribute_set value must be a JSON scalar");
            var node = ResolvePath(s, plan.TargetPath);
            if (node.Safety) throw SafetyDenied($"attribute_set on safety object '{node.Name}' is hard-denied (R4)");
            if (plan.Member.Equals("Name", StringComparison.OrdinalIgnoreCase))
                throw Unsupported("renaming via attribute_set is not supported (mock); create/delete instead");
            var attrKey = node.WritableAttrs.FirstOrDefault(a =>
                a.Equals(plan.Member, StringComparison.OrdinalIgnoreCase));
            if (attrKey is null)
                throw PolicyDenied($"attribute '{plan.Member}' is not writable on {node.Type} '{node.Name}' (allowlist only)",
                    new JsonObject { ["writableAttributes"] = StrArr(node.WritableAttrs), ["path"] = PathArr(node.Path) });
            plan.Member = attrKey;
            var valueStr = plan.Value is JsonValue jv && jv.TryGetValue<string>(out var vs) ? vs : null;
            if (attrKey is "IpAddress" or "Gateway")
            {
                if (valueStr is null || !System.Net.IPAddress.TryParse(valueStr, out var ip)
                    || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                    throw Validation($"attribute {attrKey} must be an IPv4 address, got '{valueStr}'");
            }
            if (attrKey == "Address")
            {
                // 标签地址变更：校验格式与冲突。
                var tagType = node.Attributes["DataType"]?.GetValue<string>() ?? "Bool";
                if (valueStr is null) throw Validation("Address value must be a string");
                ValidateTagAddress(tagType, valueStr, node.Name);
                var plcName = node.TargetKey?.Split('|').ElementAtOrDefault(1) ?? "";
                var plc = s.Plcs.FirstOrDefault(x => x.Name.Equals(plcName, StringComparison.OrdinalIgnoreCase));
                var owner = plc?.Tags.FirstOrDefault(t =>
                    t.Address.Equals(valueStr, StringComparison.OrdinalIgnoreCase)
                    && !t.Name.Equals(node.Name, StringComparison.OrdinalIgnoreCase));
                if (owner is not null)
                    throw Conflict($"address {valueStr} already used by tag '{owner.Name}'");
            }
            var old = node.Attributes.Select(kv => kv.Key)
                .FirstOrDefault(k => k.Equals(attrKey, StringComparison.OrdinalIgnoreCase)) is { } ok
                ? Clone(node.Attributes[ok]) : null;
            var snapshot = new JsonObject
            {
                ["targetPath"] = PathArr(node.Path), ["attribute"] = attrKey,
                ["oldValue"] = old, ["existed"] = old is not null, ["mock"] = true
            };
            var risk = attrKey is "IpAddress" or "SubnetMask" or "Gateway" or "Address" ? "R2" : "R1";
            return (Preview($"set {node.Name}.{attrKey} (mock)",
                new JsonObject { ["attribute"] = attrKey, ["before"] = Clone(old), ["after"] = Clone(plan.Value) }),
                snapshot, true, risk, Fp(snapshot));
        }

        if (plan.Kind == "method_call")
        {
            if (plan.Member.Length == 0) throw Validation("member (method name) is required for method_call");
            CheckDangerousName(plan.Member, "method");
            var node = ResolvePath(s, plan.TargetPath);
            if (node.Safety && !plan.Member.Equals("Export", StringComparison.OrdinalIgnoreCase))
                throw SafetyDenied($"method '{plan.Member}' on safety object '{node.Name}' is hard-denied (R4)");
            var method = node.Methods.FirstOrDefault(m =>
                m.Equals(plan.Member, StringComparison.OrdinalIgnoreCase));
            if (method is null)
                throw Unsupported($"method '{plan.Member}' is not allowlisted on {node.Type} '{node.Name}' (mock)",
                    new JsonObject { ["allowlistedMethods"] = StrArr(node.Methods), ["path"] = PathArr(node.Path) });
            plan.Member = method;
            ValidateJsonArgument(s, plan.Arguments);
            JsonObject snapshot;
            var rollback = false;
            var risk = "R1";
            if (method == "Delete")
            {
                risk = "R2"; rollback = true;
                snapshot = CaptureTarget(s, RequireDeletable(node));
            }
            else if (method == "CreateTag")
            {
                rollback = true;
                var (tn, tt, ta) = CreateTagArgs(plan);
                var plcName = node.TargetKey?.Split('|').ElementAtOrDefault(1) ?? "";
                var plc = s.Plcs.FirstOrDefault(x => x.Name.Equals(plcName, StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("PLC not found for CreateTag: " + plcName);
                if (IsSafetyName(tn)) throw SafetyDenied("creating safety tag '" + tn + "' is hard-denied (R4)");
                if (plc.Tags.Any(t => t.Name.Equals(tn, StringComparison.OrdinalIgnoreCase)))
                    throw Conflict($"tag '{tn}' already exists");
                ValidateTagAddress(tt, ta, tn);
                snapshot = new JsonObject
                {
                    ["targetPath"] = PathArr(node.Path), ["tag"] = tn, ["exists"] = false, ["mock"] = true
                };
            }
            else
            {
                snapshot = new JsonObject
                {
                    ["targetPath"] = PathArr(node.Path), ["name"] = node.Name, ["type"] = node.Type,
                    ["attributes"] = node.Attributes.DeepClone(), ["mock"] = true
                };
            }
            return (Preview($"call {node.Name}.{method} (mock)",
                new JsonObject { ["method"] = method, ["arguments"] = plan.Arguments.DeepClone() }),
                snapshot, rollback, risk, Fp(snapshot));
        }

        if (plan.Kind != "curated")
            throw Validation("kind must be attribute_set|method_call|curated, got: " + plan.Kind);
        if (!CuratedActions.Contains(plan.Action))
        {
            CheckDangerousName(plan.Action, "action");
            throw Unsupported("unsupported curated action: " + plan.Action,
                new JsonObject { ["supportedActions"] = StrArr(CuratedActions.OrderBy(x => x)) });
        }
        ValidateJsonArgument(s, plan.Params);

        switch (plan.Action)
        {
            case "create_device":
            case "create_drive":
            case "create_hmi":
            {
                var name = ParamStr(plan, "name", "deviceName");
                ValidateDisplayName(name, "name");
                if (IsSafetyName(name)) throw SafetyDenied("creating safety device '" + name + "' is hard-denied (R4)");
                var type = ParamStr(plan, "type", "deviceType", "typeIdentifier");
                if (type.Length == 0)
                    type = plan.Action == "create_drive" || plan.Domain == "drive" ? "SINAMICS G120"
                        : plan.Action == "create_hmi" || plan.Domain == "hmi" ? "HMI Unified"
                        : "PLC";
                CheckDangerousName(type, "device type");
                if (type.Contains("safety", StringComparison.OrdinalIgnoreCase) || type.StartsWith("F-", StringComparison.OrdinalIgnoreCase))
                    throw SafetyDenied("creating safety device type '" + type + "' is hard-denied (R4)");
                if (s.Devices.Any(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw Conflict($"device '{name}' already exists");
                var snapshot = new JsonObject
                {
                    ["exists"] = false, ["name"] = name, ["type"] = type,
                    ["devices"] = StrArr(s.Devices.Select(d => d.Name)), ["mock"] = true
                };
                return (Preview($"create device {name} ({type}) (mock)",
                    new JsonObject { ["create"] = name, ["type"] = type }), snapshot, true, "R2", Fp(snapshot));
            }
            case "plug_module":
            {
                var deviceName = ParamStr(plan, "device", "deviceName");
                if (deviceName.Length == 0)
                {
                    var node = ResolvePath(s, plan.TargetPath);
                    if (node.TargetKey is null || !node.TargetKey.StartsWith("device|"))
                        throw Validation("plug_module targetPath must be a device, or params.device is required");
                    deviceName = node.Name;
                }
                var dev = s.Devices.FirstOrDefault(d => d.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("device not found: " + deviceName);
                var name = ParamStr(plan, "name", "moduleName");
                ValidateDisplayName(name, "name");
                var type = ParamStr(plan, "type", "moduleType", "orderNumber");
                if (type.Length == 0) type = "DI 16x24VDC";
                if (IsSafetyName(name) || type.Contains("safety", StringComparison.OrdinalIgnoreCase)
                    || type.StartsWith("F-", StringComparison.OrdinalIgnoreCase)
                    || Regex.IsMatch(type, @"(?i)\bF-DI\b|\bF-DQ\b|\bF-AI\b|\bF-AQ\b"))
                    throw SafetyDenied("plugging safety module '" + name + "' (" + type + ") is hard-denied (R4)");
                if (dev.Items.Any(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw Conflict($"module '{name}' already exists on device '{dev.Name}'");
                var snapshot = new JsonObject
                {
                    ["device"] = dev.Name, ["exists"] = false, ["name"] = name, ["type"] = type,
                    ["items"] = StrArr(dev.Items.Select(i => i.Name)), ["mock"] = true
                };
                return (Preview($"plug module {name} into {dev.Name} (mock)",
                    new JsonObject { ["create"] = name, ["device"] = dev.Name, ["type"] = type }),
                    snapshot, true, "R2", Fp(snapshot));
            }
            case "delete_item":
            {
                var node = ResolvePath(s, plan.TargetPath);
                if (node.Safety) throw SafetyDenied($"deleting safety object '{node.Name}' is hard-denied (R4)");
                var snapshot = CaptureTarget(s, RequireDeletable(node));
                return (Preview($"delete {node.Name} ({node.Type}) (mock)",
                    new JsonObject { ["delete"] = node.Name, ["path"] = PathArr(node.Path) }),
                    snapshot, true, "R2", Fp(snapshot));
            }
            case "create_subnet":
            {
                var name = ParamStr(plan, "name", "subnetName");
                ValidateDisplayName(name, "name");
                if (s.Subnets.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw Conflict($"subnet '{name}' already exists");
                var snapshot = new JsonObject
                {
                    ["exists"] = false, ["name"] = name,
                    ["subnets"] = StrArr(s.Subnets.Select(x => x.Name)), ["mock"] = true
                };
                return (Preview($"create subnet {name} (mock)",
                    new JsonObject { ["create"] = name }), snapshot, true, "R1", Fp(snapshot));
            }
            case "connect_node":
            {
                var nodeName = ParamStr(plan, "node", "nodeName", "device", "deviceName");
                var subnetName = ParamStr(plan, "subnet", "subnetName");
                if (subnetName.Length == 0) throw Validation("params.subnet is required for connect_node");
                var subnet = s.Subnets.FirstOrDefault(x => x.Name.Equals(subnetName, StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("subnet not found: " + subnetName);
                var netNode = FindNetworkNode(s, plan, nodeName);
                if (netNode.Safety) throw SafetyDenied($"connecting safety node '{netNode.Name}' is hard-denied (R4)");
                var snapshot = new JsonObject
                {
                    ["node"] = netNode.Name,
                    ["oldSubnet"] = netNode.SubnetName is null ? null : JsonValue.Create(netNode.SubnetName),
                    ["newSubnet"] = subnet.Name, ["mock"] = true
                };
                return (Preview($"connect node {netNode.Name} to subnet {subnet.Name} (mock)",
                    new JsonObject { ["node"] = netNode.Name, ["before"] = Clone(snapshot["oldSubnet"]), ["after"] = subnet.Name }),
                    snapshot, true, "R2", Fp(snapshot));
            }
            case "create_io_system":
            {
                var name = ParamStr(plan, "name", "ioSystemName");
                ValidateDisplayName(name, "name");
                var controller = ParamStr(plan, "controller", "plc", "device");
                if (controller.Length > 0
                    && !s.Devices.Any(d => d.Name.Equals(controller, StringComparison.OrdinalIgnoreCase)))
                    throw NotFound("controller device not found: " + controller);
                if (s.IoSystems.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw Conflict($"IO system '{name}' already exists");
                var snapshot = new JsonObject
                {
                    ["exists"] = false, ["name"] = name, ["controller"] = controller,
                    ["ioSystems"] = StrArr(s.IoSystems.Select(x => x.Name)), ["mock"] = true
                };
                return (Preview($"create IO system {name} (mock)",
                    new JsonObject { ["create"] = name, ["controller"] = controller }),
                    snapshot, true, "R1", Fp(snapshot));
            }
            case "connect_io":
            {
                var deviceName = ParamStr(plan, "device", "deviceName", "name");
                var ioName = ParamStr(plan, "ioSystem", "ioSystemName", "subnet");
                if (deviceName.Length == 0 || ioName.Length == 0)
                    throw Validation("params.device and params.ioSystem are required for connect_io");
                var dev = s.Devices.FirstOrDefault(d => d.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("device not found: " + deviceName);
                var io = s.IoSystems.FirstOrDefault(x => x.Name.Equals(ioName, StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("IO system not found: " + ioName);
                if (io.Devices.Any(d => d.Equals(dev.Name, StringComparison.OrdinalIgnoreCase)))
                    throw Conflict($"device '{dev.Name}' is already connected to IO system '{io.Name}'");
                var snapshot = new JsonObject
                {
                    ["device"] = dev.Name, ["ioSystem"] = io.Name,
                    ["devices"] = StrArr(io.Devices), ["mock"] = true
                };
                return (Preview($"connect device {dev.Name} to IO system {io.Name} (mock)",
                    new JsonObject { ["device"] = dev.Name, ["ioSystem"] = io.Name }),
                    snapshot, true, "R2", Fp(snapshot));
            }
            case "create_technology_object":
            {
                var plc = ResolvePlcForPlan(s, plan, warnings);
                var name = ParamStr(plan, "name", "objectName");
                ValidateDisplayName(name, "name");
                var type = ParamStr(plan, "type", "objectType", "technologyType");
                if (type.Length == 0) type = "TO_PositioningAxis";
                if (IsSafetyName(name) || type.Contains("safety", StringComparison.OrdinalIgnoreCase))
                    throw SafetyDenied("creating safety technology object '" + name + "' is hard-denied (R4)");
                if (!TechTypes.Contains(type))
                    throw Unsupported("unsupported technology object type: " + type,
                        new JsonObject { ["supportedTypes"] = StrArr(TechTypes.OrderBy(x => x)) });
                if (plc.Technology.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw Conflict($"technology object '{name}' already exists on {plc.Name}");
                var snapshot = new JsonObject
                {
                    ["plc"] = plc.Name, ["exists"] = false, ["name"] = name, ["type"] = type,
                    ["technologyObjects"] = StrArr(plc.Technology.Select(t => t.Name)), ["mock"] = true
                };
                return (Preview($"create technology object {name} ({type}) on {plc.Name} (mock)",
                    new JsonObject { ["create"] = name, ["type"] = type, ["plc"] = plc.Name }),
                    snapshot, true, "R1", Fp(snapshot));
            }
            case "connect_technology_object_drive":
            {
                var plc = ResolvePlcForPlan(s, plan, warnings);
                var axis = ParamStr(plan, "axis", "name");
                var deviceName = ParamStr(plan, "device", "deviceName");
                var telegram = ParamStr(plan, "telegram");
                if (telegram.Length == 0) telegram = "102";
                if (!plc.Technology.Any(t => t.Name.Equals(axis, StringComparison.OrdinalIgnoreCase)))
                    throw NotFound("technology object not found: " + axis);
                var dev = s.Devices.FirstOrDefault(d => d.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("device not found: " + deviceName);
                var snapshot = new JsonObject
                {
                    ["plc"] = plc.Name, ["axis"] = axis, ["device"] = dev.Name,
                    ["telegram"] = telegram, ["mock"] = true
                };
                return (Preview($"connect TO {axis} to telegram {telegram} on {dev.Name} (mock)",
                    new JsonObject { ["axis"] = axis, ["device"] = dev.Name, ["telegram"] = telegram }),
                    snapshot, true, "R2", Fp(snapshot));
            }
            case "set_to_parameters":
            {
                var plc = ResolvePlcForPlan(s, plan, warnings);
                var axis = ParamStr(plan, "axis", "name");
                if (!plc.Technology.Any(t => t.Name.Equals(axis, StringComparison.OrdinalIgnoreCase)))
                    throw NotFound("technology object not found: " + axis);
                var snapshot = new JsonObject { ["plc"] = plc.Name, ["axis"] = axis, ["mock"] = true };
                return (Preview($"set TO parameters on {axis} (mock)",
                    new JsonObject { ["axis"] = axis }), snapshot, false, "R2", Fp(snapshot));
            }
            case "set_profinet_names_irt":
            {
                var snapshot = new JsonObject { ["mock"] = true };
                return (Preview("set PROFINET names/IRT/topology (mock)",
                    new JsonObject()), snapshot, false, "R2", Fp(snapshot));
            }
            case "delete_technology_object":
            {
                string targetKey;
                var name = ParamStr(plan, "name", "objectName");
                if (name.Length > 0)
                {
                    var plc = ResolvePlcForPlan(s, plan, warnings);
                    var tech = plc.Technology.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                        ?? throw NotFound("technology object not found: " + name);
                    if (tech.Safety) throw SafetyDenied($"deleting safety technology object '{name}' is hard-denied (R4)");
                    targetKey = $"tech|{plc.Name}|{tech.Name}";
                }
                else
                {
                    var node = ResolvePath(s, plan.TargetPath);
                    if (node.Safety) throw SafetyDenied($"deleting safety technology object '{node.Name}' is hard-denied (R4)");
                    if (node.TargetKey is null || !node.TargetKey.StartsWith("tech|"))
                        throw Validation("delete_technology_object targetPath must be a technology object, or params.name is required");
                    targetKey = node.TargetKey;
                }
                var snapshot = CaptureTarget(s, targetKey);
                return (Preview($"delete technology object {targetKey.Split('|')[^1]} (mock)",
                    new JsonObject { ["delete"] = targetKey.Split('|')[^1] }),
                    snapshot, true, "R2", Fp(snapshot));
            }
            case "create_screen":
            {
                var deviceName = ParamStr(plan, "device", "deviceName", "hmi");
                var dev = s.Devices.FirstOrDefault(d => d.Domain == "hmi"
                        && (deviceName.Length == 0 || d.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase)))
                    ?? throw NotFound("HMI device not found: " + deviceName);
                var name = ParamStr(plan, "name", "screenName");
                ValidateDisplayName(name, "name");
                if (dev.Screens.Any(x => x.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw Conflict($"screen '{name}' already exists on {dev.Name}");
                var snapshot = new JsonObject
                {
                    ["device"] = dev.Name, ["exists"] = false, ["name"] = name,
                    ["screens"] = StrArr(dev.Screens), ["mock"] = true
                };
                return (Preview($"create HMI screen {name} on {dev.Name} (mock)",
                    new JsonObject { ["create"] = name, ["device"] = dev.Name }),
                    snapshot, true, "R1", Fp(snapshot));
            }
            case "instantiate_library":
            {
                var (lib, item, isType) = ResolveLibraryItem(s, plan);
                if (item.Safety) throw SafetyDenied($"instantiating safety library item '{item.Name}' is hard-denied (R4)");
                var plc = ResolvePlcForPlan(s, plan, warnings);
                var name = ParamStr(plan, "name", "instanceName");
                if (name.Length == 0) name = item.Name + "_Instance";
                ValidateDisplayName(name, "name");
                if (IsSafetyName(name)) throw SafetyDenied("instantiating as safety object '" + name + "' is hard-denied (R4)");
                var exists = isType
                    ? plc.Types.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    : plc.Blocks.Any(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                      || plc.Types.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (exists) throw Conflict($"'{name}' already exists on {plc.Name}");
                var snapshot = new JsonObject
                {
                    ["library"] = lib.Name, ["source"] = item.Name, ["isType"] = isType,
                    ["plc"] = plc.Name, ["exists"] = false, ["name"] = name, ["mock"] = true
                };
                return (Preview($"instantiate library item {item.Name} as {name} on {plc.Name} (mock)",
                    new JsonObject { ["create"] = name, ["source"] = item.Name, ["plc"] = plc.Name }),
                    snapshot, true, "R2", Fp(snapshot));
            }
            case "import":
            {
                var path = ParamStr(plan, "path", "filePath", "sourcePath");
                if (path.Length == 0) throw Validation("params.path is required for import");
                CheckAllowedRoots(path, "import");
                var content = ParamStr(plan, "content", "xml", "scl");
                if (content.Length > 0) CheckMaxInput(content, "import content");
                var kind = ParamStr(plan, "kind", "objectKind").ToLowerInvariant();
                if (kind.Length == 0) kind = "block";
                if (kind is not ("block" or "scl" or "tag" or "type" or "udt" or "library" or "device"))
                    throw Unsupported("unsupported import kind: " + kind);
                var ext = Path.GetExtension(path.Split('\\', '/')[^1]).ToLowerInvariant();
                if (ext.Length > 0 && ext is not (".xml" or ".scl" or ".json" or ".zap20" or ".ap20"))
                    throw Validation("unsupported import file extension: " + ext);
                var name = ParamStr(plan, "name", "objectName");
                if (name.Length == 0)
                    name = Path.GetFileNameWithoutExtension(path.TrimEnd('\\', '/').Split('\\', '/')[^1]);
                ValidateDisplayName(name, "name");
                if (IsSafetyName(name)) throw SafetyDenied("importing safety object '" + name + "' is hard-denied (R4)");
                var overwrite = ParamBool(plan, "overwrite");
                string? plcName = null;
                var exists = false;
                string? existingKey = null;
                if (kind is "block" or "scl" or "type" or "udt" or "tag")
                {
                    var plc = ResolvePlcForPlan(s, plan, warnings);
                    plcName = plc.Name;
                    if (kind is "type" or "udt")
                    {
                        exists = plc.Types.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                        existingKey = $"type|{plc.Name}|{name}";
                    }
                    else if (kind == "tag")
                    {
                        exists = plc.Tags.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                        existingKey = $"tag|{plc.Name}|{name}";
                    }
                    else
                    {
                        var blk = plc.Blocks.FirstOrDefault(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                        if (blk is { Safety: true })
                            throw SafetyDenied($"importing over safety block '{name}' is hard-denied (R4)");
                        exists = blk is not null;
                        existingKey = $"block|{plc.Name}|{name}";
                    }
                }
                else if (kind == "device")
                {
                    exists = s.Devices.Any(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    existingKey = "device|" + name;
                }
                else // library
                {
                    exists = s.Libraries.Any(l => l.MasterCopies.Any(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
                    existingKey = "libMaster|ProjectLibrary|" + name;
                }
                if (exists && !overwrite)
                    throw Conflict($"import target '{name}' already exists; pass params.overwrite=true to replace",
                        new JsonObject { ["name"] = name, ["kind"] = kind });
                var snapshot = new JsonObject
                {
                    ["path"] = path, ["kind"] = kind, ["name"] = name,
                    ["plc"] = plcName is null ? null : JsonValue.Create(plcName),
                    ["exists"] = exists, ["overwrite"] = overwrite,
                    ["existing"] = exists && existingKey is not null ? CaptureTarget(s, existingKey) : null,
                    ["mock"] = true
                };
                return (Preview($"import {kind} {name} from {path} (mock)",
                    new JsonObject { ["import"] = name, ["kind"] = kind, ["path"] = path }),
                    snapshot, true, "R2", Fp(snapshot));
            }
            case "export":
            {
                var dest = ParamStr(plan, "path", "filePath", "destinationPath", "outputPath");
                if (dest.Length > 0) CheckAllowedRoots(dest, "export");
                Node node;
                var name = ParamStr(plan, "name", "objectName", "blockName");
                if (plan.TargetPathSupplied)
                {
                    node = ResolvePath(s, plan.TargetPath);
                }
                else if (name.Length > 0)
                {
                    var plc = ResolvePlcForPlan(s, plan, warnings);
                    var blk = plc.Blocks.FirstOrDefault(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                        ?? throw NotFound("export target block not found: " + name);
                    node = ResolvePath(s, BlockPath(plc.Name, blk.Name));
                }
                else
                {
                    node = ResolvePath(s, plan.TargetPath);
                }
                var snapshot = new JsonObject
                {
                    ["targetPath"] = PathArr(node.Path), ["name"] = node.Name, ["type"] = node.Type,
                    ["destination"] = dest, ["attributes"] = node.Attributes.DeepClone(), ["mock"] = true
                };
                warnings.Add("export produces mock content only; no real file is written");
                return (Preview($"export {node.Name} (mock)",
                    new JsonObject { ["export"] = node.Name, ["destination"] = dest }),
                    snapshot, false, "R1", Fp(snapshot));
            }
            default:
                throw Unsupported("unsupported curated action: " + plan.Action);
        }
    }

    private static (string Name, string Type, string Address) CreateTagArgs(PlanState plan)
    {
        string name = "", type = "", address = "";
        if (plan.Arguments.Count > 0 && plan.Arguments[0] is JsonObject o)
        {
            name = S(o, "name"); type = S(o, "type"); address = S(o, "address");
        }
        else if (plan.Arguments.Count >= 3)
        {
            name = plan.Arguments[0]?.GetValue<string>() ?? "";
            type = plan.Arguments[1]?.GetValue<string>() ?? "";
            address = plan.Arguments[2]?.GetValue<string>() ?? "";
        }
        if (name.Length == 0) name = ParamStr(plan, "name", "tagName");
        if (type.Length == 0) type = ParamStr(plan, "type", "dataType");
        if (address.Length == 0) address = ParamStr(plan, "address");
        if (name.Length == 0 || type.Length == 0 || address.Length == 0)
            throw Validation("CreateTag needs name, type, address (arguments or params)");
        return (name, type, address);
    }

    private NetworkNodeState FindNetworkNode(SessionState s, PlanState plan, string nodeName)
    {
        if (nodeName.Length == 0 && plan.TargetPathSupplied)
        {
            var node = ResolvePath(s, plan.TargetPath);
            if (node.TargetKey is not null && node.TargetKey.StartsWith("node|"))
                nodeName = node.Name;
            else if (node.TargetKey is not null && node.TargetKey.StartsWith("device|"))
                nodeName = node.Name;
        }
        if (nodeName.Length == 0) throw Validation("params.node (or device) is required for connect_node");
        return s.Nodes.FirstOrDefault(n => n.Name.Equals(nodeName, StringComparison.OrdinalIgnoreCase)
                || n.DeviceName.Equals(nodeName, StringComparison.OrdinalIgnoreCase))
            ?? throw NotFound("network node not found: " + nodeName);
    }

    private (LibraryState Lib, LibraryItemState Item, bool IsType) ResolveLibraryItem(SessionState s, PlanState plan)
    {
        if (plan.TargetPathSupplied)
        {
            var node = ResolvePath(s, plan.TargetPath);
            if (node.TargetKey is not null
                && (node.TargetKey.StartsWith("libMaster|") || node.TargetKey.StartsWith("libType|")))
            {
                var parts = node.TargetKey.Split('|');
                var lib = s.Libraries.First(l => l.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
                var isType = parts[0] == "libType";
                var item = (isType ? lib.Types : lib.MasterCopies)
                    .First(i => i.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                return (lib, item, isType);
            }
        }
        var source = ParamStr(plan, "source", "sourceName", "masterCopy", "libraryItem", "item");
        if (source.Length == 0)
            throw Validation("instantiate_library needs targetPath to a library item or params.source");
        foreach (var lib in s.Libraries)
        {
            var mc = lib.MasterCopies.FirstOrDefault(i => i.Name.Equals(source, StringComparison.OrdinalIgnoreCase));
            if (mc is not null) return (lib, mc, false);
            var lt = lib.Types.FirstOrDefault(i => i.Name.Equals(source, StringComparison.OrdinalIgnoreCase));
            if (lt is not null) return (lib, lt, true);
        }
        throw NotFound("library item not found: " + source);
    }

    private static string RequireDeletable(Node node)
    {
        if (node.TargetKey is null || node.Kind == "collection"
            || node.TargetKey is "project" or "library|ProjectLibrary"
            || node.TargetKey.StartsWith("plc|") || node.TargetKey.StartsWith("hmiSoftware|"))
            throw Unsupported($"deleting '{node.Name}' ({node.Type}) is not supported (mock)",
                new JsonObject
                {
                    ["path"] = PathArr(node.Path),
                    ["manualRecovery"] = "请在 TIA Portal 中人工处理该结构删除（mock 不执行）。"
                });
        return node.TargetKey;
    }

    // ---------- capture / delete / restore underlying mock objects ----------
    private static JsonNode? Ser<T>(T obj) => JsonSerializer.SerializeToNode(obj);
    private static T Deser<T>(JsonNode? node) where T : new() =>
        node is null ? new T() : node.Deserialize<T>() ?? new T();

    private PlcState PlcByName(SessionState s, string name) =>
        s.Plcs.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw NotFound("PLC not found: " + name);

    private JsonObject CaptureTarget(SessionState s, string targetKey)
    {
        var parts = targetKey.Split('|');
        var kind = parts[0];
        JsonObject Cap(JsonNode? data, JsonObject? extra = null) => new()
        {
            ["targetKey"] = targetKey, ["kind"] = kind, ["data"] = data,
            ["extra"] = extra ?? new JsonObject(), ["mock"] = true
        };
        switch (kind)
        {
            case "device":
            {
                var d = s.Devices.FirstOrDefault(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("device not found: " + parts[1]);
                var plc = s.Plcs.FirstOrDefault(x => x.Name.Equals(d.Name, StringComparison.OrdinalIgnoreCase));
                return Cap(Ser(d), new JsonObject
                {
                    ["plc"] = plc is null ? null : Ser(plc),
                    ["nodes"] = new JsonArray(s.Nodes
                        .Where(n => n.DeviceName.Equals(d.Name, StringComparison.OrdinalIgnoreCase))
                        .Select(n => Ser(n)).ToArray()),
                    ["ioSystems"] = StrArr(s.IoSystems
                        .Where(io => io.Devices.Any(x => x.Equals(d.Name, StringComparison.OrdinalIgnoreCase)))
                        .Select(io => io.Name))
                });
            }
            case "item":
            {
                var d = s.Devices.FirstOrDefault(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("device not found: " + parts[1]);
                var it = d.Items.FirstOrDefault(x => x.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("device item not found: " + parts[2]);
                return Cap(Ser(it), new JsonObject { ["device"] = d.Name });
            }
            case "subnet":
            {
                var sn = s.Subnets.FirstOrDefault(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("subnet not found: " + parts[1]);
                return Cap(Ser(sn), new JsonObject
                {
                    ["connectedNodes"] = StrArr(s.Nodes
                        .Where(n => sn.Name.Equals(n.SubnetName, StringComparison.OrdinalIgnoreCase))
                        .Select(n => n.Name))
                });
            }
            case "node":
            {
                var n = s.Nodes.FirstOrDefault(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("network node not found: " + parts[1]);
                return Cap(Ser(n));
            }
            case "iosystem":
            {
                var io = s.IoSystems.FirstOrDefault(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("IO system not found: " + parts[1]);
                return Cap(Ser(io));
            }
            case "tech":
            {
                var plc = PlcByName(s, parts[1]);
                var t = plc.Technology.FirstOrDefault(x => x.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("technology object not found: " + parts[2]);
                return Cap(Ser(t), new JsonObject { ["plc"] = plc.Name });
            }
            case "block":
            {
                var plc = PlcByName(s, parts[1]);
                var b = plc.Blocks.FirstOrDefault(x => x.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("block not found: " + parts[2]);
                return Cap(Ser(b), new JsonObject { ["plc"] = plc.Name });
            }
            case "tag":
            {
                var plc = PlcByName(s, parts[1]);
                var t = plc.Tags.FirstOrDefault(x => x.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("tag not found: " + parts[2]);
                return Cap(Ser(t), new JsonObject { ["plc"] = plc.Name });
            }
            case "type":
            {
                var plc = PlcByName(s, parts[1]);
                var t = plc.Types.FirstOrDefault(x => x.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("type not found: " + parts[2]);
                return Cap(Ser(t), new JsonObject { ["plc"] = plc.Name });
            }
            case "source":
            {
                var plc = PlcByName(s, parts[1]);
                var src = plc.ExternalSources.FirstOrDefault(x => x.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("external source not found: " + parts[2]);
                return Cap(Ser(src), new JsonObject { ["plc"] = plc.Name });
            }
            case "tagTable":
            {
                var plc = PlcByName(s, parts[1]);
                if (!plc.TagTables.Any(t => t.Equals(parts[2], StringComparison.OrdinalIgnoreCase)))
                    throw NotFound("tag table not found: " + parts[2]);
                return Cap(new JsonObject { ["Name"] = parts[2] }, new JsonObject
                {
                    ["plc"] = plc.Name,
                    ["tags"] = new JsonArray(plc.Tags
                        .Where(t => t.Table.Equals(parts[2], StringComparison.OrdinalIgnoreCase))
                        .Select(t => Ser(t)).ToArray())
                });
            }
            case "screen":
            {
                var d = s.Devices.FirstOrDefault(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("HMI device not found: " + parts[1]);
                if (!d.Screens.Any(x => x.Equals(parts[2], StringComparison.OrdinalIgnoreCase)))
                    throw NotFound("screen not found: " + parts[2]);
                return Cap(new JsonObject { ["Name"] = parts[2] }, new JsonObject { ["device"] = d.Name });
            }
            case "libMaster":
            case "libType":
            {
                var lib = s.Libraries.FirstOrDefault(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("library not found: " + parts[1]);
                var item = (kind == "libMaster" ? lib.MasterCopies : lib.Types)
                    .FirstOrDefault(x => x.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("library item not found: " + parts[2]);
                return Cap(Ser(item), new JsonObject { ["library"] = lib.Name });
            }
            case "library":
            {
                var lib = s.Libraries.FirstOrDefault(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                    ?? throw NotFound("library not found: " + parts[1]);
                return Cap(Ser(lib));
            }
            default:
                throw Unsupported("cannot capture/delete target kind: " + kind);
        }
    }

    private JsonObject DeleteUnderlying(SessionState s, string targetKey)
    {
        var capture = CaptureTarget(s, targetKey);
        var parts = targetKey.Split('|');
        switch (parts[0])
        {
            case "device":
                s.Devices.RemoveAll(d => d.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
                s.Plcs.RemoveAll(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
                s.Nodes.RemoveAll(n => n.DeviceName.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
                foreach (var io in s.IoSystems)
                    io.Devices.RemoveAll(d => d.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
                break;
            case "item":
                s.Devices.First(d => d.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                    .Items.RemoveAll(i => i.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                break;
            case "subnet":
                foreach (var n in s.Nodes.Where(n => parts[1].Equals(n.SubnetName, StringComparison.OrdinalIgnoreCase)))
                    n.SubnetName = null;
                s.Subnets.RemoveAll(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
                break;
            case "node":
                s.Nodes.RemoveAll(n => n.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
                break;
            case "iosystem":
                s.IoSystems.RemoveAll(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
                break;
            case "tech":
                PlcByName(s, parts[1]).Technology.RemoveAll(t => t.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                break;
            case "block":
                PlcByName(s, parts[1]).Blocks.RemoveAll(b => b.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                break;
            case "tag":
                PlcByName(s, parts[1]).Tags.RemoveAll(t => t.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                break;
            case "type":
                PlcByName(s, parts[1]).Types.RemoveAll(t => t.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                break;
            case "source":
                PlcByName(s, parts[1]).ExternalSources.RemoveAll(x => x.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                break;
            case "tagTable":
            {
                var plc = PlcByName(s, parts[1]);
                plc.TagTables.RemoveAll(t => t.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                plc.Tags.RemoveAll(t => t.Table.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                break;
            }
            case "screen":
                s.Devices.First(d => d.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                    .Screens.RemoveAll(x => x.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                break;
            case "libMaster":
                s.Libraries.First(l => l.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                    .MasterCopies.RemoveAll(i => i.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                break;
            case "libType":
                s.Libraries.First(l => l.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                    .Types.RemoveAll(i => i.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                break;
            case "library":
                s.Libraries.RemoveAll(l => l.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
                break;
            default:
                throw Unsupported("cannot delete target kind: " + parts[0]);
        }
        s.Dirty = true;
        return capture;
    }

    private void RestoreDeleted(SessionState s, JsonObject capture)
    {
        var targetKey = S(capture, "targetKey");
        var parts = targetKey.Split('|');
        var data = capture["data"];
        var extra = capture["extra"] as JsonObject ?? new JsonObject();
        void EnsureAbsent(bool exists, string what)
        {
            if (exists) throw Conflict($"cannot rollback: {what} already exists again (mock)");
        }
        switch (parts[0])
        {
            case "device":
            {
                EnsureAbsent(s.Devices.Any(d => d.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase)), "device " + parts[1]);
                var dev = Deser<DeviceState>(data);
                s.Devices.Add(dev);
                if (extra["plc"] is not null)
                {
                    var plc = Deser<PlcState>(extra["plc"]);
                    if (!s.Plcs.Any(x => x.Name.Equals(plc.Name, StringComparison.OrdinalIgnoreCase)))
                        s.Plcs.Add(plc);
                }
                if (extra["nodes"] is JsonArray nodes)
                    foreach (var n in nodes)
                    {
                        var node = Deser<NetworkNodeState>(n);
                        if (!s.Nodes.Any(x => x.Name.Equals(node.Name, StringComparison.OrdinalIgnoreCase)))
                            s.Nodes.Add(node);
                    }
                if (extra["ioSystems"] is JsonArray ios)
                    foreach (var ioName in ios.Select(x => x?.GetValue<string>() ?? ""))
                    {
                        var io = s.IoSystems.FirstOrDefault(x => x.Name.Equals(ioName, StringComparison.OrdinalIgnoreCase));
                        if (io is not null && !io.Devices.Contains(dev.Name)) io.Devices.Add(dev.Name);
                    }
                break;
            }
            case "item":
            {
                var dev = s.Devices.FirstOrDefault(d => d.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                    ?? throw Conflict("cannot rollback: parent device no longer exists (mock)");
                EnsureAbsent(dev.Items.Any(i => i.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase)), "item " + parts[2]);
                dev.Items.Add(Deser<HardwareItemState>(data));
                break;
            }
            case "subnet":
            {
                EnsureAbsent(s.Subnets.Any(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase)), "subnet " + parts[1]);
                var sn = Deser<SubnetState>(data);
                s.Subnets.Add(sn);
                if (extra["connectedNodes"] is JsonArray cn)
                    foreach (var name in cn.Select(x => x?.GetValue<string>() ?? ""))
                    {
                        var node = s.Nodes.FirstOrDefault(n => n.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                        if (node is not null && node.SubnetName is null) node.SubnetName = sn.Name;
                    }
                break;
            }
            case "node":
                EnsureAbsent(s.Nodes.Any(n => n.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase)), "node " + parts[1]);
                s.Nodes.Add(Deser<NetworkNodeState>(data));
                break;
            case "iosystem":
                EnsureAbsent(s.IoSystems.Any(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase)), "IO system " + parts[1]);
                s.IoSystems.Add(Deser<IoSystemState>(data));
                break;
            case "tech":
            {
                var plc = PlcByName(s, parts[1]);
                EnsureAbsent(plc.Technology.Any(t => t.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase)), "technology object " + parts[2]);
                plc.Technology.Add(Deser<TechState>(data));
                break;
            }
            case "block":
            {
                var plc = PlcByName(s, parts[1]);
                EnsureAbsent(plc.Blocks.Any(b => b.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase)), "block " + parts[2]);
                plc.Blocks.Add(Deser<BlockState>(data));
                break;
            }
            case "tag":
            {
                var plc = PlcByName(s, parts[1]);
                EnsureAbsent(plc.Tags.Any(t => t.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase)), "tag " + parts[2]);
                plc.Tags.Add(Deser<TagState>(data));
                break;
            }
            case "type":
            {
                var plc = PlcByName(s, parts[1]);
                EnsureAbsent(plc.Types.Any(t => t.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase)), "type " + parts[2]);
                plc.Types.Add(Deser<TypeState>(data));
                break;
            }
            case "source":
            {
                var plc = PlcByName(s, parts[1]);
                EnsureAbsent(plc.ExternalSources.Any(x => x.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase)), "source " + parts[2]);
                plc.ExternalSources.Add(Deser<SourceState>(data));
                break;
            }
            case "tagTable":
            {
                var plc = PlcByName(s, parts[1]);
                EnsureAbsent(plc.TagTables.Any(t => t.Equals(parts[2], StringComparison.OrdinalIgnoreCase)), "tag table " + parts[2]);
                plc.TagTables.Add(parts[2]);
                if (extra["tags"] is JsonArray tags)
                    foreach (var t in tags)
                    {
                        var tag = Deser<TagState>(t);
                        if (!plc.Tags.Any(x => x.Name.Equals(tag.Name, StringComparison.OrdinalIgnoreCase)))
                            plc.Tags.Add(tag);
                    }
                break;
            }
            case "screen":
            {
                var dev = s.Devices.FirstOrDefault(d => d.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                    ?? throw Conflict("cannot rollback: HMI device no longer exists (mock)");
                EnsureAbsent(dev.Screens.Any(x => x.Equals(parts[2], StringComparison.OrdinalIgnoreCase)), "screen " + parts[2]);
                dev.Screens.Add(parts[2]);
                break;
            }
            case "libMaster":
            case "libType":
            {
                var lib = s.Libraries.FirstOrDefault(l => l.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                    ?? throw Conflict("cannot rollback: library no longer exists (mock)");
                var list = parts[0] == "libMaster" ? lib.MasterCopies : lib.Types;
                EnsureAbsent(list.Any(i => i.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase)), "library item " + parts[2]);
                list.Add(Deser<LibraryItemState>(data));
                break;
            }
            case "library":
                EnsureAbsent(s.Libraries.Any(l => l.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase)), "library " + parts[1]);
                s.Libraries.Add(Deser<LibraryState>(data));
                break;
            default:
                throw Unsupported("cannot rollback target kind: " + parts[0]);
        }
        s.Dirty = true;
    }

    private static JsonObject DeleteCreatedRollback(string targetKey) =>
        new() { ["kind"] = "deleteCreated", ["targetKey"] = targetKey };
    private static JsonObject RestoreDeletedRollback(JsonObject capture) =>
        new() { ["kind"] = "restoreDeleted", ["capture"] = capture.DeepClone() };

    // ---------- plan execution ----------
    private (JsonObject Fields, JsonObject? RollbackData) ExecutePlan(SessionState s, PlanState plan)
    {
        JsonObject Fields(params (string, JsonNode?)[] kv)
        {
            var o = new JsonObject { ["mock"] = true };
            foreach (var (k, v) in kv) o[k] = v;
            return o;
        }

        if (plan.Kind == "attribute_set")
        {
            var node = ResolvePath(s, plan.TargetPath);
            var overrideKey = string.Join("\u001f", node.Path) + "|" + plan.Member;
            var hadOverride = s.AttributeOverrides.TryGetValue(overrideKey, out var prevOverride);
            var oldValue = Clone(plan.Snapshot["oldValue"]);
            s.AttributeOverrides[overrideKey] = plan.Value!.DeepClone();
            SyncAttribute(s, node, plan.Member, plan.Value);
            s.Dirty = true;
            return (Fields(
                ("targetPath", PathArr(node.Path)), ("attribute", plan.Member),
                ("before", oldValue), ("after", Clone(plan.Value))),
                new JsonObject
                {
                    ["kind"] = "attribute", ["path"] = PathArr(node.Path), ["attribute"] = plan.Member,
                    ["hadOverride"] = hadOverride,
                    ["previousOverride"] = hadOverride ? prevOverride!.DeepClone() : null,
                    ["oldValue"] = Clone(oldValue),
                    ["appliedValue"] = Clone(plan.Value)
                });
        }

        if (plan.Kind == "method_call")
        {
            var node = ResolvePath(s, plan.TargetPath);
            switch (plan.Member)
            {
                case "Save":
                {
                    var r = ProjectSave(new JsonObject { ["sessionId"] = s.Id });
                    return (Fields(("method", "Save"), ("saved", true), ("projectPath", S(r, "projectPath"))), null);
                }
                case "Compile":
                {
                    var cp = new JsonObject { ["sessionId"] = s.Id };
                    var parts = node.TargetKey?.Split('|') ?? Array.Empty<string>();
                    if (parts.Length >= 2 && parts[0] == "block") { cp["plc"] = parts[1]; cp["blockName"] = parts[2]; }
                    else if (parts.Length >= 2 && parts[0] == "plc") cp["plc"] = parts[1];
                    else if (parts.Length >= 2 && parts[0] == "device") { cp["scope"] = "hardware"; cp["plc"] = parts[1]; }
                    var r = Compile(cp);
                    return (Fields(("method", "Compile"), ("state", S(r, "state")),
                        ("success", B(r, "success")), ("errorCount", I(r, "errorCount")),
                        ("messages", Clone(r["messages"]))), null);
                }
                case "Export":
                {
                    var parts = node.TargetKey?.Split('|') ?? Array.Empty<string>();
                    if (parts.Length >= 3 && parts[0] == "block")
                    {
                        var r = ExportBlock(new JsonObject
                            { ["sessionId"] = s.Id, ["plc"] = parts[1], ["blockName"] = parts[2] });
                        return (Fields(("method", "Export"), ("name", S(r, "name")), ("xml", S(r, "xml"))), null);
                    }
                    return (Fields(("method", "Export"), ("name", node.Name),
                        ("xml", $"<!-- mock export of {node.Type} {node.Name} -->")), null);
                }
                case "Delete":
                {
                    var capture = DeleteUnderlying(s, RequireDeletable(node));
                    return (Fields(("method", "Delete"), ("deleted", node.Name),
                        ("deletedPath", PathArr(node.Path))), RestoreDeletedRollback(capture));
                }
                case "CreateTag":
                {
                    var (tn, tt, ta) = CreateTagArgs(plan);
                    var parts = node.TargetKey!.Split('|');
                    var r = CreateTags(new JsonObject
                    {
                        ["sessionId"] = s.Id, ["plc"] = parts[1], ["table"] = parts[2],
                        ["tags"] = new JsonArray(new JsonObject
                            { ["name"] = tn, ["type"] = tt, ["address"] = ta })
                    });
                    return (Fields(("method", "CreateTag"), ("created", Clone(r["created"]))),
                        DeleteCreatedRollback($"tag|{parts[1]}|{tn}"));
                }
                default:
                    throw Unsupported("method not executable: " + plan.Member);
            }
        }

        // curated
        switch (plan.Action)
        {
            case "create_device":
            case "create_drive":
            case "create_hmi":
            {
                var name = ParamStr(plan, "name", "deviceName");
                var type = ParamStr(plan, "type", "deviceType", "typeIdentifier");
                if (type.Length == 0)
                    type = plan.Action == "create_drive" || plan.Domain == "drive" ? "SINAMICS G120"
                        : plan.Action == "create_hmi" || plan.Domain == "hmi" ? "HMI Unified" : "PLC";
                var domain = type.Contains("SINAMICS", StringComparison.OrdinalIgnoreCase)
                        || type.Contains("Drive", StringComparison.OrdinalIgnoreCase) ? "drive"
                    : type.Contains("HMI", StringComparison.OrdinalIgnoreCase)
                        || type.Contains("Unified", StringComparison.OrdinalIgnoreCase)
                        || type.Contains("TP", StringComparison.OrdinalIgnoreCase) ? "hmi"
                    : type.Contains("ET200", StringComparison.OrdinalIgnoreCase) ? "hardware"
                    : "plc";
                var dev = new DeviceState { Name = name, Type = type, Domain = domain, Comment = "mock created device" };
                if (domain == "plc")
                {
                    dev.Items.Add(new HardwareItemState
                    {
                        Name = "CPU", Type = "CPU 1516-3 PN/DP", OrderNumber = "6ES7 516-3AN02-0AB0",
                        Firmware = "V3.0 (mock)",
                        Attributes = new Dictionary<string, string> { ["IpAddress"] = "192.168.0.10" }
                    });
                    s.Plcs.Add(new PlcState
                    {
                        Name = name,
                        Blocks = new List<BlockState>
                            { new() { Name = "Main", Number = "1", Language = "LAD", Kind = "OB" } },
                        TagTables = new List<string> { "Default tag table" }
                    });
                }
                else if (domain == "drive")
                {
                    dev.Items.Add(new HardwareItemState
                        { Name = "CU240E-2 PN", Type = "Control Unit", OrderNumber = "6SL3244-0BB12-1FA0", Firmware = "V4.7 (mock)" });
                }
                else if (domain == "hmi")
                {
                    dev.SoftwareName = name + "_RT";
                    dev.Screens.Add("MainScreen");
                    dev.Items.Add(new HardwareItemState
                        { Name = "Panel", Type = type, OrderNumber = "6AV2 124-0MC01-0AX0 (mock)", Firmware = "V17 (mock)" });
                }
                else
                {
                    dev.Items.Add(new HardwareItemState
                        { Name = "IM155-6 PN", Type = "Interface Module", OrderNumber = "6ES7 155-6AU01-0BN0", Firmware = "V4.2 (mock)" });
                }
                s.Devices.Add(dev);
                s.Nodes.Add(new NetworkNodeState
                {
                    Name = "Node_" + name, DeviceName = name, SubnetName = null, IpAddress = "192.168.0.50"
                });
                s.Dirty = true;
                return (Fields(("created", name), ("type", type), ("domain", domain),
                    ("path", PathArr(DevicePath(name)))), DeleteCreatedRollback("device|" + name));
            }
            case "plug_module":
            {
                var deviceName = ParamStr(plan, "device", "deviceName");
                if (deviceName.Length == 0) deviceName = ResolvePath(s, plan.TargetPath).Name;
                var dev = s.Devices.First(d => d.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase));
                var name = ParamStr(plan, "name", "moduleName");
                var type = ParamStr(plan, "type", "moduleType", "orderNumber");
                if (type.Length == 0) type = "DI 16x24VDC";
                dev.Items.Add(new HardwareItemState
                {
                    Name = name, Type = type,
                    OrderNumber = ParamStr(plan, "orderNumber") is { Length: > 0 } on ? on : "6ES7 521-1BH10-0AA0 (mock)",
                    Firmware = "V2.0 (mock)"
                });
                s.Dirty = true;
                return (Fields(("created", name), ("device", dev.Name), ("type", type),
                    ("path", PathArr(ItemPath(dev.Name, name)))),
                    DeleteCreatedRollback($"item|{dev.Name}|{name}"));
            }
            case "delete_item":
            {
                var node = ResolvePath(s, plan.TargetPath);
                var capture = DeleteUnderlying(s, RequireDeletable(node));
                return (Fields(("deleted", node.Name), ("deletedPath", PathArr(node.Path))),
                    RestoreDeletedRollback(capture));
            }
            case "create_subnet":
            {
                var name = ParamStr(plan, "name", "subnetName");
                s.Subnets.Add(new SubnetState
                {
                    Name = name,
                    IpRange = ParamStr(plan, "ipRange") is { Length: > 0 } r ? r : "192.168.1.0/24",
                    SubnetMask = "255.255.255.0", Comment = "mock created subnet"
                });
                s.Dirty = true;
                return (Fields(("created", name),
                    ("path", PathArr(new List<string> { "Project", $"Subnets[{name}]" }))),
                    DeleteCreatedRollback("subnet|" + name));
            }
            case "connect_node":
            {
                var netNode = FindNetworkNode(s, plan, ParamStr(plan, "node", "nodeName", "device", "deviceName"));
                var subnetName = ParamStr(plan, "subnet", "subnetName");
                var old = netNode.SubnetName;
                netNode.SubnetName = s.Subnets.First(x =>
                    x.Name.Equals(subnetName, StringComparison.OrdinalIgnoreCase)).Name;
                var addr = ParamStr(plan, "address", "ip");
                if (addr.Length > 0) netNode.IpAddress = addr;
                s.Dirty = true;
                return (Fields(("node", netNode.Name), ("subnet", netNode.SubnetName),
                    ("before", old is null ? null : JsonValue.Create(old))),
                    new JsonObject
                    {
                        ["kind"] = "connectNode", ["node"] = netNode.Name,
                        ["oldSubnet"] = old is null ? null : JsonValue.Create(old)
                    });
            }
            case "create_io_system":
            {
                var name = ParamStr(plan, "name", "ioSystemName");
                var controller = ParamStr(plan, "controller", "plc", "device");
                s.IoSystems.Add(new IoSystemState { Name = name, Controller = controller });
                s.Dirty = true;
                return (Fields(("created", name), ("controller", controller),
                    ("path", PathArr(new List<string> { "Project", $"IoSystems[{name}]" }))),
                    DeleteCreatedRollback("iosystem|" + name));
            }
            case "connect_io":
            {
                var deviceName = ParamStr(plan, "device", "deviceName", "name");
                var ioName = ParamStr(plan, "ioSystem", "ioSystemName", "subnet");
                var io = s.IoSystems.First(x => x.Name.Equals(ioName, StringComparison.OrdinalIgnoreCase));
                var dev = s.Devices.First(d => d.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase));
                io.Devices.Add(dev.Name);
                s.Dirty = true;
                return (Fields(("device", dev.Name), ("ioSystem", io.Name)),
                    new JsonObject { ["kind"] = "connectIo", ["device"] = dev.Name, ["ioSystem"] = io.Name });
            }
            case "create_technology_object":
            {
                var warnings = new List<string>();
                var plc = ResolvePlcForPlan(s, plan, warnings);
                var name = ParamStr(plan, "name", "objectName");
                var type = ParamStr(plan, "type", "objectType", "technologyType");
                if (type.Length == 0) type = "TO_PositioningAxis";
                plc.Technology.Add(new TechState { Name = name, Type = type, Comment = "mock created technology object" });
                s.Dirty = true;
                return (Fields(("created", name), ("type", type), ("plc", plc.Name),
                    ("path", PathArr(TechPath(plc.Name, name)))),
                    DeleteCreatedRollback($"tech|{plc.Name}|{name}"));
            }
            case "connect_technology_object_drive":
            {
                var axis = ParamStr(plan, "axis", "name");
                var deviceName = ParamStr(plan, "device", "deviceName");
                var telegram = ParamStr(plan, "telegram");
                if (telegram.Length == 0) telegram = "102";
                s.Dirty = true;
                return (Fields(("connected", axis), ("device", deviceName), ("telegram", telegram)),
                    new JsonObject { ["kind"] = "connectTechnologyObjectDrive", ["axis"] = axis, ["device"] = deviceName });
            }
            case "set_to_parameters":
            {
                var axis = ParamStr(plan, "axis", "name");
                s.Dirty = true;
                return (Fields(("axis", axis), ("appliedCount", 1), ("failedCount", 0)),
                    new JsonObject { ["kind"] = "none" });
            }
            case "set_profinet_names_irt":
            {
                s.Dirty = true;
                return (Fields(("appliedCount", 1), ("failedCount", 0)),
                    new JsonObject { ["kind"] = "none" });
            }
            case "delete_technology_object":
            {
                var name = ParamStr(plan, "name", "objectName");
                string targetKey;
                if (name.Length > 0)
                {
                    var warnings = new List<string>();
                    var plc = ResolvePlcForPlan(s, plan, warnings);
                    targetKey = $"tech|{plc.Name}|{name}";
                }
                else targetKey = ResolvePath(s, plan.TargetPath).TargetKey!;
                var capture = DeleteUnderlying(s, targetKey);
                return (Fields(("deleted", targetKey.Split('|')[^1])), RestoreDeletedRollback(capture));
            }
            case "create_screen":
            {
                var deviceName = ParamStr(plan, "device", "deviceName", "hmi");
                var dev = s.Devices.First(d => d.Domain == "hmi"
                    && (deviceName.Length == 0 || d.Name.Equals(deviceName, StringComparison.OrdinalIgnoreCase)));
                var name = ParamStr(plan, "name", "screenName");
                dev.Screens.Add(name);
                s.Dirty = true;
                return (Fields(("created", name), ("device", dev.Name),
                    ("path", PathArr(new List<string>
                        { "Project", $"Devices[{dev.Name}]", $"Software[{dev.SoftwareName}]", $"Screens[{name}]" }))),
                    DeleteCreatedRollback($"screen|{dev.Name}|{name}"));
            }
            case "instantiate_library":
            {
                var (lib, item, isType) = ResolveLibraryItem(s, plan);
                var warnings = new List<string>();
                var plc = ResolvePlcForPlan(s, plan, warnings);
                var name = ParamStr(plan, "name", "instanceName");
                if (name.Length == 0) name = item.Name + "_Instance";
                if (isType)
                {
                    plc.Types.Add(new TypeState { Name = name, Group = "Library" });
                    s.Dirty = true;
                    return (Fields(("created", name), ("source", item.Name), ("library", lib.Name),
                        ("plc", plc.Name), ("path", PathArr(TypePath(plc.Name, name)))),
                        DeleteCreatedRollback($"type|{plc.Name}|{name}"));
                }
                plc.Blocks.Add(new BlockState
                {
                    Name = name, Number = (200 + plc.Blocks.Count).ToString(),
                    Language = "SCL", Kind = "FB", Group = "Library",
                    Comment = "mock instance of " + item.Name
                });
                s.Dirty = true;
                return (Fields(("created", name), ("source", item.Name), ("library", lib.Name),
                    ("plc", plc.Name), ("path", PathArr(BlockPath(plc.Name, name)))),
                    DeleteCreatedRollback($"block|{plc.Name}|{name}"));
            }
            case "import":
            {
                var kind = ParamStr(plan, "kind", "objectKind").ToLowerInvariant();
                if (kind.Length == 0) kind = "block";
                var path = ParamStr(plan, "path", "filePath", "sourcePath");
                var name = ParamStr(plan, "name", "objectName");
                if (name.Length == 0)
                    name = Path.GetFileNameWithoutExtension(path.TrimEnd('\\', '/').Split('\\', '/')[^1]);
                var overwrite = ParamBool(plan, "overwrite");
                var warnings = new List<string>();
                string targetKey;
                JsonObject? oldCapture = null;
                if (kind is "block" or "scl" or "type" or "udt" or "tag")
                {
                    var plc = ResolvePlcForPlan(s, plan, warnings);
                    targetKey = kind is "type" or "udt" ? $"type|{plc.Name}|{name}"
                        : kind == "tag" ? $"tag|{plc.Name}|{name}"
                        : $"block|{plc.Name}|{name}";
                    if (overwrite)
                    {
                        try { oldCapture = DeleteUnderlying(s, targetKey); }
                        catch (RpcException ex) when (ex.Code == "NOT_FOUND") { oldCapture = null; }
                    }
                    if (kind is "type" or "udt")
                        plc.Types.Add(new TypeState { Name = name, Group = "Imported" });
                    else if (kind == "tag")
                    {
                        if (!plc.TagTables.Contains("AI_Tags")) plc.TagTables.Add("AI_Tags");
                        plc.Tags.Add(new TagState
                            { Name = name, Type = "Bool", Address = "%M100.0", Table = "AI_Tags" });
                    }
                    else
                        plc.Blocks.Add(new BlockState
                        {
                            Name = name, Number = (300 + plc.Blocks.Count).ToString(),
                            Language = kind == "scl" ? "SCL" : "LAD", Kind = "FB", Group = "Imported",
                            Comment = "mock import from " + path
                        });
                }
                else if (kind == "device")
                {
                    targetKey = "device|" + name;
                    if (overwrite)
                    {
                        try { oldCapture = DeleteUnderlying(s, targetKey); }
                        catch (RpcException ex) when (ex.Code == "NOT_FOUND") { oldCapture = null; }
                    }
                    s.Devices.Add(new DeviceState
                        { Name = name, Type = "ImportedDevice", Domain = "hardware", Comment = "mock import" });
                }
                else
                {
                    targetKey = "libMaster|ProjectLibrary|" + name;
                    if (overwrite)
                    {
                        try { oldCapture = DeleteUnderlying(s, targetKey); }
                        catch (RpcException ex) when (ex.Code == "NOT_FOUND") { oldCapture = null; }
                    }
                    s.Libraries.First(l => l.Kind == "project").MasterCopies.Add(new LibraryItemState
                        { Name = name, Type = "MasterCopy", Version = "0.0.1 (mock)" });
                }
                s.Dirty = true;
                var rollback = oldCapture is not null
                    ? new JsonObject
                    {
                        ["kind"] = "replaceCreated", ["targetKey"] = targetKey,
                        ["capture"] = oldCapture.DeepClone()
                    }
                    : DeleteCreatedRollback(targetKey);
                return (Fields(("imported", name), ("kind", kind), ("path", path),
                    ("overwrite", overwrite)), rollback);
            }
            case "export":
            {
                var dest = ParamStr(plan, "path", "filePath", "destinationPath", "outputPath");
                var node = plan.TargetPathSupplied
                    ? ResolvePath(s, plan.TargetPath)
                    : ResolvePath(s, plan.TargetPath);
                return (Fields(("exported", node.Name), ("type", node.Type),
                    ("destination", dest.Length > 0 ? dest : "mock://exports/" + node.Name + ".xml"),
                    ("content", $"<!-- mock export: {node.Type} {node.Name}; no real file written -->")), null);
            }
            default:
                throw Unsupported("action not executable: " + plan.Action);
        }
    }

    private void SyncAttribute(SessionState s, Node node, string attribute, JsonNode value)
    {
        var str = value is JsonValue v && v.TryGetValue<string>(out var sv) ? sv : value.ToJsonString();
        var parts = node.TargetKey?.Split('|') ?? Array.Empty<string>();
        try
        {
            switch (parts.ElementAtOrDefault(0))
            {
                case "project":
                    if (attribute == "Comment") s.Comment = str;
                    if (attribute == "Author") s.Author = str;
                    break;
                case "device":
                {
                    var d = s.Devices.FirstOrDefault(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
                    if (d is not null && attribute == "Comment") d.Comment = str;
                    break;
                }
                case "item":
                {
                    var it = s.Devices.FirstOrDefault(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                        ?.Items.FirstOrDefault(x => x.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                    if (it is not null) it.Attributes[attribute] = str;
                    break;
                }
                case "block":
                {
                    var b = s.Plcs.FirstOrDefault(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                        ?.Blocks.FirstOrDefault(x => x.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                    if (b is not null && attribute == "Comment") b.Comment = str;
                    break;
                }
                case "tag":
                {
                    var t = s.Plcs.FirstOrDefault(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                        ?.Tags.FirstOrDefault(x => x.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                    if (t is not null && attribute == "Comment") t.Comment = str;
                    if (t is not null && attribute == "Address") t.Address = str;
                    break;
                }
                case "tech":
                {
                    var t = s.Plcs.FirstOrDefault(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase))
                        ?.Technology.FirstOrDefault(x => x.Name.Equals(parts[2], StringComparison.OrdinalIgnoreCase));
                    if (t is not null && attribute == "Comment") t.Comment = str;
                    break;
                }
                case "subnet":
                {
                    var sn = s.Subnets.FirstOrDefault(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
                    if (sn is not null && attribute == "Comment") sn.Comment = str;
                    if (sn is not null && attribute == "IpRange") sn.IpRange = str;
                    break;
                }
                case "node":
                {
                    var n = s.Nodes.FirstOrDefault(x => x.Name.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
                    if (n is not null && attribute == "IpAddress") n.IpAddress = str;
                    break;
                }
            }
        }
        catch { /* 同步失败不影响 override 主路径（mock） */ }
    }

    // ---------- operation handlers ----------
    private JsonObject OperationPlan(JsonObject p)
    {
        var s = GetSession(p);
        var kind = S(p, "kind").ToLowerInvariant();
        var action = S(p, "action").ToLowerInvariant();
        var domain = S(p, "domain").ToLowerInvariant();
        var member = S(p, "member");
        if (member.Length == 0) member = S(p, "attribute");
        if (action.Length > 0) CheckDangerousName(action, "action");
        if (member.Length > 0) CheckDangerousName(member, "member");
        if (domain == "safety")
            throw SafetyDenied("safety domain writes are hard-denied (R4)");
        if (domain.Length > 0 && !KnownDomains.Contains(domain))
            throw Unsupported("unknown domain: " + domain,
                new JsonObject { ["supportedDomains"] = StrArr(KnownDomains.OrderBy(x => x)) });
        if (kind.Length == 0)
            kind = action.Length > 0 ? "curated" : Has(p, "value") ? "attribute_set" : "method_call";
        if (kind is not ("attribute_set" or "method_call" or "curated"))
            throw Validation("kind must be attribute_set|method_call|curated, got: " + kind);

        var paramsObj = p["params"] as JsonObject ?? new JsonObject();
        paramsObj = (JsonObject)paramsObj.DeepClone();
        // 容忍把 curated 参数平铺在顶层。
        foreach (var key in new[]
                 {
                     "name", "type", "plc", "device", "subnet", "ioSystem", "path", "kind",
                     "overwrite", "controller", "source", "objectName", "deviceName", "moduleName",
                     "subnetName", "node", "screenName", "instanceName", "filePath", "destinationPath",
                     "content", "xml", "scl", "address", "dataType", "orderNumber", "ipRange"
                 })
            if (!Has(paramsObj, key) && Has(p, key) && key != "kind")
                paramsObj[key] = Clone(p[key]);
        if (Has(p, "params") && p["params"]!.ToJsonString().Length > 0)
            CheckMaxInput(p["params"]!.ToJsonString(), "params");

        var targetSupplied = Has(p, "targetPath") || Has(p, "path") && kind != "curated";
        var targetPath = Has(p, "targetPath") ? ParsePath(p, "targetPath", required: true)
            : Has(p, "path") && kind != "curated" ? ParsePath(p, "path", required: true)
            : DefaultTargetPath(action, domain);

        var plan = new PlanState
        {
            Id = NewId128(),
            SessionId = s.Id,
            Kind = kind,
            Domain = domain,
            Action = action,
            Member = member,
            TargetPath = targetPath,
            TargetPathSupplied = targetSupplied,
            Value = Clone(p["value"] ?? paramsObj["value"]),
            Arguments = p["arguments"] as JsonArray ?? new JsonArray(),
            Params = paramsObj,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(_policy.PlanTtlSec),
            Status = "planned",
            PolicyFingerprint = _policy.Fingerprint(),
            Salt = NewId128()
        };
        plan.Arguments = (JsonArray)plan.Arguments.DeepClone();

        var warnings = new List<string>();
        if (_policy.ReadOnly)
            warnings.Add("read-only policy: plan preview only; operation_apply will be denied (mock)");
        // 计划只校验与快照，不修改工程；Safety/在线/下载/强制在此即拒绝。
        var (preview, snapshot, rollbackSupported, risk, fingerprint) = ValidatePlan(s, plan, warnings);
        plan.Preview = preview;
        plan.Snapshot = snapshot;
        plan.RollbackSupported = rollbackSupported;
        plan.Risk = risk;
        plan.RequiresConfirmation = risk is "R2" or "R3" or "R4";
        plan.Fingerprint = fingerprint;
        plan.Warnings = warnings;
        plan.PlanHash = Sha256Hex(plan.Salt + "|" + plan.Id + "|" + fingerprint + "|"
            + plan.PolicyFingerprint + "|" + Iso(plan.ExpiresAt));
        _plans[plan.Id] = plan;

        var o = Base(s, risk, warnings);
        o["planId"] = plan.Id;
        o["planHash"] = plan.PlanHash;
        o["status"] = plan.Status;
        o["kind"] = plan.Kind;
        o["domain"] = plan.Domain;
        o["action"] = plan.Action;
        o["member"] = plan.Member;
        o["targetPath"] = PathArr(plan.TargetPath);
        o["requiresConfirmation"] = plan.RequiresConfirmation;
        o["createdAt"] = Iso(plan.CreatedAt);
        o["expiresAt"] = Iso(plan.ExpiresAt);
        o["preview"] = preview.DeepClone();
        o["snapshot"] = snapshot.DeepClone();
        o["rollbackSupported"] = rollbackSupported;
        o["note"] = "mock plan: 未修改工程；apply 需 planId+planHash，R2+ 还需 confirm=true";
        return o;
    }

    private static List<string> DefaultTargetPath(string action, string domain) => action switch
    {
        "create_device" or "create_drive" or "create_hmi" or "plug_module" =>
            new List<string> { "Project", "Devices" },
        "create_subnet" or "connect_node" => new List<string> { "Project", "Subnets" },
        "create_io_system" or "connect_io" => new List<string> { "Project", "IoSystems" },
        "instantiate_library" => new List<string> { "Project", "ProjectLibrary" },
        _ => new List<string> { "Project" }
    };

    private PlanState GetPlan(JsonObject p, out SessionState session)
    {
        var planId = S(p, "planId");
        if (planId.Length == 0) throw Validation("planId is required");
        if (!_plans.TryGetValue(planId, out var plan))
            throw NotFound("plan not found: " + planId, new JsonObject { ["planId"] = planId });
        var sid = S(p, "sessionId");
        if (sid.Length > 0 && !sid.Equals(plan.SessionId, StringComparison.OrdinalIgnoreCase))
            throw Validation("sessionId does not match plan's session",
                new JsonObject { ["planId"] = planId });
        CleanupExpired();
        if (!_sessions.TryGetValue(plan.SessionId, out var s))
            throw NotFound("plan session is closed or expired (mock)",
                new JsonObject { ["planId"] = planId, ["sessionId"] = plan.SessionId });
        s.LastAccessAt = DateTimeOffset.UtcNow;
        session = s;
        return plan;
    }

    private JsonObject PlanSummary(SessionState s, PlanState plan, List<string>? warnings = null)
    {
        var o = Base(s, plan.Risk, warnings ?? plan.Warnings);
        o["planId"] = plan.Id;
        o["planHash"] = plan.PlanHash;
        o["status"] = plan.Status;
        o["kind"] = plan.Kind;
        o["domain"] = plan.Domain;
        o["action"] = plan.Action;
        o["member"] = plan.Member;
        o["targetPath"] = PathArr(plan.TargetPath);
        o["requiresConfirmation"] = plan.RequiresConfirmation;
        o["createdAt"] = Iso(plan.CreatedAt);
        o["expiresAt"] = Iso(plan.ExpiresAt);
        o["appliedAt"] = plan.AppliedAt is null ? null : JsonValue.Create(Iso(plan.AppliedAt.Value));
        o["rolledBackAt"] = plan.RolledBackAt is null ? null : JsonValue.Create(Iso(plan.RolledBackAt.Value));
        o["preview"] = plan.Preview.DeepClone();
        o["snapshot"] = plan.Snapshot.DeepClone();
        o["rollbackSupported"] = plan.RollbackSupported;
        if (plan.Result is not null) o["result"] = plan.Result.DeepClone();
        return o;
    }

    private JsonObject OperationApply(JsonObject p)
    {
        var plan = GetPlan(p, out var s);
        var planHash = S(p, "planHash");
        if (planHash.Length == 0) throw Validation("planHash is required for operation_apply");
        if (plan.Status == "planned" && DateTimeOffset.UtcNow > plan.ExpiresAt)
            plan.Status = "expired";
        if (plan.Status != "planned")
            throw Conflict($"plan is not applicable (status={plan.Status})",
                new JsonObject { ["planId"] = plan.Id, ["status"] = plan.Status, ["reason"] = "plan_not_planned" });
        if (!planHash.Equals(plan.PlanHash, StringComparison.OrdinalIgnoreCase))
            throw Conflict("planHash mismatch; refusing to apply",
                new JsonObject { ["planId"] = plan.Id, ["reason"] = "plan_hash_mismatch" });
        if (plan.RequiresConfirmation && !B(p, "confirm"))
            throw PolicyDenied($"risk {plan.Risk} operation requires confirm=true",
                new JsonObject { ["planId"] = plan.Id, ["risk"] = plan.Risk, ["reason"] = "confirmation_required" });
        if (plan.PolicyFingerprint != _policy.Fingerprint())
            throw PolicyDenied("policy changed since plan creation; refusing to apply",
                new JsonObject { ["planId"] = plan.Id, ["reason"] = "policy_changed" });

        // 目标状态复核：重新校验并比对指纹，状态已变化则拒绝（不执行）。
        var warnings = new List<string>(plan.Warnings);
        var (_, _, _, _, fingerprint) = ValidatePlan(s, plan, warnings);
        if (fingerprint != plan.Fingerprint)
            throw Conflict("target state changed since plan creation; re-plan before applying",
                new JsonObject { ["planId"] = plan.Id, ["reason"] = "target_state_changed" });

        var (fields, rollbackData) = ExecutePlan(s, plan);
        plan.Status = "applied";
        plan.AppliedAt = DateTimeOffset.UtcNow;
        plan.RollbackData = rollbackData;
        plan.Result = fields;
        var o = PlanSummary(s, plan, warnings);
        foreach (var kv in fields) o[kv.Key] = kv.Value?.DeepClone();
        o["applied"] = true;
        o["note"] = "mock apply: 仅修改假对象图";
        return o;
    }

    private JsonObject OperationStatus(JsonObject p)
    {
        var plan = GetPlan(p, out var s);
        if (plan.Status == "planned" && DateTimeOffset.UtcNow > plan.ExpiresAt)
            plan.Status = "expired";
        return PlanSummary(s, plan);
    }

    private JsonObject OperationRollback(JsonObject p)
    {
        var plan = GetPlan(p, out var s);
        if (plan.Status != "applied")
            throw Conflict($"only an applied plan can be rolled back (status={plan.Status})",
                new JsonObject { ["planId"] = plan.Id, ["status"] = plan.Status });
        if (!plan.RollbackSupported || plan.RollbackData is null)
            throw Unsupported("rollback not supported for this operation (snapshot insufficient, mock)",
                new JsonObject
                {
                    ["planId"] = plan.Id,
                    ["manualRecovery"] = "请在 TIA Portal 中人工核查并恢复该操作的影响（mock 无足够快照自动回滚）。"
                });
        var warnings = new List<string>();
        var rb = plan.RollbackData;
        switch (S(rb, "kind"))
        {
            case "attribute":
            {
                var path = ParsePath(new JsonObject { ["path"] = Clone(rb["path"]) }, "path", required: true);
                var node = ResolvePath(s, path);
                var attr = S(rb, "attribute");
                var current = node.Attributes.Select(kv => kv.Key)
                    .FirstOrDefault(k => k.Equals(attr, StringComparison.OrdinalIgnoreCase)) is { } ck
                    ? node.Attributes[ck]?.ToJsonString() : null;
                if (current != rb["appliedValue"]?.ToJsonString())
                    throw Conflict("attribute changed since apply; refusing rollback (mock)",
                        new JsonObject { ["planId"] = plan.Id, ["attribute"] = attr });
                var overrideKey = string.Join("\u001f", node.Path) + "|" + attr;
                if (B(rb, "hadOverride"))
                    s.AttributeOverrides[overrideKey] = rb["previousOverride"]!.DeepClone();
                else
                    s.AttributeOverrides.Remove(overrideKey);
                // 同步回原值：apply 时 SyncAttribute 改过底层字段，回滚须按快照原值恢复。
                var restoreValue = B(rb, "hadOverride") ? rb["previousOverride"] : rb["oldValue"];
                if (restoreValue is not null)
                    SyncAttribute(s, node, attr, restoreValue);
                break;
            }
            case "deleteCreated":
            {
                var targetKey = S(rb, "targetKey");
                try { DeleteUnderlying(s, targetKey); }
                catch (RpcException ex) when (ex.Code == "NOT_FOUND")
                {
                    warnings.Add("created object already absent; rollback treated as done (mock)");
                }
                break;
            }
            case "restoreDeleted":
                RestoreDeleted(s, (JsonObject)rb["capture"]!.DeepClone());
                break;
            case "replaceCreated":
            {
                try { DeleteUnderlying(s, S(rb, "targetKey")); }
                catch (RpcException ex) when (ex.Code == "NOT_FOUND") { /* already gone */ }
                RestoreDeleted(s, (JsonObject)rb["capture"]!.DeepClone());
                break;
            }
            case "connectNode":
            {
                var node = s.Nodes.FirstOrDefault(n =>
                    n.Name.Equals(S(rb, "node"), StringComparison.OrdinalIgnoreCase))
                    ?? throw Conflict("network node no longer exists; cannot rollback (mock)");
                node.SubnetName = rb["oldSubnet"]?.GetValue<string>();
                break;
            }
            case "connectIo":
            {
                var io = s.IoSystems.FirstOrDefault(x =>
                    x.Name.Equals(S(rb, "ioSystem"), StringComparison.OrdinalIgnoreCase));
                io?.Devices.RemoveAll(d => d.Equals(S(rb, "device"), StringComparison.OrdinalIgnoreCase));
                break;
            }
            default:
                throw Unsupported("rollback kind not supported: " + S(rb, "kind"),
                    new JsonObject { ["manualRecovery"] = "请人工核查恢复（mock）。" });
        }
        plan.Status = "rolledBack";
        plan.RolledBackAt = DateTimeOffset.UtcNow;
        s.Dirty = true;
        var o = PlanSummary(s, plan, warnings);
        o["rolledBack"] = true;
        o["note"] = "mock rollback: 已按快照恢复假对象图";
        return o;
    }

    // ---------- seed fake object graph ----------
    private static PlcState SeedPlc(string name, bool full)
    {
        var plc = new PlcState
        {
            Name = name,
            TagTables = new List<string> { "Default tag table" },
            Blocks = new List<BlockState>
            {
                new() { Name = "Main", Number = "1", Language = "LAD", Kind = "OB", Comment = "mock main OB" }
            },
            Tags = new List<TagState>
            {
                new() { Name = "Start", Type = "Bool", Address = "%I0.0", Table = "Default tag table" },
                new() { Name = "Stop", Type = "Bool", Address = "%I0.1", Table = "Default tag table" },
                new() { Name = "Run", Type = "Bool", Address = "%Q0.0", Table = "Default tag table" }
            },
            Types = new List<TypeState>
            {
                new() { Name = "UDT_Motor", Namespace = "", Group = "" },
                new() { Name = "UDT_Alarm", Namespace = "", Group = "" }
            },
            ExternalSources = new List<SourceState>
            {
                new() { Name = "Seed_External_Source", Declared = new List<string> { "FB_Motor" } }
            },
            Technology = new List<TechState>
            {
                new() { Name = "Axis_X", Type = "TO_PositioningAxis", Comment = "mock positioning axis" },
                new() { Name = "PID_Temp", Type = "PID_Compact", Comment = "mock PID controller" },
                new() { Name = "Cam_1", Type = "OutputCam", Comment = "mock output cam" },
                new() { Name = "Measuring_1", Type = "MeasuringInput", Comment = "mock measuring input" }
            }
        };
        if (full)
        {
            plc.Blocks.Add(new BlockState
                { Name = "FB_Motor", Number = "10", Language = "SCL", Kind = "FB", Comment = "mock motor FB" });
            plc.Blocks.Add(new BlockState
                { Name = "DB_Parameters", Number = "20", Language = "DB", Kind = "DB", Comment = "mock parameter DB" });
            // Safety/F 块：只读可见，任何写/覆盖/删除硬拒绝 (R4)。
            plc.Blocks.Add(new BlockState
            {
                Name = "F_EStop", Number = "100", Language = "F-SCL", Kind = "FB",
                Safety = true, Comment = "mock safety emergency-stop block (read-only)"
            });
            plc.Technology.Add(new TechState
            {
                Name = "SafetyAxis_STO", Type = "SafetyTechnologyObject", Safety = true,
                Comment = "mock safety technology object (read-only)"
            });
        }
        else
        {
            plc.Blocks.Add(new BlockState
                { Name = "FB_Valve", Number = "11", Language = "SCL", Kind = "FB", Comment = "mock valve FB" });
        }
        return plc;
    }

    private static void SeedProject(SessionState s, bool multiPlc)
    {
        s.Comment = "mock project";
        s.Author = "MockWorker";
        s.Plcs.Add(SeedPlc("PLC_1", full: true));
        if (multiPlc) s.Plcs.Add(SeedPlc("PLC_2", full: false));

        DeviceState PlcDevice(string name, string ip) => new()
        {
            Name = name, Type = "PLC", Domain = "plc", Comment = "mock PLC device",
            Items = new List<HardwareItemState>
            {
                new()
                {
                    Name = "CPU", Type = "CPU 1516F-3 PN/DP", OrderNumber = "6ES7 516-3FN02-0AB0",
                    Firmware = "V3.0 (mock)",
                    Attributes = new Dictionary<string, string>
                    {
                        ["IpAddress"] = ip, ["SubnetMask"] = "255.255.255.0",
                        ["Gateway"] = "192.168.0.1", ["SafetyIntegrated"] = "true"
                    }
                },
                new() { Name = "DI_Module", Type = "DI 16x24VDC", OrderNumber = "6ES7 521-1BH10-0AA0", Firmware = "V2.0 (mock)" },
                new() { Name = "DO_Module", Type = "DQ 16x24VDC/0.5A", OrderNumber = "6ES7 522-1BH10-0AA0", Firmware = "V2.0 (mock)" },
                new() { Name = "AI_Module", Type = "AI 8xU/I", OrderNumber = "6ES7 531-7KF00-0AB0", Firmware = "V2.0 (mock)" }
            }
        };
        s.Devices.Add(PlcDevice("PLC_1", "192.168.0.1"));
        if (multiPlc) s.Devices.Add(PlcDevice("PLC_2", "192.168.0.2"));
        s.Devices.Add(new DeviceState
        {
            Name = "ET200SP_1", Type = "ET 200SP", Domain = "hardware", Comment = "mock distributed IO",
            Items = new List<HardwareItemState>
            {
                new() { Name = "IM155-6 PN", Type = "Interface Module", OrderNumber = "6ES7 155-6AU01-0BN0", Firmware = "V4.2 (mock)" },
                new() { Name = "ET_DI", Type = "DI 8x24VDC", OrderNumber = "6ES7 131-6BF01-0BA0", Firmware = "V1.0 (mock)" }
            }
        });
        s.Devices.Add(new DeviceState
        {
            Name = "Drive_1", Type = "SINAMICS G120", Domain = "drive", Comment = "mock drive",
            Items = new List<HardwareItemState>
            {
                new() { Name = "CU240E-2 PN", Type = "Control Unit", OrderNumber = "6SL3244-0BB12-1FA0", Firmware = "V4.7 (mock)" },
                new() { Name = "Motor_1", Type = "Motor", OrderNumber = "1LE1001 (mock)", Firmware = "" },
                // Safety 驱动节点：只读，写硬拒绝。
                new()
                {
                    Name = "Safety_STO", Type = "SafetyFunction STO", OrderNumber = "",
                    Firmware = "", Safety = true
                }
            }
        });
        s.Devices.Add(new DeviceState
        {
            Name = "HMI_Classic", Type = "TP1200 Comfort", Domain = "hmi",
            Comment = "mock classic HMI", SoftwareName = "HMI_Classic_RT",
            Screens = new List<string> { "MainScreen", "AlarmScreen" },
            Items = new List<HardwareItemState>
            {
                new() { Name = "Panel", Type = "TP1200 Comfort", OrderNumber = "6AV2 124-0MC01-0AX0", Firmware = "V17 (mock)" }
            }
        });
        s.Devices.Add(new DeviceState
        {
            Name = "HMI_Unified", Type = "MTP1200 Unified Comfort", Domain = "hmi",
            Comment = "mock Unified HMI", SoftwareName = "HMI_Unified_RT",
            Screens = new List<string> { "UnifiedHome", "UnifiedAlarms" },
            Items = new List<HardwareItemState>
            {
                new() { Name = "Panel", Type = "MTP1200 Unified", OrderNumber = "6AV2 128-3MB06-0AX1", Firmware = "V18 (mock)" }
            }
        });

        s.Subnets.Add(new SubnetState
        {
            Name = "PN_IE_1", IpRange = "192.168.0.0/24", SubnetMask = "255.255.255.0",
            Comment = "mock PROFINET subnet"
        });
        s.Nodes.Add(new NetworkNodeState { Name = "Node_PLC_1", DeviceName = "PLC_1", SubnetName = "PN_IE_1", IpAddress = "192.168.0.1" });
        if (multiPlc)
            s.Nodes.Add(new NetworkNodeState { Name = "Node_PLC_2", DeviceName = "PLC_2", SubnetName = "PN_IE_1", IpAddress = "192.168.0.2" });
        s.Nodes.Add(new NetworkNodeState { Name = "Node_ET200SP_1", DeviceName = "ET200SP_1", SubnetName = "PN_IE_1", IpAddress = "192.168.0.10" });
        s.Nodes.Add(new NetworkNodeState { Name = "Node_Drive_1", DeviceName = "Drive_1", SubnetName = "PN_IE_1", IpAddress = "192.168.0.20" });
        s.Nodes.Add(new NetworkNodeState { Name = "Node_HMI_Classic", DeviceName = "HMI_Classic", SubnetName = "PN_IE_1", IpAddress = "192.168.0.30" });
        s.Nodes.Add(new NetworkNodeState { Name = "Node_HMI_Unified", DeviceName = "HMI_Unified", SubnetName = "PN_IE_1", IpAddress = "192.168.0.31" });
        // Safety 网络节点（只读）。
        s.Nodes.Add(new NetworkNodeState
        {
            Name = "Node_Safety", DeviceName = "Drive_1", SubnetName = "PN_IE_1",
            IpAddress = "192.168.0.21", Safety = true
        });
        s.IoSystems.Add(new IoSystemState
        {
            Name = "IO_System_1", Controller = "PLC_1",
            Devices = new List<string> { "ET200SP_1", "Drive_1" }
        });

        s.Libraries.Add(new LibraryState
        {
            Name = "ProjectLibrary", Kind = "project",
            MasterCopies = new List<LibraryItemState>
            {
                new() { Name = "MC_MotorFB", Type = "MasterCopy", Version = "1.0.0 (mock)" },
                new() { Name = "MC_ValveFB", Type = "MasterCopy", Version = "1.0.0 (mock)" }
            },
            Types = new List<LibraryItemState>
            {
                new() { Name = "LibType_Motor", Type = "LibraryType", Version = "1.0.0 (mock)" }
            }
        });
        s.Libraries.Add(new LibraryState
        {
            Name = "GlobalLib_Standard", Kind = "global",
            MasterCopies = new List<LibraryItemState>
            {
                new() { Name = "MC_GlobalPump", Type = "MasterCopy", Version = "2.1.0 (mock)" },
                new() { Name = "F_SafetyMasterCopy", Type = "MasterCopy", Version = "1.0.0 (mock)", Safety = true }
            },
            Types = new List<LibraryItemState>
            {
                new() { Name = "LibType_Pump", Type = "LibraryType", Version = "2.1.0 (mock)" }
            }
        });
    }
}

// ---------------------------------------------------------------- state types
// 全部为可 JSON 序列化的数据类（计划快照/回滚靠序列化捕获，mock 内存状态）。

sealed class SessionState
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ProjectPath { get; set; } = "";
    public string? SourcePath { get; set; }
    public string SandboxPath { get; set; } = "";
    public string Status { get; set; } = "active";
    public string Comment { get; set; } = "";
    public string Author { get; set; } = "";
    public bool Dirty { get; set; }
    public long CopiedBytes { get; set; }
    public double TtlMinutes { get; set; } = 240;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastAccessAt { get; set; }
    public DateTimeOffset? LastSavedAt { get; set; }
    public DateTimeOffset ExpiresAt => LastAccessAt.AddMinutes(TtlMinutes);
    public List<PlcState> Plcs { get; set; } = new();
    public List<DeviceState> Devices { get; set; } = new();
    public List<SubnetState> Subnets { get; set; } = new();
    public List<NetworkNodeState> Nodes { get; set; } = new();
    public List<IoSystemState> IoSystems { get; set; } = new();
    public List<LibraryState> Libraries { get; set; } = new();
    public List<string> Backups { get; set; } = new();
    public Dictionary<string, JsonNode> AttributeOverrides { get; set; } = new();
}

sealed class PlcState
{
    public string Name { get; set; } = "";
    public List<BlockState> Blocks { get; set; } = new();
    public List<TagState> Tags { get; set; } = new();
    public List<string> TagTables { get; set; } = new();
    public List<TypeState> Types { get; set; } = new();
    public List<SourceState> ExternalSources { get; set; } = new();
    public List<TechState> Technology { get; set; } = new();
}

sealed class BlockState
{
    public string Name { get; set; } = "";
    public string Number { get; set; } = "";
    public string Language { get; set; } = "SCL";
    public string Kind { get; set; } = "FB";
    public string Group { get; set; } = "";
    public string Comment { get; set; } = "";
    public bool Safety { get; set; }
    public bool HasSyntaxError { get; set; }
    public bool HasWarning { get; set; }
}

sealed class TagState
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Address { get; set; } = "";
    public string Table { get; set; } = "";
    public string Comment { get; set; } = "";
}

sealed class TypeState
{
    public string Name { get; set; } = "";
    public string Namespace { get; set; } = "";
    public string Group { get; set; } = "";
    public bool Safety { get; set; }
}

sealed class SourceState
{
    public string Name { get; set; } = "";
    public List<string> Declared { get; set; } = new();
}

sealed class TechState
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Comment { get; set; } = "";
    public bool Safety { get; set; }
}

sealed class DeviceState
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Domain { get; set; } = "hardware";
    public string Comment { get; set; } = "";
    public string SoftwareName { get; set; } = "";
    public List<HardwareItemState> Items { get; set; } = new();
    public List<string> Screens { get; set; } = new();
}

sealed class HardwareItemState
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string OrderNumber { get; set; } = "";
    public string Firmware { get; set; } = "";
    public bool Safety { get; set; }
    public Dictionary<string, string> Attributes { get; set; } = new();
}

sealed class SubnetState
{
    public string Name { get; set; } = "";
    public string IpRange { get; set; } = "";
    public string SubnetMask { get; set; } = "";
    public string Comment { get; set; } = "";
}

sealed class NetworkNodeState
{
    public string Name { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string? SubnetName { get; set; }
    public string IpAddress { get; set; } = "";
    public bool Safety { get; set; }
}

sealed class IoSystemState
{
    public string Name { get; set; } = "";
    public string Controller { get; set; } = "";
    public List<string> Devices { get; set; } = new();
}

sealed class LibraryState
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "project";
    public List<LibraryItemState> MasterCopies { get; set; } = new();
    public List<LibraryItemState> Types { get; set; } = new();
}

sealed class LibraryItemState
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Version { get; set; } = "";
    public bool Safety { get; set; }
}

sealed class Node
{
    public string Name = "";
    public string Segment = "";
    public string Type = "";
    public string Domain = "";
    public string Kind = "object";
    public string Risk = "R0";
    public bool Safety;
    public string? TargetKey;
    public JsonObject Attributes = new();
    public HashSet<string> WritableAttrs = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Methods = new();
    public List<Node> Children = new();
    public Node? Parent;
    public List<string> Path = new();
}

sealed class PlanState
{
    public string Id = "";
    public string SessionId = "";
    public string Kind = "";
    public string Domain = "";
    public string Action = "";
    public string Member = "";
    public List<string> TargetPath = new();
    public bool TargetPathSupplied;
    public JsonNode? Value;
    public JsonArray Arguments = new();
    public JsonObject Params = new();
    public string Risk = "R1";
    public bool RequiresConfirmation;
    public DateTimeOffset CreatedAt;
    public DateTimeOffset ExpiresAt;
    public DateTimeOffset? AppliedAt;
    public DateTimeOffset? RolledBackAt;
    public string Status = "planned";
    public string PlanHash = "";
    public string Salt = "";
    public string Fingerprint = "";
    public string PolicyFingerprint = "";
    public JsonObject Preview = new();
    public JsonObject Snapshot = new();
    public bool RollbackSupported;
    public List<string> Warnings = new();
    public JsonObject? Result;
    public JsonObject? RollbackData;
}
