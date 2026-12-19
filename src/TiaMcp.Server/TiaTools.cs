using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;

namespace TiaMcp.Server;

/// <summary>
/// MCP 工具集（P0）。所有工具都是对 Worker 的薄封装：
/// 参数用 snake_case，转发到 Worker 时映射为其 camelCase 字段。
/// </summary>
[McpServerToolType]
public sealed class TiaTools
{
    private readonly WorkerClient _worker;

    public TiaTools(WorkerClient worker) => _worker = worker;

    [McpServerTool(Name = "tia_env_check"),
     Description("检查 TIA Portal V20 Openness 环境（Openness DLL 版本、当前用户是否在 Siemens TIA Openness 组、已有 TIA 进程数）。不启动 TIA、毫秒级返回，任何操作前先调用。")]
    public Task<string> EnvCheck(CancellationToken ct)
        => _worker.CallAsTextAsync("env_check", null, ct);

    [McpServerTool(Name = "tia_project_create"),
     Description("新建一个 TIA V20 项目并返回 session_id。首次调用会启动 TIA 无界面实例，耗时约 1-3 分钟。项目创建在 directory\\name 目录下。")]
    public Task<string> ProjectCreate(
        [Description("项目名，例如 Line3_Demo（仅字母数字下划线）")] string name,
        [Description("项目父目录的绝对路径，例如 D:\\TIA\\Projects")] string directory,
        CancellationToken ct)
        => _worker.CallAsTextAsync("project_create",
            new Dictionary<string, object?> { ["name"] = name, ["directory"] = directory }, ct);

    [McpServerTool(Name = "tia_project_open"),
     Description("打开已有 .ap20 工程并返回 session_id。会自动把工程目录复制到沙箱副本后再打开（不改动源工程）。path 可以是 .ap20 文件路径或其所在工程目录。耗时约 1-3 分钟。")]
    public Task<string> ProjectOpen(
        [Description("源工程 .ap20 文件或工程目录的绝对路径")] string path,
        CancellationToken ct)
        => _worker.CallAsTextAsync("project_open",
            new Dictionary<string, object?> { ["path"] = path }, ct);

    [McpServerTool(Name = "tia_project_info"),
     Description("返回会话对应项目的信息：名称、版本、路径、设备/PLC 列表及块数量。")]
    public Task<string> ProjectInfo(
        [Description("tia_project_create / tia_project_open 返回的 session_id")] string session_id,
        CancellationToken ct)
        => _worker.CallAsTextAsync("project_info",
            new Dictionary<string, object?> { ["sessionId"] = session_id }, ct);

    [McpServerTool(Name = "tia_list_blocks"),
     Description("列出 PLC 程序块（递归含子文件夹）：名称、编号、编程语言。写代码前先看已有块名，避免重名。")]
    public Task<string> ListBlocks(
        [Description("会话 ID")] string session_id,
        [Description("可选：PLC 名称；不填则取第一个 PLC")] string? plc = null,
        CancellationToken ct = default)
        => _worker.CallAsTextAsync("list_blocks",
            new Dictionary<string, object?> { ["sessionId"] = session_id, ["plc"] = plc }, ct);

    [McpServerTool(Name = "tia_list_tags"),
     Description("列出 PLC 变量表（递归含子文件夹）：每张表的名称、组路径、变量（名称/数据类型/地址）。写 SCL 引用全局变量/IO 前先查，避免符号名写错。")]
    public Task<string> ListTags(
        [Description("会话 ID")] string session_id,
        [Description("可选：PLC 名称；不填则取第一个 PLC")] string? plc = null,
        CancellationToken ct = default)
        => _worker.CallAsTextAsync("list_tags",
            new Dictionary<string, object?> { ["sessionId"] = session_id, ["plc"] = plc }, ct);

    [McpServerTool(Name = "tia_list_types"),
     Description("列出 PLC 用户自定义数据类型（UDT，递归含子文件夹）：名称、命名空间、组路径。写 SCL 用到工程已有 UDT 前先查。")]
    public Task<string> ListTypes(
        [Description("会话 ID")] string session_id,
        [Description("可选：PLC 名称；不填则取第一个 PLC")] string? plc = null,
        CancellationToken ct = default)
        => _worker.CallAsTextAsync("list_types",
            new Dictionary<string, object?> { ["sessionId"] = session_id, ["plc"] = plc }, ct);

