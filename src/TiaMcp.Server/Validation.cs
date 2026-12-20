using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TiaMcp.Server;

/// <summary>
/// Server 侧输入校验：名称、会话、源/块/表/PLC 名、对象路径、分页、JSON 参数、路径穿越。
/// 校验失败抛 <see cref="TiaErrorException"/>（VALIDATION_ERROR），由工具层转成结构化信封，
/// 不把异常抛给 MCP 宿主。
/// </summary>
public static partial class Validation
{
    [GeneratedRegex("^[0-9a-fA-F]{32}$")]
    private static partial Regex SessionIdRegex();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
    private static partial Regex IdentifierRegex();

    [GeneratedRegex("^[A-Za-z0-9._:\\-]{1,128}$")]
    private static partial Regex IdempotencyKeyRegex();

    [GeneratedRegex("^([A-Za-z_][A-Za-z0-9_]*)\\[(.+)\\]$")]
    private static partial Regex CollectionSegmentRegex();

    private static readonly char[] ForbiddenNameChars = { '/', '\\', ':', '*', '?', '"', '<', '>', '|', '[', ']' };

    private static readonly string[] ForbiddenMemberTokens =
    {
        "password", "passwd", "credential", "secret", "apikey", "api_key", "privatekey",
        "accesstoken", "authtoken", "sessiontoken", "internal", "reflection",
        "assembly", "gettype", "activator", "runtimehandle"
    };

    /// <summary>会话 ID：128 位随机十六进制（32 字符），见内部协议。</summary>
    public static string SessionId(string? value, string field = "session_id")
    {
        if (string.IsNullOrWhiteSpace(value) || !SessionIdRegex().IsMatch(value.Trim()))
            throw TiaErrorException.Validation(
                $"{field} 必须是 32 位十六进制会话 ID（由 tia_project_create/tia_project_open 返回）。",
                new JsonObject { ["field"] = field });
        return value.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// 工程对象名（项目/源/块/表/PLC/变量）：允许 Unicode 字母、数字、空格、下划线、连字符、点、括号等
    /// TIA 常见字符；拒绝路径分隔符、控制字符与 ".."。
    /// </summary>
    public static string Name(string? value, string field, int maxLength = 128)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw TiaErrorException.Validation($"{field} 不能为空。", new JsonObject { ["field"] = field });
        var v = value.Trim();
        if (v.Length > maxLength)
            throw TiaErrorException.Validation($"{field} 过长（>{maxLength} 字符）。",
                new JsonObject { ["field"] = field, ["length"] = v.Length });
        if (v.Contains("..", StringComparison.Ordinal) || v is "." or "..")
            throw TiaErrorException.Validation($"{field} 不得包含路径穿越片段：{v}",
                new JsonObject { ["field"] = field });
        foreach (var c in v)
        {
            if (char.IsControl(c) || ForbiddenNameChars.Contains(c))
                throw TiaErrorException.Validation($"{field} 包含非法字符 '{c}'：{v}",
                    new JsonObject { ["field"] = field });
        }
        return v;
    }

    public static string? OptionalName(string? value, string field, int maxLength = 128) =>
        string.IsNullOrWhiteSpace(value) ? null : Name(value, field, maxLength);

    /// <summary>成员/属性名：标识符形状，且不是内部/凭据成员。</summary>
    public static string Member(string? value, string field = "member")
    {
        if (string.IsNullOrWhiteSpace(value) || !IdentifierRegex().IsMatch(value.Trim()))
            throw TiaErrorException.Validation($"{field} 必须是合法成员名（字母/下划线开头）：{value}",
                new JsonObject { ["field"] = field });
        var v = value.Trim();
        if (IsForbiddenMember(v))
            throw TiaErrorException.PolicyDenied($"禁止访问内部/凭据成员：{v}",
                new JsonObject { ["field"] = field, ["matched"] = v });
        return v;
    }

