using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;

namespace TiaMcp.Server;

/// <summary>
/// MCP Resources v0.2：能力、策略、SCL 规则、安全边界、会话摘要/符号。
/// 每份资源都标注 mode/mock；Worker 错误以文档内结构化 error 呈现，绝不让资源读取崩溃 Server。
/// </summary>
[McpServerResourceType]
public sealed class TiaResources
{
    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly WorkerClient _worker;

    public TiaResources(WorkerClient worker) => _worker = worker;

    private string ModeBanner()
    {
        var (mode, mock, generation, running) = _worker.Snapshot();
        return mode switch
        {
            "mock" => $"> **MOCK 模式**：Worker 为模拟实现（第 {generation} 代），所有数据均为模拟，不接触真实 TIA/PLC。",
            "real" => $"> 真实 Worker 模式（第 {generation} 代，running={running}）。仍须遵守安全边界：Safety 硬拒绝，在线/下载/强制本轮不开放。",
            _ => "> Worker mode 未知（未启动或握手失败）：不得把本文档当作真实 TIA 状态；先调用 tia_capabilities 确认。"
        };
    }

    [McpServerResource(UriTemplate = "tia://capabilities", Name = "tia_capabilities_resource",
         Title = "TIA MCP 能力与支持边界", MimeType = "application/json"),
     Description("Server/Worker 能力文档：mode/mock、协议与 TIA 版本、domains/methods、策略、V20/V21 支持边界。")]
    public async Task<string> Capabilities(CancellationToken ct)
    {
        var (document, _, _) = await _worker.CapabilitiesDocumentAsync(ct);
        return document.ToJsonString(Pretty);
    }

    [McpServerResource(UriTemplate = "tia://policy", Name = "tia_policy_resource",
         Title = "TIA MCP 策略", MimeType = "application/json"),
     Description("当前 Server 策略：只读、允许根、输入/响应上限、队列、TTL、在线/下载/强制禁用与 Safety 硬拒绝。")]
    public async Task<string> Policy(CancellationToken ct)
    {
        var (ok, error, warnings) = await _worker.EnsureStartedAsync(ct);
        var (mode, mock, generation, running) = _worker.Snapshot();
        var doc = new JsonObject
        {
            ["ok"] = ok,
            ["mode"] = mode,
            ["mock"] = mock,
            ["workerGeneration"] = generation,
            ["workerRunning"] = running,
            ["serverVersion"] = TiaContract.ProductVersion,
            ["protocolVersion"] = TiaContract.ProtocolVersion,
            ["policy"] = _worker.Policy.ToJson(),
            ["warnings"] = JsonRead.Strings(warnings)
        };
        if (error is not null) doc["error"] = error.ToJson();
        return doc.ToJsonString(Pretty);
    }

    [McpServerResource(UriTemplate = "tia://rules/scl", Name = "tia_scl_rules_resource",
         Title = "SCL 编写规则摘要", MimeType = "text/markdown"),
     Description("SCL 自动编程规则摘要：接口、命名、符号引用、生成-编译-修错闭环与覆盖备份。")]
    public string SclRules() =>
        $"""
        # SCL 编写规则摘要（tia-openness-mcp {TiaContract.ProductVersion}）

        {ModeBanner()}

        ## 闭环
        1. 先 `tia_project_context` + `tia_list_blocks/tags/types` 摸清已有块、全局变量与 UDT；引用符号必须真实存在，缺变量先 `tia_create_tags`。
        2. `tia_generate_from_scl` 默认 `overwrite=false`；冲突时先 `tia_export_block` 看旧块，确认后才 `overwrite=true`（自动备份旧块 XML，记录 `backups` 路径）。
        3. 生成后立即 `tia_compile`（先单块、后整 PLC），按结构化 `messages`（state/path/description）逐条修，直至 0 error；warning 逐条说明。
        4. 编译通过才 `tia_project_save`。未下载、未在线测试必须在汇报中明说。

        ## 写法
        - 接口完整：`VAR_INPUT / VAR_OUTPUT / VAR_IN_OUT / VAR`（STATIC）类型明确；FB 静态变量不要用临时变量冒充状态。
        - 命名：块名带类型前缀（如 `FB_`、`FC_`、`DB_`），变量名表意；避免与系统块/已有块重名。
        - 不引用未声明符号；IO 地址与变量表一致；UDT 用工程已有类型（先 `tia_list_types`）。
        - 一次只改一个块或一组强相关块；SCL 大小受 `TIA_MCP_MAX_INPUT_KB` 约束，超限拆分。
        - Safety/F 块不在自动编程范围：硬拒绝，转人工流程。
        """;

