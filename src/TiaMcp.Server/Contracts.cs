using System.Text.Json.Nodes;

namespace TiaMcp.Server;

/// <summary>
/// v0.2 共享契约常量（见 docs/内部协议-v0.2.md）。
/// 本轮范围：V20 真实 Worker；V21/V21.1 仅版本探测与双宿主架构预留，
/// 不宣称真实支持。Safety 写入与安全下载硬拒绝；在线/下载/强制真实执行不开放；
/// Runtime API（在线监控等）是独立面，不在本 Server 内。
/// </summary>
public static class TiaContract
{
    public const string ProductVersion = "0.2.0-dev";
    public const int ProtocolVersion = 2;
    public const string ServerName = "tia-openness-mcp";

    public static readonly string[] Domains =
    {
        "plc", "hardware", "network", "technology", "drive", "hmi", "library", "import_export"
    };

    public static readonly string[] ToolNames =
    {
        // v0.1 兼容 13 个
        "tia_env_check", "tia_project_create", "tia_project_open", "tia_project_info",
        "tia_list_blocks", "tia_list_tags", "tia_list_types", "tia_create_tags",
        "tia_export_block", "tia_generate_from_scl", "tia_compile",
        "tia_project_save", "tia_project_close",
        // v0.2 新增 16 个
        "tia_capabilities", "tia_session_list", "tia_project_context",
        "tia_list_hardware", "tia_hardware_catalog_find", "tia_list_networks", "tia_list_technology_objects",
        "tia_list_drives", "tia_list_hmi", "tia_list_libraries",
        "tia_object_browse", "tia_object_get", "tia_attribute_get",
        "tia_operation_plan", "tia_operation_apply", "tia_operation_status",
        "tia_operation_rollback", "tia_probe_to_network"
    };

    public static readonly string[] PromptNames =
    {
        "tia_planning", "tia_block_programming", "tia_project_modification",
        "tia_hardware_design", "tia_technology_objects", "tia_hmi",
        "tia_simulation_test", "tia_download_checklist", "tia_safety_boundary"
    };

    public static readonly string[] ResourceUris =
    {
        "tia://capabilities", "tia://policy", "tia://rules/scl", "tia://safety-boundary",
        "tia://sessions", "tia://sessions/{sessionId}/summary", "tia://sessions/{sessionId}/symbols"
    };

    /// <summary>风险等级数值：R0 只读，R1 沙箱可逆写，R2 结构性/删除，R3 在线/下载/强制，R4 Safety。</summary>
    public static int RiskLevel(string? risk) =>
        risk is { Length: 2 } && risk[0] == 'R' && char.IsDigit(risk[1]) ? risk[1] - '0' : 0;

    public static string NewOperationId() => "op_" + Guid.NewGuid().ToString("N");
}

/// <summary>结构化错误：与内部协议 error.data 形状一致。</summary>
public sealed class TiaErrorException : Exception
{
    public string Code { get; }
    public bool Retryable { get; }
    public bool OutcomeUnknown { get; }
    public JsonObject Details { get; }
    /// <summary>失败时仍可返回的部分结果（例如 capabilities 文档），可为 null。</summary>
    public JsonNode? PartialResult { get; set; }

    public TiaErrorException(string code, string message, bool retryable = false,
        bool outcomeUnknown = false, JsonObject? details = null) : base(message)
    {
        Code = code;
        Retryable = retryable;
        OutcomeUnknown = outcomeUnknown;
        Details = details ?? new JsonObject();
    }

    public JsonObject ToJson() => new()
    {
        ["code"] = Code,
        ["message"] = Message,
        ["retryable"] = Retryable,
        ["outcomeUnknown"] = OutcomeUnknown,
        ["details"] = Details.DeepClone()
    };

    public static TiaErrorException Validation(string message, JsonObject? details = null) =>
        new("VALIDATION_ERROR", message, details: details);

    public static TiaErrorException PolicyDenied(string message, JsonObject? details = null) =>
        new("POLICY_DENIED", message, details: details);

    public static TiaErrorException SafetyDenied(string message, JsonObject? details = null) =>
        new("SAFETY_DENIED", message, details: details);

    public static TiaErrorException WorkerUnavailable(string message, bool retryable = true,
        bool outcomeUnknown = false, JsonObject? details = null) =>
        new("WORKER_UNAVAILABLE", message, retryable, outcomeUnknown, details);
}

/// <summary>一次转发给 Worker 的调用。ReadOnly 表示不修改工程/会话状态。</summary>
public sealed record WorkerCall(
    string Method,
    JsonObject Params,
    string Risk,
    bool ReadOnly,
    string OperationId,
    string? IdempotencyKey = null);

/// <summary>JsonNode 读取小工具（容忍 int/long/double/string 等不同数值表示）。</summary>
public static class JsonRead
{
    public static string? GetString(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static bool? GetBool(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    public static long? GetLong(JsonNode? node, string key)
    {
        if (node is not JsonObject obj || obj[key] is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (long)d;
        if (v.TryGetValue<string>(out var s) && long.TryParse(s, out var p)) return p;
        return null;
    }

    public static JsonArray Strings(IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add(v);
        return arr;
    }
}