    public static string? IdempotencyKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        if (!IdempotencyKeyRegex().IsMatch(v))
            throw TiaErrorException.Validation(
                "idempotency_key 只能含字母数字与 . _ : -，长度 1-128。",
                new JsonObject { ["field"] = "idempotency_key" });
        return v;
    }

    /// <summary>planId/planHash：Worker 生成的不透明标识，只做形状与长度校验。</summary>
    public static string OpaqueId(string? value, string field, int maxLength = 256)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw TiaErrorException.Validation($"{field} 不能为空。", new JsonObject { ["field"] = field });
        var v = value.Trim();
        if (v.Length > maxLength || v.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            throw TiaErrorException.Validation($"{field} 格式无效。",
                new JsonObject { ["field"] = field });
        return v;
    }

    public static (int Offset, int Limit) Pagination(int offset, int limit, int maxLimit = 1000)
    {
        if (offset < 0 || offset > 1_000_000)
            throw TiaErrorException.Validation("offset 必须在 0..1000000 之间。",
                new JsonObject { ["field"] = "offset", ["value"] = offset });
        if (limit < 0 || limit > maxLimit)
            throw TiaErrorException.Validation($"limit 必须在 0..{maxLimit} 之间（0 表示 Worker 默认/全部，受载荷上限约束）。",
                new JsonObject { ["field"] = "limit", ["value"] = limit });
        return (offset, limit);
    }

    public static void CheckNoTraversal(string path, string field)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw TiaErrorException.Validation($"{field} 不能为空。", new JsonObject { ["field"] = field });
        if (path.Any(char.IsControl))
            throw TiaErrorException.Validation($"{field} 包含控制字符。", new JsonObject { ["field"] = field });
        var segments = path.Split('/', '\\');
        if (segments.Any(s => s == ".."))
            throw TiaErrorException.Validation($"{field} 不得包含 .. 路径穿越段：{path}",
                new JsonObject { ["field"] = field });
    }

    /// <summary>
    /// 对象路径：JSON 字符串数组，如 ["Project","Devices[PLC_1]","DeviceItems[CPU]"]。
    /// 集合段 Collection[Name] 或 Collection[#0]；禁止空段、..、超长段、内部/凭据成员。
    /// </summary>
    public static (JsonArray Json, List<string> Segments) ObjectPath(string? pathJson, string field = "path_json")
    {
        if (string.IsNullOrWhiteSpace(pathJson))
            pathJson = "[\"Project\"]";
        JsonNode? node;
        try { node = JsonNode.Parse(pathJson); }
        catch (JsonException ex)
        {
            throw TiaErrorException.Validation($"{field} 不是合法 JSON：{ex.Message}",
                new JsonObject { ["field"] = field });
        }
        if (node is not JsonArray arr || arr.Count == 0 || arr.Count > 32)
            throw TiaErrorException.Validation($"{field} 必须是 1..32 段的 JSON 字符串数组。",
                new JsonObject { ["field"] = field });

        var segments = new List<string>();
        var json = new JsonArray();
        foreach (var item in arr)
        {
            if (item is not JsonValue v || !v.TryGetValue<string>(out var seg) || string.IsNullOrWhiteSpace(seg))
                throw TiaErrorException.Validation($"{field} 每段必须是非空字符串。",
                    new JsonObject { ["field"] = field });
            seg = seg.Trim();
            if (seg.Length > 256 || seg == ".." || seg.Contains("..", StringComparison.Ordinal)
                || seg.Any(char.IsControl) || seg.Contains('/') || seg.Contains('\\'))
                throw TiaErrorException.Validation($"{field} 段无效：{seg}",
                    new JsonObject { ["field"] = field, ["segment"] = seg });

            var m = CollectionSegmentRegex().Match(seg);
            if (m.Success)
            {
                var collection = m.Groups[1].Value;
                var inner = m.Groups[2].Value.Trim();
                if (inner.Length == 0 || inner.Contains('[') || inner.Contains(']'))
                    throw TiaErrorException.Validation($"{field} 集合段无效：{seg}",
                        new JsonObject { ["field"] = field, ["segment"] = seg });
                if (inner.StartsWith('#') && !inner[1..].All(char.IsDigit))
                    throw TiaErrorException.Validation($"{field} 索引段必须是 #数字：{seg}",
                        new JsonObject { ["field"] = field, ["segment"] = seg });
                if (IsForbiddenMember(collection) || IsForbiddenMember(inner))
                    throw TiaErrorException.PolicyDenied($"禁止访问内部/凭据成员：{seg}",
                        new JsonObject { ["field"] = field, ["segment"] = seg });
            }
            else
            {
                if (seg.Contains('[') || seg.Contains(']') || !IdentifierRegex().IsMatch(seg))
                    throw TiaErrorException.Validation(
                        $"{field} 普通段必须是属性名或 Collection[Name] 形状：{seg}",
                        new JsonObject { ["field"] = field, ["segment"] = seg });
                if (IsForbiddenMember(seg))
                    throw TiaErrorException.PolicyDenied($"禁止访问内部/凭据成员：{seg}",
                        new JsonObject { ["field"] = field, ["segment"] = seg });
            }
            segments.Add(seg);
            json.Add(seg);
        }
        return (json, segments);
    }

    /// <summary>解析 JSON 字符串参数（value/arguments/params），带形状要求。</summary>
    public static JsonNode? JsonParam(string? json, string field, string shape)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (JsonException ex)
        {
            throw TiaErrorException.Validation($"{field} 不是合法 JSON：{ex.Message}",
                new JsonObject { ["field"] = field });
        }
        var ok = shape switch
        {
            "array" => node is JsonArray,
            "object" => node is JsonObject,
            _ => node is not null
        };
        if (!ok)
            throw TiaErrorException.Validation($"{field} 必须是 JSON {shape}。",
                new JsonObject { ["field"] = field });
        return node;
    }

    public static string EnumValue(string? value, string field, IReadOnlyCollection<string> allowed, bool required)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required)
                throw TiaErrorException.Validation(
                    $"{field} 必填，可选值：{string.Join("|", allowed)}",
                    new JsonObject { ["field"] = field });
            return "";
        }
        var v = value.Trim();
        if (!allowed.Contains(v))
            throw TiaErrorException.Validation(
                $"{field} 不支持的值 '{v}'，可选值：{string.Join("|", allowed)}",
                new JsonObject { ["field"] = field, ["value"] = v });
        return v;
    }

    /// <summary>Safety/F 域令牌：safety、failsafe、F-CPU/F_CPU/F-PLC 等。普通名字含 f 不误杀。</summary>
    public static bool IsSafetyToken(string value)
    {
        var lower = value.ToLowerInvariant();
        if (lower.Contains("safety") || lower.Contains("failsafe") || lower.Contains("fail-safe"))
            return true;
        // 集合段内名或独立段：F-CPU、F_CPU、F-PLC、F-System、F_Runtime、FBlock...
        var inner = value;
        var m = CollectionSegmentRegex().Match(value);
        if (m.Success) inner = m.Groups[2].Value;
        var li = inner.ToLowerInvariant();
        return li.StartsWith("f-cpu") || li.StartsWith("f_cpu") || li.StartsWith("f-plc")
               || li.StartsWith("f_plc") || li.StartsWith("f-system") || li.StartsWith("f_system")
               || li.StartsWith("f-runtime") || li.StartsWith("f_runtime")
               || li == "f" || li.StartsWith("fblock") || li.StartsWith("f_block");
    }

    public static bool IsForbiddenMember(string value)
    {
        var lower = value.ToLowerInvariant();
        // 集合段取集合名与内名分别判断由调用方处理；这里对整串做令牌包含判断
        return ForbiddenMemberTokens.Any(t => lower.Contains(t));
    }
}