    [McpServerResource(UriTemplate = "tia://safety-boundary", Name = "tia_safety_boundary_resource",
         Title = "安全边界", MimeType = "text/markdown"),
     Description("风险分级 R0-R4、Safety 硬拒绝、在线/下载/强制不开放、只读与允许根、mock 标注。")]
    public string SafetyBoundary() =>
        $"""
        # 安全边界（tia-openness-mcp {TiaContract.ProductVersion}）

        {ModeBanner()}

        ## 风险分级
        - **R0 只读**：列表、对象浏览、属性读取、计划（不改工程）。
        - **R1 沙箱可逆写**：新建/打开沙箱副本、建变量、SCL 生成、编译、保存、关闭。
        - **R2 结构性写**：删除、覆盖、硬件/网络/工艺/HMI 结构改动。必须先 `tia_operation_plan` 看 preview，再 `confirm=true` 应用；回滚仅在快照足够时可用。
        - **R3 在线/下载/强制**：本轮不开放真实执行，`TIA_MCP_ALLOW_ONLINE/DOWNLOAD/FORCE` 不放行。
        - **R4 Safety**：Safety/F 域写入与安全下载**硬拒绝**，不受任何开关放行，转人工 TIA Portal 安全流程。

        ## 其它边界
        - `project_open` 只操作沙箱副本，不改源工程；`TIA_MCP_READ_ONLY=1` 拒绝工程写；`TIA_MCP_ALLOWED_ROOTS` 限制工程路径。
        - 不静默回退 Mock：需 `TIA_MCP_ALLOW_MOCK=1` 或显式指向 mock 命名的 Worker；mock 全程标注，mock 结果不得用于安全决策。
        - 发送后超时/取消的写操作结果未知（`outcomeUnknown=true`），后续写被毒化直至迟到响应或 Worker 重启；不得假设已回滚。
        - Worker 重启后旧会话明确报告丢失，不伪造连续性。
        - V20 为真实 Worker 目标；V21/V21.1 仅版本探测与双宿主架构预留（模块化 .NET Framework 4.8 断裂需双适配器/双宿主），本轮不宣称真实支持。
        - 在线监控等 Runtime API 是独立面，不在本 Server 内。
        """;

    [McpServerResource(UriTemplate = "tia://sessions", Name = "tia_sessions_resource",
         Title = "会话列表", MimeType = "application/json"),
     Description("Worker 当前会话列表信封（状态、源/副本路径、TTL、mock 标记）。")]
    public Task<string> Sessions(CancellationToken ct)
        => _worker.ExecuteAsync(new WorkerCall("session_list", new JsonObject(), "R0", true,
            TiaContract.NewOperationId()), ct);

    [McpServerResource(UriTemplate = "tia://sessions/{sessionId}/summary", Name = "tia_session_summary_resource",
         Title = "会话摘要", MimeType = "application/json"),
     Description("单个会话的工程上下文摘要（project_context；Worker 不支持时回退 project_info）。")]
    public async Task<string> SessionSummary(
        [Description("会话 ID（32 位十六进制）")] string sessionId, CancellationToken ct)
    {
        string sid;
        try { sid = Validation.SessionId(sessionId, "sessionId"); }
        catch (TiaErrorException ex)
        {
            return _worker.ErrorEnvelope("R0", TiaContract.NewOperationId(), ex);
        }

        var envelope = await _worker.ExecuteAsync(new WorkerCall("project_context",
            new JsonObject { ["sessionId"] = sid }, "R0", true, TiaContract.NewOperationId()), ct);
        if (JsonNode.Parse(envelope) is JsonObject parsed
            && JsonRead.GetBool(parsed, "ok") == false
            && JsonRead.GetString(parsed["error"], "code") == "UNSUPPORTED")
        {
            return await _worker.ExecuteAsync(new WorkerCall("project_info",
                new JsonObject { ["sessionId"] = sid }, "R0", true, TiaContract.NewOperationId()), ct);
        }
        return envelope;
    }

    [McpServerResource(UriTemplate = "tia://sessions/{sessionId}/symbols", Name = "tia_session_symbols_resource",
         Title = "会话符号表", MimeType = "application/json"),
     Description("单个会话的块/变量表/UDT 符号摘要（各分页上限 500），供编程前查符号。")]
    public async Task<string> SessionSymbols(
        [Description("会话 ID（32 位十六进制）")] string sessionId, CancellationToken ct)
    {
        string sid;
        try { sid = Validation.SessionId(sessionId, "sessionId"); }
        catch (TiaErrorException ex)
        {
            return _worker.ErrorEnvelope("R0", TiaContract.NewOperationId(), ex);
        }

        var doc = new JsonObject
        {
            ["sessionId"] = sid,
            ["serverVersion"] = TiaContract.ProductVersion
        };
        var errors = new JsonArray();
        var allOk = true;
        foreach (var (key, method) in new[]
                 {
                     ("blocks", "list_blocks"), ("tags", "list_tags"), ("types", "list_types")
                 })
        {
            var envelope = await _worker.ExecuteAsync(new WorkerCall(method,
                new JsonObject { ["sessionId"] = sid, ["offset"] = 0, ["limit"] = 500 },
                "R0", true, TiaContract.NewOperationId()), ct);
            var parsed = JsonNode.Parse(envelope) as JsonObject;
            doc["mode"] = JsonRead.GetString(parsed, "mode") ?? "unknown";
            doc["mock"] = JsonRead.GetBool(parsed, "mock") ?? false;
            if (JsonRead.GetBool(parsed, "ok") == true)
            {
                doc[key] = parsed?["result"]?.DeepClone();
            }
            else
            {
                allOk = false;
                doc[key] = null;
                errors.Add(new JsonObject
                {
                    ["section"] = key,
                    ["error"] = parsed?["error"]?.DeepClone()
                });
            }
        }
        doc["ok"] = allOk;
        if (errors.Count > 0) doc["errors"] = errors;
        if (JsonRead.GetBool(doc, "mock") == true)
            doc["warnings"] = JsonRead.Strings(new[]
                { "MOCK Worker：符号表为模拟数据，不接触真实 TIA/PLC。" });
        return doc.ToJsonString(Pretty);
    }
}