    [McpServerTool(Name = "tia_create_tags"),
     Description("在 PLC 变量表中批量创建变量（表不存在则自动创建，默认表名 AI_Tags）。已存在的同名变量跳过并在 existing 中返回，不覆盖。tags_json 为 JSON 数组字符串，例如 [{\"name\":\"MotorStart\",\"type\":\"Bool\",\"address\":\"%I0.0\"}]。")]
    public Task<string> CreateTags(
        [Description("会话 ID")] string session_id,
        [Description("JSON 数组字符串：[{\"name\":\"MotorStart\",\"type\":\"Bool\",\"address\":\"%I0.0\"}]；type 用 PLC 数据类型名（Bool/Int/Real…），address 如 %I0.0 / %Q0.0 / %MW10")] string tags_json,
        [Description("可选：变量表名，默认 AI_Tags；不存在自动创建")] string? table = null,
        [Description("可选：PLC 名称")] string? plc = null,
        CancellationToken ct = default)
    {
        JsonNode? tags;
        try { tags = JsonNode.Parse(tags_json); }
        catch (Exception ex) { throw new ArgumentException("tags_json 不是合法 JSON: " + ex.Message); }
        if (tags is not JsonArray) throw new ArgumentException("tags_json 必须是 JSON 数组");
        return _worker.CallAsTextAsync("create_tags",
            new Dictionary<string, object?>
            {
                ["sessionId"] = session_id,
                ["tags"] = tags,
                ["table"] = table,
                ["plc"] = plc
            }, ct);
    }

    [McpServerTool(Name = "tia_export_block"),
     Description("导出指定块的 SimaticML XML 文本（用于阅读现有逻辑）。XML 可能很大。")]
    public Task<string> ExportBlock(
        [Description("会话 ID")] string session_id,
        [Description("块名，例如 FB_Motor")] string block_name,
        [Description("可选：PLC 名称")] string? plc = null,
        CancellationToken ct = default)
        => _worker.CallAsTextAsync("export_block",
            new Dictionary<string, object?> { ["sessionId"] = session_id, ["blockName"] = block_name, ["plc"] = plc }, ct);

    [McpServerTool(Name = "tia_generate_from_scl"),
     Description("核心工具：把一段 SCL 源码（可含多个块：FUNCTION_BLOCK / FUNCTION / ORGANIZATION_BLOCK / DATA_BLOCK / TYPE）作为外部源导入 PLC 并生成块。默认拒绝覆盖同名块（返回 conflicts 列表）；确认后可传 overwrite=true，覆盖前会把旧块导出 XML 备份到沙箱 backups 目录并在结果 backups 中返回路径。生成后务必调用 tia_compile 检查。")]
    public Task<string> GenerateFromScl(
        [Description("会话 ID")] string session_id,
        [Description("外部源名称（唯一），例如 AI_Motor")] string source_name,
        [Description("SCL 源码全文")] string scl,
        [Description("是否允许覆盖同名块，默认 false")] bool overwrite = false,
        [Description("可选：PLC 名称")] string? plc = null,
        CancellationToken ct = default)
        => _worker.CallAsTextAsync("generate_from_scl",
            new Dictionary<string, object?>
            {
                ["sessionId"] = session_id,
                ["sourceName"] = source_name,
                ["scl"] = scl,
                ["overwrite"] = overwrite,
                ["plc"] = plc
            }, ct);

    [McpServerTool(Name = "tia_compile"),
     Description("编译会话中的 PLC 程序（不填 block_name 编译整个 PLC；填了则只编译该块）。返回 state、errorCount、warningCount 和结构化消息列表（state/path/description），用于修复闭环。")]
    public Task<string> Compile(
        [Description("会话 ID")] string session_id,
        [Description("可选：只编译指定块名")] string? block_name = null,
        [Description("可选：PLC 名称")] string? plc = null,
        CancellationToken ct = default)
        => _worker.CallAsTextAsync("compile",
            new Dictionary<string, object?> { ["sessionId"] = session_id, ["blockName"] = block_name, ["plc"] = plc }, ct);

    [McpServerTool(Name = "tia_project_save"),
     Description("保存会话当前项目到磁盘。")]
    public Task<string> ProjectSave(
        [Description("会话 ID")] string session_id,
        CancellationToken ct)
        => _worker.CallAsTextAsync("project_save",
            new Dictionary<string, object?> { ["sessionId"] = session_id }, ct);

    [McpServerTool(Name = "tia_project_close"),
     Description("关闭项目并释放该 session。save=true（默认）先保存。释放后 session_id 失效。")]
    public Task<string> ProjectClose(
        [Description("会话 ID")] string session_id,
        [Description("关闭前是否保存，默认 true")] bool save = true,
        CancellationToken ct = default)
        => _worker.CallAsTextAsync("project_close",
            new Dictionary<string, object?> { ["sessionId"] = session_id, ["save"] = save }, ct);
}