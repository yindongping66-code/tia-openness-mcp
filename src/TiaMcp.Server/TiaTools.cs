using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;

namespace TiaMcp.Server;

/// <summary>
/// MCP 工具集 v0.2（29 个：v0.1 兼容 13 + 新增 16）。
/// 所有工具返回结构化 JSON 信封字符串（ok/operationId/mode/mock/risk/warnings/result，
/// 并保留 v0.1 顶层字段）。Server 先做策略与校验，再转发 Worker；
/// 校验/策略/Worker 错误都以 ok=false + error{code,message,retryable,outcomeUnknown,details}
/// 信封返回，不抛给宿主。mock 结果全程标注 mock=true。
/// 风险：R0 只读；R1 沙箱可逆写；R2 结构性/删除（计划+确认）；R3 在线/下载/强制本轮不开放；
/// R4 Safety 硬拒绝。
/// </summary>
[McpServerToolType]
public sealed class TiaTools
{
    private readonly WorkerClient _worker;
    private ServerPolicy Policy => _worker.Policy;

    private static readonly string[] PlanKinds = { "attribute_set", "method_call", "curated" };
    private static readonly string[] PlanActions =
    {
        "create_device", "plug_module", "delete_item", "create_subnet", "connect_node",
        "create_io_system", "connect_io", "create_technology_object", "delete_technology_object", "connect_technology_object_drive",
        "set_to_parameters", "set_profinet_names_irt",
        "instantiate_library", "import", "export"
    };

    public TiaTools(WorkerClient worker) => _worker = worker;

    private async Task<string> RunAsync(
        string method, string risk, bool readOnly, Func<JsonObject> build,
        CancellationToken ct, string? idempotencyKey = null,
        Action<JsonObject>? onEnvelope = null)
    {
        var operationId = TiaContract.NewOperationId();
        try
        {
            var parameters = build();
            var envelope = await _worker.ExecuteAsync(
                new WorkerCall(method, parameters, risk, readOnly, operationId,
                    Validation.IdempotencyKey(idempotencyKey)), ct);
            if (onEnvelope is not null && JsonNode.Parse(envelope) is JsonObject parsed)
                onEnvelope(parsed);
            return envelope;
        }
        catch (TiaErrorException ex)
        {
            return _worker.ErrorEnvelope(risk, operationId, ex);
        }
        catch (Exception ex)
        {
            return _worker.ErrorEnvelope(risk, operationId,
                new TiaErrorException("INTERNAL_ERROR", "Server 内部错误：" + ex.Message));
        }
    }

    private JsonObject SessionParams(string sessionId, string? plc)
    {
        var p = new JsonObject { ["sessionId"] = Validation.SessionId(sessionId) };
        if (Validation.OptionalName(plc, "plc") is { } plcName) p["plc"] = plcName;
        return p;
    }

    private JsonObject ListParams(string sessionId, string? plc, int offset, int limit)
    {
        var p = SessionParams(sessionId, plc);
        var (o, l) = Validation.Pagination(offset, limit);
        p["offset"] = o;
        p["limit"] = l;
        return p;
    }

    // ================= v0.1 兼容工具 =================

    [McpServerTool(Name = "tia_env_check", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("检查 TIA Portal Openness 环境（Openness DLL 版本、当前用户是否在 Siemens TIA Openness 组、已有 TIA 进程数、探测到的 TIA 版本）。不启动 TIA。任何操作前先调用；结果信封含 mode/mock 标注。")]
    public Task<string> EnvCheck(CancellationToken ct)
        => RunAsync("env_check", "R0", true, () => new JsonObject(), ct);

    [McpServerTool(Name = "tia_project_create", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("新建一个 TIA V20 项目并返回 sessionId。首次调用会启动 TIA 无界面实例，耗时约 1-3 分钟。项目创建在 directory\\name 目录下。只读模式下拒绝；配置了 TIA_MCP_ALLOWED_ROOTS 时 directory 必须位于其内。")]
    public Task<string> ProjectCreate(
        [Description("项目名，例如 Line3_Demo")] string name,
        [Description("项目父目录的绝对路径，例如 D:\\TIA\\Projects")] string directory,
        [Description("可选：幂等键；同键重试返回首次结果")] string? idempotency_key = null,
        CancellationToken ct = default)
        => RunAsync("project_create", "R1", false, () =>
        {
            Policy.CheckWritable("tia_project_create", "R1");
            var projectName = Validation.Name(name, "name");
            var dir = Policy.CheckPath(directory, "directory");
            return new JsonObject { ["name"] = projectName, ["directory"] = dir };
        }, ct, idempotency_key);

    [McpServerTool(Name = "tia_project_open", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("打开已有 .ap20 工程并返回 sessionId。自动把工程目录复制到沙箱副本后再打开（不改动源工程），因此只读模式下也允许。path 可以是 .ap20 文件路径或其所在工程目录；配置了允许根时必须位于其内。耗时约 1-3 分钟。")]
    public Task<string> ProjectOpen(
        [Description("源工程 .ap20 文件或工程目录的绝对路径")] string path,
        [Description("可选：幂等键；同键重试返回首次结果（同一沙箱会话）")] string? idempotency_key = null,
        CancellationToken ct = default)
        => RunAsync("project_open", "R1", false, () =>
        {
            var p = Policy.CheckPath(path, "path");
            return new JsonObject { ["path"] = p };
        }, ct, idempotency_key);

    [McpServerTool(Name = "tia_project_info", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("返回会话对应项目的信息：名称、版本、路径、设备/PLC 列表及块数量。")]
    public Task<string> ProjectInfo(
        [Description("tia_project_create / tia_project_open 返回的 session_id（32 位十六进制）")] string session_id,
        CancellationToken ct)
        => RunAsync("project_info", "R0", true, () => SessionParams(session_id, null), ct);

    [McpServerTool(Name = "tia_list_blocks", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("列出 PLC 程序块（递归含子文件夹）：名称、编号、编程语言。写代码前先看已有块名，避免重名。支持 offset/limit 分页（limit=0 表示全部，受载荷上限约束）。")]
    public Task<string> ListBlocks(
        [Description("会话 ID")] string session_id,
        [Description("可选：PLC 名称；不填则取第一个 PLC")] string? plc = null,
        [Description("分页偏移，默认 0")] int offset = 0,
        [Description("分页大小，默认 0=全部")] int limit = 0,
        CancellationToken ct = default)
        => RunAsync("list_blocks", "R0", true, () => ListParams(session_id, plc, offset, limit), ct);

    [McpServerTool(Name = "tia_list_tags", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("列出 PLC 变量表（递归含子文件夹）：每张表的名称、组路径、变量（名称/数据类型/地址）。写 SCL 引用全局变量/IO 前先查，避免符号名写错。支持 offset/limit 分页。")]
    public Task<string> ListTags(
        [Description("会话 ID")] string session_id,
        [Description("可选：PLC 名称；不填则取第一个 PLC")] string? plc = null,
        [Description("分页偏移，默认 0")] int offset = 0,
        [Description("分页大小，默认 0=全部")] int limit = 0,
        CancellationToken ct = default)
        => RunAsync("list_tags", "R0", true, () => ListParams(session_id, plc, offset, limit), ct);

    [McpServerTool(Name = "tia_list_types", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("列出 PLC 用户自定义数据类型（UDT，递归含子文件夹）：名称、命名空间、组路径。写 SCL 用到工程已有 UDT 前先查。支持 offset/limit 分页。")]
    public Task<string> ListTypes(
        [Description("会话 ID")] string session_id,
        [Description("可选：PLC 名称；不填则取第一个 PLC")] string? plc = null,
        [Description("分页偏移，默认 0")] int offset = 0,
        [Description("分页大小，默认 0=全部")] int limit = 0,
        CancellationToken ct = default)
        => RunAsync("list_types", "R0", true, () => ListParams(session_id, plc, offset, limit), ct);

    [McpServerTool(Name = "tia_create_tags", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("在 PLC 变量表中批量创建变量（表不存在则自动创建，默认表名 AI_Tags）。已存在的同名变量跳过并在 existing 中返回，不覆盖。tags_json 为 JSON 数组字符串。只读模式下拒绝。")]
    public Task<string> CreateTags(
        [Description("会话 ID")] string session_id,
        [Description("JSON 数组字符串：[{\"name\":\"MotorStart\",\"type\":\"Bool\",\"address\":\"%I0.0\"}]；type 用 PLC 数据类型名，address 如 %I0.0 / %Q0.0 / %MW10")] string tags_json,
        [Description("可选：变量表名，默认 AI_Tags；不存在自动创建")] string? table = null,
        [Description("可选：PLC 名称")] string? plc = null,
        [Description("可选：幂等键")] string? idempotency_key = null,
        CancellationToken ct = default)
        => RunAsync("create_tags", "R1", false, () =>
        {
            Policy.CheckWritable("tia_create_tags", "R1");
            Policy.CheckInputSize(tags_json, "tags_json");
            var p = SessionParams(session_id, plc);
            var tags = Validation.JsonParam(tags_json, "tags_json", "array") as JsonArray
                       ?? throw TiaErrorException.Validation("tags_json 必须是 JSON 数组。");
            if (tags.Count == 0 || tags.Count > 1000)
                throw TiaErrorException.Validation("tags_json 变量数量必须在 1..1000 之间。",
                    new JsonObject { ["count"] = tags.Count });
            foreach (var item in tags)
            {
                if (item is not JsonObject tag)
                    throw TiaErrorException.Validation("tags_json 每项必须是对象 {name,type,address?}。");
                Validation.Name(JsonRead.GetString(tag, "name"), "tags[].name");
                Validation.Name(JsonRead.GetString(tag, "type"), "tags[].type", 64);
                if (JsonRead.GetString(tag, "address") is { } address
                    && (address.Length > 32 || address.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))))
                    throw TiaErrorException.Validation($"tags[].address 格式无效：{address}");
                Policy.ScreenOperation(null, null, null, null, null, null, null, tag);
            }
            p["tags"] = tags.DeepClone();
            if (Validation.OptionalName(table, "table") is { } tableName) p["table"] = tableName;
            return p;
        }, ct, idempotency_key);

    [McpServerTool(Name = "tia_export_block", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("导出指定块的 SimaticML XML 文本（用于阅读现有逻辑）。XML 可能很大，受响应载荷上限约束。")]
    public Task<string> ExportBlock(
        [Description("会话 ID")] string session_id,
        [Description("块名，例如 FB_Motor")] string block_name,
        [Description("可选：PLC 名称")] string? plc = null,
        CancellationToken ct = default)
        => RunAsync("export_block", "R0", true, () =>
        {
            var p = SessionParams(session_id, plc);
            p["blockName"] = Validation.Name(block_name, "block_name");
            return p;
        }, ct);

    [McpServerTool(Name = "tia_generate_from_scl", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true),
     Description("核心工具：把一段 SCL 源码（可含多个块）作为外部源导入 PLC 并生成块。默认拒绝覆盖同名块（返回 conflicts）；overwrite=true 时先把旧块导出 XML 备份到沙箱 backups 目录。生成后务必调用 tia_compile 检查。只读模式下拒绝；SCL 大小受 TIA_MCP_MAX_INPUT_KB 约束。")]
    public Task<string> GenerateFromScl(
        [Description("会话 ID")] string session_id,
        [Description("外部源名称（唯一），例如 AI_Motor")] string source_name,
        [Description("SCL 源码全文")] string scl,
        [Description("是否允许覆盖同名块，默认 false")] bool overwrite = false,
        [Description("可选：PLC 名称")] string? plc = null,
        [Description("可选：幂等键")] string? idempotency_key = null,
        CancellationToken ct = default)
        => RunAsync("generate_from_scl", "R1", false, () =>
        {
            Policy.CheckWritable("tia_generate_from_scl", "R1");
            Policy.CheckInputSize(scl, "scl");
            if (string.IsNullOrWhiteSpace(scl))
                throw TiaErrorException.Validation("scl 不能为空。", new JsonObject { ["field"] = "scl" });
            var p = SessionParams(session_id, plc);
            p["sourceName"] = Validation.Name(source_name, "source_name");
            p["scl"] = scl;
            p["overwrite"] = overwrite;
            return p;
        }, ct, idempotency_key);

    [McpServerTool(Name = "tia_compile", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("编译会话中的 PLC 程序（不填 block_name 编译整个 PLC；填了则只编译该块）。返回 state、errorCount、warningCount 和结构化消息列表，用于修复闭环。编译会修改沙箱工程的编译状态，只读模式下拒绝。")]
    public Task<string> Compile(
        [Description("会话 ID")] string session_id,
        [Description("可选：只编译指定块名")] string? block_name = null,
        [Description("可选：PLC 名称")] string? plc = null,
        [Description("可选：幂等键")] string? idempotency_key = null,
        CancellationToken ct = default)
        => RunAsync("compile", "R1", false, () =>
        {
            Policy.CheckWritable("tia_compile", "R1");
            var p = SessionParams(session_id, plc);
            if (Validation.OptionalName(block_name, "block_name") is { } bn) p["blockName"] = bn;
            return p;
        }, ct, idempotency_key);

    [McpServerTool(Name = "tia_project_save", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("保存会话当前项目到磁盘（沙箱副本或新建项目目录）。只读模式下拒绝。")]
    public Task<string> ProjectSave(
        [Description("会话 ID")] string session_id,
        [Description("可选：幂等键")] string? idempotency_key = null,
        CancellationToken ct = default)
        => RunAsync("project_save", "R1", false, () =>
        {
            Policy.CheckWritable("tia_project_save", "R1");
            return SessionParams(session_id, null);
        }, ct, idempotency_key);

    [McpServerTool(Name = "tia_project_close", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true),
     Description("关闭项目并释放该 session。save=true（默认）先保存；save=false 丢弃未保存修改。只读模式下仅允许 save=false。释放后 session_id 失效；沙箱副本不自动删除。")]
    public Task<string> ProjectClose(
        [Description("会话 ID")] string session_id,
        [Description("关闭前是否保存，默认 true")] bool save = true,
        [Description("可选：幂等键")] string? idempotency_key = null,
        CancellationToken ct = default)
        => RunAsync("project_close", "R1", false, () =>
        {
            if (save) Policy.CheckWritable("tia_project_close(save=true)", "R1");
            var p = SessionParams(session_id, null);
            p["save"] = save;
            return p;
        }, ct, idempotency_key);

    // ================= v0.2 新增工具 =================

    [McpServerTool(Name = "tia_capabilities", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false),
     Description("返回 Server/Worker 能力与策略：mode（real/mock）、协议版本、TIA 版本、domains、methods、策略开关与支持边界（V20 真实；V21 仅探测/架构预留；Safety 硬拒绝；在线/下载/强制本轮不开放；Runtime API 独立）。Worker 不可用时 ok=false 但仍返回 Server 侧文档。")]
    public async Task<string> Capabilities(CancellationToken ct)
    {
        var operationId = TiaContract.NewOperationId();
        var (document, error, warnings) = await _worker.CapabilitiesDocumentAsync(ct);
        return error is null
            ? _worker.SuccessEnvelope("R0", operationId, document, warnings)
            : _worker.ErrorEnvelope("R0", operationId,
                new TiaErrorException(error.Code, error.Message, error.Retryable,
                    error.OutcomeUnknown, (JsonObject)error.Details.DeepClone())
                { PartialResult = document }, warnings);
    }

    [McpServerTool(Name = "tia_session_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false),
     Description("列出 Worker 当前会话：状态、创建/最后访问、过期时间、源/副本路径、mock 标记。Worker 重启后旧会话会明确报告丢失。")]
    public Task<string> SessionList(CancellationToken ct)
        => RunAsync("session_list", "R0", true, () => new JsonObject(), ct);

    [McpServerTool(Name = "tia_project_context", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("返回工程上下文摘要（设备/PLC/块/变量/类型/硬件等概览），供规划与编程前摸清现状，避免逐项全量列表。")]
    public Task<string> ProjectContext(
        [Description("会话 ID")] string session_id,
        [Description("可选：PLC 名称")] string? plc = null,
        CancellationToken ct = default)
        => RunAsync("project_context", "R0", true, () => SessionParams(session_id, plc), ct);

    [McpServerTool(Name = "tia_list_hardware", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("列出硬件组态：设备、机架/槽位、模块（name/type/path/domain/risk，含属性摘要）。分页 offset/limit，默认 limit=200。")]
    public Task<string> ListHardware(
        [Description("会话 ID")] string session_id,
        [Description("可选：PLC/设备名称过滤")] string? plc = null,
        [Description("分页偏移，默认 0")] int offset = 0,
        [Description("分页大小，默认 200，0=全部")] int limit = 200,
        CancellationToken ct = default)
        => RunAsync("list_hardware", "R0", true, () => ListParams(session_id, plc, offset, limit), ct);

    [McpServerTool(Name = "tia_hardware_catalog_find", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("只读检索本机 TIA 硬件目录（HardwareCatalog.Find）：按订货号/名称/关键词返回 TypeIdentifier、ArticleNumber、版本等，创建设备前先查本机目录，不要猜订货号。")]
    public Task<string> HardwareCatalogFind(
        [Description("检索词：订货号、设备名或关键词")] string query,
        [Description("最多返回条数，默认 200")] int limit = 200,
        CancellationToken ct = default)
        => RunAsync("catalog_find", "R0", true, () => new JsonObject { ["query"] = query, ["limit"] = limit }, ct);

    [McpServerTool(Name = "tia_probe_to_network", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("只读探测：枚举工艺对象全部参数路径/当前值（Parameters.Find 的确切路径名）与各设备网络接口/IoSystem 的动态属性（PnDeviceName/PnSendClock/IsochronousMode 等是否存在及当前值）、端口连接数。不写工程、不保存。设置 TO 参数/IRT 前先探测，不要猜参数名。")]
    public Task<string> ProbeToNetwork(
        [Description("会话 ID")] string session_id,
        [Description("可选：PLC 名称")] string? plc = null,
        CancellationToken ct = default)
        => RunAsync("probe_to_network", "R0", true,
            () => new JsonObject { ["sessionId"] = session_id, ["plc"] = plc }, ct);

    [McpServerTool(Name = "tia_list_networks", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("列出网络组态：子网、IO 系统、节点连接。分页 offset/limit，默认 limit=200。")]
    public Task<string> ListNetworks(
        [Description("会话 ID")] string session_id,
        [Description("可选：PLC/设备名称过滤")] string? plc = null,
        [Description("分页偏移，默认 0")] int offset = 0,
        [Description("分页大小，默认 200，0=全部")] int limit = 200,
        CancellationToken ct = default)
        => RunAsync("list_networks", "R0", true, () => ListParams(session_id, plc, offset, limit), ct);

    [McpServerTool(Name = "tia_list_technology_objects", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("列出工艺对象（轴、PID、运动控制等 Technology Objects）。分页 offset/limit，默认 limit=200。")]
    public Task<string> ListTechnologyObjects(
        [Description("会话 ID")] string session_id,
        [Description("可选：PLC 名称")] string? plc = null,
        [Description("分页偏移，默认 0")] int offset = 0,
        [Description("分页大小，默认 200，0=全部")] int limit = 200,
        CancellationToken ct = default)
        => RunAsync("list_technology_objects", "R0", true, () => ListParams(session_id, plc, offset, limit), ct);

    [McpServerTool(Name = "tia_list_drives", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("列出驱动设备（SINAMICS 等）及其组态摘要。分页 offset/limit，默认 limit=200。")]
    public Task<string> ListDrives(
        [Description("会话 ID")] string session_id,
        [Description("可选：PLC/设备名称过滤")] string? plc = null,
        [Description("分页偏移，默认 0")] int offset = 0,
        [Description("分页大小，默认 200，0=全部")] int limit = 200,
        CancellationToken ct = default)
        => RunAsync("list_drives", "R0", true, () => ListParams(session_id, plc, offset, limit), ct);

    [McpServerTool(Name = "tia_list_hmi", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("列出 HMI 设备、画面与变量连接摘要。分页 offset/limit，默认 limit=200。")]
    public Task<string> ListHmi(
        [Description("会话 ID")] string session_id,
        [Description("可选：设备名称过滤")] string? plc = null,
        [Description("分页偏移，默认 0")] int offset = 0,
        [Description("分页大小，默认 200，0=全部")] int limit = 200,
        CancellationToken ct = default)
        => RunAsync("list_hmi", "R0", true, () => ListParams(session_id, plc, offset, limit), ct);

    [McpServerTool(Name = "tia_list_libraries", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("列出工程库/全局库及类型摘要。分页 offset/limit，默认 limit=200。")]
    public Task<string> ListLibraries(
        [Description("会话 ID")] string session_id,
        [Description("可选：PLC/设备名称过滤")] string? plc = null,
        [Description("分页偏移，默认 0")] int offset = 0,
        [Description("分页大小，默认 200，0=全部")] int limit = 200,
        CancellationToken ct = default)
        => RunAsync("list_libraries", "R0", true, () => ListParams(session_id, plc, offset, limit), ct);

    [McpServerTool(Name = "tia_object_browse", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("浏览工程对象树子级：path_json 为字符串数组，如 [\"Project\",\"Devices[PLC_1]\"]（集合段 Collection[Name] 或 Collection[#0]）。返回 children（segment/name/type/kind/path/risk/readable/writable），分页 offset/limit。禁止 ..、内部/凭据成员。")]
    public Task<string> ObjectBrowse(
        [Description("会话 ID")] string session_id,
        [Description("对象路径 JSON 数组字符串，默认 [\"Project\"]")] string? path_json = null,
        [Description("分页偏移，默认 0")] int offset = 0,
        [Description("分页大小，默认 200，0=全部")] int limit = 200,
        CancellationToken ct = default)
        => RunAsync("object_browse", "R0", true, () =>
        {
            Policy.CheckInputSize(path_json, "path_json");
            var p = SessionParams(session_id, null);
            var (path, _) = Validation.ObjectPath(path_json);
            var (o, l) = Validation.Pagination(offset, limit);
            p["path"] = path;
            p["offset"] = o;
            p["limit"] = l;
            return p;
        }, ct);

    [McpServerTool(Name = "tia_object_get", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("读取工程对象的标量属性与动态属性摘要。path_json 形状同 tia_object_browse。")]
    public Task<string> ObjectGet(
        [Description("会话 ID")] string session_id,
        [Description("对象路径 JSON 数组字符串，默认 [\"Project\"]")] string? path_json = null,
        CancellationToken ct = default)
        => RunAsync("object_get", "R0", true, () =>
        {
            Policy.CheckInputSize(path_json, "path_json");
            var p = SessionParams(session_id, null);
            p["path"] = Validation.ObjectPath(path_json).Json;
            return p;
        }, ct);

    [McpServerTool(Name = "tia_attribute_get", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("读取工程对象单个属性值。attribute 为成员名；内部/凭据成员被拒绝。")]
    public Task<string> AttributeGet(
        [Description("会话 ID")] string session_id,
        [Description("属性/成员名，例如 Name")] string attribute,
        [Description("对象路径 JSON 数组字符串，默认 [\"Project\"]")] string? path_json = null,
        CancellationToken ct = default)
        => RunAsync("attribute_get", "R0", true, () =>
        {
            Policy.CheckInputSize(path_json, "path_json");
            var p = SessionParams(session_id, null);
            p["path"] = Validation.ObjectPath(path_json).Json;
            p["attribute"] = Validation.Member(attribute, "attribute");
            return p;
        }, ct);

    [McpServerTool(Name = "tia_operation_plan", ReadOnly = true, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("为通用写操作做计划（只校验+快照，不修改工程）：kind=attribute_set|method_call|curated。返回 planId/planHash/risk/requiresConfirmation/expiresAt/preview/rollbackSupported。R2 及以上应用时必须 confirm=true。Safety/在线/下载/强制在计划阶段即被拒绝。")]
    public Task<string> OperationPlan(
        [Description("会话 ID")] string session_id,
        [Description("计划类型：attribute_set | method_call | curated")] string kind,
        [Description("目标对象路径 JSON 数组字符串，默认 [\"Project\"]")] string? target_path_json = null,
        [Description("成员名（attribute_set/method_call 必填），例如 Name、PlugNew")] string? member = null,
        [Description("attribute_set 的新值，JSON 字符串")] string? value_json = null,
        [Description("method_call 参数，JSON 数组字符串；对象引用 {\"$objectPath\":[...]}，枚举 {\"$enum\":\"Full.Type.Name\",\"value\":\"Member\"}")] string? arguments_json = null,
        [Description("领域：hardware|network|technology|drive|hmi|library|import_export|plc")] string? domain = null,
        [Description("curated 动作：create_device|plug_module|delete_item|create_subnet|connect_node|create_io_system|connect_io|create_technology_object|delete_technology_object|connect_technology_object_drive|set_to_parameters|set_profinet_names_irt|instantiate_library|import|export")] string? action = null,
        [Description("curated 动作参数，JSON 对象字符串")] string? params_json = null,
        CancellationToken ct = default)
        => RunAsync("operation_plan", "R0", true, () =>
        {
            Policy.CheckInputSize(target_path_json, "target_path_json");
            Policy.CheckInputSize(value_json, "value_json");
            Policy.CheckInputSize(arguments_json, "arguments_json");
            Policy.CheckInputSize(params_json, "params_json");

            var p = SessionParams(session_id, null);
            var planKind = Validation.EnumValue(kind, "kind", PlanKinds, required: true);
            var (targetPath, segments) = Validation.ObjectPath(target_path_json, "target_path_json");
            var memberName = string.IsNullOrWhiteSpace(member) ? null : Validation.Member(member);
            var value = Validation.JsonParam(value_json, "value_json", "any");
            var arguments = Validation.JsonParam(arguments_json, "arguments_json", "array");
            var planDomain = Validation.EnumValue(domain, "domain", TiaContract.Domains, required: false);
            var planAction = Validation.EnumValue(action, "action", PlanActions, required: false);
            var parameters = Validation.JsonParam(params_json, "params_json", "object");

            if (planKind == "attribute_set" && (memberName is null || value is null))
                throw TiaErrorException.Validation("attribute_set 计划必须提供 member 与 value_json。");
            if (planKind == "method_call" && memberName is null)
                throw TiaErrorException.Validation("method_call 计划必须提供 member。");
            if (planKind == "curated" && planAction.Length == 0)
                throw TiaErrorException.Validation("curated 计划必须提供 action。");

            Policy.ScreenOperation(planKind, planAction, planDomain, memberName,
                segments, value, arguments, parameters);

            p["kind"] = planKind;
            p["targetPath"] = targetPath;
            if (memberName is not null) p["member"] = memberName;
            if (value is not null) p["value"] = value.DeepClone();
            if (arguments is not null) p["arguments"] = arguments.DeepClone();
            if (planDomain.Length > 0) p["domain"] = planDomain;
            if (planAction.Length > 0) p["action"] = planAction;
            if (parameters is not null) p["params"] = parameters.DeepClone();
            return p;
        }, ct, onEnvelope: RememberPlan);

    [McpServerTool(Name = "tia_operation_apply", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true),
     Description("应用 tia_operation_plan 的计划：必须带 plan_id/plan_hash；R2 及以上必须 confirm=true。计划过期、哈希不符、目标已变化、策略变化或 Safety 命中时拒绝。只读模式下拒绝。")]
    public Task<string> OperationApply(
        [Description("会话 ID")] string session_id,
        [Description("tia_operation_plan 返回的 planId")] string plan_id,
        [Description("tia_operation_plan 返回的 planHash")] string plan_hash,
        [Description("R2 及以上风险必须为 true")] bool confirm = false,
        [Description("可选：幂等键；同键重试返回首次结果")] string? idempotency_key = null,
        CancellationToken ct = default)
        => RunAsync("operation_apply", KnownPlanRisk(plan_id) ?? "R2", false, () =>
        {
            Policy.CheckWritable("tia_operation_apply", KnownPlanRisk(plan_id) ?? "R2");
            CheckPlanConfirmation(plan_id, confirm, "应用");
            var p = SessionParams(session_id, null);
            p["planId"] = Validation.OpaqueId(plan_id, "plan_id", 128);
            p["planHash"] = Validation.OpaqueId(plan_hash, "plan_hash");
            p["confirm"] = confirm;
            return p;
        }, ct, idempotency_key, onEnvelope: RememberPlan);

    [McpServerTool(Name = "tia_operation_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false),
     Description("查询计划/操作状态（planned/applied/rolled_back/expired/unknown 等）。plan_id 与 operation_id 至少提供一个。")]
    public Task<string> OperationStatus(
        [Description("可选：会话 ID")] string? session_id = null,
        [Description("可选：planId")] string? plan_id = null,
        [Description("可选：operationId（信封中的 operationId）")] string? operation_id = null,
        CancellationToken ct = default)
        => RunAsync("operation_status", "R0", true, () =>
        {
            if (string.IsNullOrWhiteSpace(plan_id) && string.IsNullOrWhiteSpace(operation_id))
                throw TiaErrorException.Validation("plan_id 与 operation_id 至少提供一个。");
            var p = new JsonObject();
            if (!string.IsNullOrWhiteSpace(session_id))
                p["sessionId"] = Validation.SessionId(session_id);
            if (!string.IsNullOrWhiteSpace(plan_id))
                p["planId"] = Validation.OpaqueId(plan_id, "plan_id", 128);
            if (!string.IsNullOrWhiteSpace(operation_id))
                p["operationId"] = Validation.OpaqueId(operation_id, "operation_id", 128);
            return p;
        }, ct);

    [McpServerTool(Name = "tia_operation_rollback", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true),
     Description("回滚已应用的计划。仅当快照足够时执行；否则返回结构化 UNSUPPORTED 与人工恢复说明。R2 及以上建议 confirm=true（Worker 会强制）。只读模式下拒绝。")]
    public Task<string> OperationRollback(
        [Description("会话 ID")] string session_id,
        [Description("要回滚的 planId")] string plan_id,
        [Description("R2 及以上风险应为 true")] bool confirm = false,
        [Description("可选：幂等键")] string? idempotency_key = null,
        CancellationToken ct = default)
        => RunAsync("operation_rollback", KnownPlanRisk(plan_id) ?? "R2", false, () =>
        {
            Policy.CheckWritable("tia_operation_rollback", KnownPlanRisk(plan_id) ?? "R2");
            CheckPlanConfirmation(plan_id, confirm, "回滚");
            var p = SessionParams(session_id, null);
            p["planId"] = Validation.OpaqueId(plan_id, "plan_id", 128);
            p["confirm"] = confirm;
            return p;
        }, ct, idempotency_key, onEnvelope: RememberPlan);

    // ---------- 计划风险缓存 ----------

    private void RememberPlan(JsonObject envelope)
    {
        var result = envelope["result"];
        var planId = JsonRead.GetString(result, "planId") ?? JsonRead.GetString(envelope, "planId");
        var risk = JsonRead.GetString(result, "risk") ?? JsonRead.GetString(envelope, "risk");
        if (planId is null || risk is null || TiaContract.RiskLevel(risk) == 0 && risk != "R0")
            return;
        _worker.RememberPlanRisk(planId, risk);
    }

    private string? KnownPlanRisk(string? planId) => _worker.KnownPlanRisk(planId);

    private void CheckPlanConfirmation(string planId, bool confirm, string verb)
    {
        var risk = KnownPlanRisk(planId);
        if (risk is null) return; // 未知计划由 Worker 按其记录强制
        var level = TiaContract.RiskLevel(risk);
        if (level >= 4)
            throw TiaErrorException.SafetyDenied(
                $"计划风险 {risk}（Safety）硬拒绝{verb}，请走人工 TIA Portal 安全流程。",
                new JsonObject { ["planId"] = planId, ["risk"] = risk });
        if (level >= 2 && !confirm)
            throw TiaErrorException.PolicyDenied(
                $"计划风险 {risk}，{verb}必须 confirm=true（先用 tia_operation_status/计划 preview 复核影响）。",
                new JsonObject { ["planId"] = planId, ["risk"] = risk, ["requiresConfirmation"] = true });
    }
}
