using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace TiaMcp.Server;

/// <summary>
/// MCP Prompts v0.2：把规划、编程、改工程、硬件、工艺对象、HMI、仿真/测试、
/// 下载清单与安全边界的工作流固化为可复用提示词。
/// 所有提示词都重申支持边界：V20 真实 Worker；V21 仅探测/架构预留；
/// Safety 硬拒绝；在线/下载/强制本轮不开放；Runtime API 独立；mock 全程标注。
/// </summary>
[McpServerPromptType]
public sealed class TiaPrompts
{
    private const string Boundary =
        """
        通用边界（必须遵守）：
        - 先调用 tia_capabilities 与 tia_env_check，确认 mode 是 real 还是 mock；mock 结果只是模拟，绝不能当作真实工程结论汇报。
        - 本轮真实支持的是 TIA Portal V20（Update 7）Worker；V21/V21.1 仅做版本探测与双宿主架构预留，不得宣称已支持。
        - project_open 只操作沙箱副本，不改源工程；保存/关闭前确认 session 与目标。
        - 写操作分级：R0 只读；R1 沙箱可逆写；R2 结构性/删除必须先 tia_operation_plan 看 preview，再 confirm=true 应用；R3 在线/下载/强制本轮不开放；R4 Safety/F 域写入与安全下载硬拒绝，转人工 TIA Portal 流程。
        - 在线监控等 Runtime API 是独立面，不在本 Server 内，不要假装能读在线值。
        - 工具返回 JSON 信封：先看 ok/mode/mock/risk/warnings；ok=false 时读 error.code/message/outcomeUnknown，outcomeUnknown=true 表示结果未知，不得假设已回滚，先查 tia_operation_status / tia_session_list。
        - 列表用 offset/limit 分页；对象树先 tia_object_browse / tia_object_get 再计划修改，不要猜路径与成员名。
        """;

    private static GetPromptResult Prompt(string description, string body) => new()
    {
        Description = description,
        Messages = new List<PromptMessage>
        {
            new()
            {
                Role = Role.User,
                Content = new TextContentBlock { Text = body }
            }
        }
    };

    private static string Context(string? goal, string? sessionId, string? context)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(goal)) parts.Add("目标：" + Truncate(goal));
        if (!string.IsNullOrWhiteSpace(sessionId)) parts.Add("已知 session_id：" + Truncate(sessionId, 128));
        if (!string.IsNullOrWhiteSpace(context)) parts.Add("补充上下文：" + Truncate(context));
        return parts.Count == 0 ? "" : "\n" + string.Join("\n", parts) + "\n";
    }

    private static string Truncate(string value, int max = 2000) =>
        value.Length <= max ? value : value[..max] + "…（已截断）";

    [McpServerPrompt(Name = "tia_planning", Title = "TIA 工程规划"),
     Description("为 TIA 工程任务做规划：摸清能力与工程上下文、拆分只读/写步骤、标注风险与确认点。")]
    public GetPromptResult Planning(
        [Description("任务目标")] string? goal = null,
        [Description("可选：已有 session_id")] string? session_id = null,
        [Description("可选：补充上下文")] string? context = null)
        => Prompt("TIA 工程规划",
            $"""
            你是 TIA Portal 工程规划助手。请先规划、后动手，不要直接改工程。
            {Context(goal, session_id, context)}
            步骤：
            1. tia_capabilities + tia_env_check：确认 real/mock、TIA 版本、策略（只读/允许根/队列）。
            2. 无会话时用 tia_project_open（沙箱副本）或 tia_project_create 打开/新建；有会话先 tia_session_list 核对。
            3. tia_project_context 摸清设备/PLC/块/变量/类型概览；需要细节再分页 tia_list_blocks/tags/types/hardware/networks。
            4. 把任务拆成：只读探查（R0）→ 沙箱可逆写（R1）→ 结构性写（R2，先计划后确认）→ 明确排除项（R3 在线/下载/强制、R4 Safety）。
            5. 输出计划：每步用哪个工具、输入、预期信封字段、失败/未知结果（outcomeUnknown）时如何核查、回滚方式。
            6. 涉及覆盖/删除/改硬件时，明确要求人工确认点，不要自行 confirm。

            {Boundary}
            """);

    [McpServerPrompt(Name = "tia_block_programming", Title = "SCL 块编程闭环"),
     Description("SCL 自动编程闭环：查上下文、写 SCL、生成块、编译、按消息修错、备份覆盖。")]
    public GetPromptResult BlockProgramming(
        [Description("要实现的块功能")] string? goal = null,
        [Description("可选：已有 session_id")] string? session_id = null,
        [Description("可选：接口/变量约定等上下文")] string? context = null)
        => Prompt("SCL 块编程闭环",
            $"""
            你是 TIA SCL 编程助手，遵循「写 SCL → 生成块 → 编译器当裁判 → 按消息修」闭环。
            {Context(goal, session_id, context)}
            步骤：
            1. tia_capabilities 确认 real/mock；mock 下只能验证协议与流程，不得声称块已在真实工程生成。
            2. tia_project_context + tia_list_blocks/tags/types：确认已有块名、全局变量、UDT，引用符号必须真实存在；缺变量先 tia_create_tags（同名跳过不覆盖）。
            3. 写 SCL：接口（VAR_INPUT/OUTPUT/IN_OUT/STATIC）完整、类型明确、不用未声明符号、避免与系统块重名；一次只改一个块/一组强相关块。
            4. tia_generate_from_scl 默认 overwrite=false；返回 conflicts 时先 tia_export_block 看旧块，再决定是否 overwrite=true（覆盖前自动备份 XML，记录 backups 路径）。
            5. tia_compile（先单块后整 PLC）：按 messages 的 state/path/description 逐条修 SCL，重复生成+编译直至 0 error；warning 要逐条说明是否可接受。
            6. 编译通过后才 tia_project_save；汇报块名、接口、备份路径、编译结果与未验证项（未下载、未在线测试）。

            {Boundary}
            """);

    [McpServerPrompt(Name = "tia_project_modification", Title = "工程修改（计划/应用/回滚）"),
     Description("用对象浏览 + operation_plan/apply/status/rollback 安全修改工程结构与属性。")]
    public GetPromptResult ProjectModification(
        [Description("要做的修改")] string? goal = null,
        [Description("可选：已有 session_id")] string? session_id = null,
        [Description("可选：补充上下文")] string? context = null)
        => Prompt("工程修改（计划/应用/回滚）",
            $"""
            你是 TIA 工程修改助手。通用写操作必须走计划/应用两段式，禁止跳过计划直接改。
            {Context(goal, session_id, context)}
            步骤：
            1. tia_project_context 与相关领域列表（hardware/networks/technology/drives/hmi/libraries）定位目标。
            2. tia_object_browse 从 ["Project"] 逐级确认真实路径段；tia_object_get / tia_attribute_get 读现状值，不要猜成员名与枚举。
            3. tia_operation_plan（attribute_set/method_call/curated）：检查返回的 risk、preview、snapshot、rollbackSupported、expiresAt。
            4. R2 及以上：把 preview 影响（删除/覆盖/结构变化）明确呈现给用户，得到确认后才 tia_operation_apply(confirm=true)；带 idempotency_key 防重试重复执行。
            5. 应用后 tia_operation_status 核对状态，并用列表/对象读取验证结果；需要撤销时 tia_operation_rollback，UNSUPPORTED 时按人工恢复说明处理，不要硬凑。
            6. 计划过期、哈希不符、目标已变化时重新计划，不要复用旧 planId 强行应用。

            {Boundary}
            """);

    [McpServerPrompt(Name = "tia_hardware_design", Title = "硬件与网络组态设计"),
     Description("硬件/网络组态：设备、模块插槽、子网与 IO 系统的探查、计划与验证。")]
    public GetPromptResult HardwareDesign(
        [Description("硬件/网络设计目标")] string? goal = null,
        [Description("可选：已有 session_id")] string? session_id = null,
        [Description("可选：订货号/拓扑等上下文")] string? context = null)
        => Prompt("硬件与网络组态设计",
            $"""
            你是 TIA 硬件与网络组态助手。硬件改动多为 R2 结构性写，必须计划+确认。
            {Context(goal, session_id, context)}
            步骤：
            1. tia_list_hardware + tia_list_networks 摸清现有设备、机架/槽位、子网、IO 系统；分页读全，不要只看第一页。
            2. tia_object_browse/object_get 确认目标设备与模块的真实路径、属性与可写性；订货号/固件版本以工程内读到的为准，不臆造。
            3. 新增设备/插模块/建子网/连节点/IO 系统连接走 tia_operation_plan 的 curated 动作（create_device/plug_module/create_subnet/connect_node/create_io_system/connect_io），删除走 delete_item 并重点复核 preview。
            4. R2 应用前呈现影响清单（地址变化、IO 分配、网络拓扑）并等人工确认；应用后重新 list_hardware/list_networks 验证，并 tia_compile 检查一致性。
            5. Safety/F-CPU 相关硬件与参数一律硬拒绝，转人工流程；下载到真实硬件本轮不开放。

            {Boundary}
            """);

    [McpServerPrompt(Name = "tia_technology_objects", Title = "工艺对象与驱动"),
     Description("工艺对象（轴/PID/运动）与驱动的探查、创建/删除计划与参数核对。")]
    public GetPromptResult TechnologyObjects(
        [Description("工艺对象/驱动目标")] string? goal = null,
        [Description("可选：已有 session_id")] string? session_id = null,
        [Description("可选：轴/驱动参数等上下文")] string? context = null)
        => Prompt("工艺对象与驱动",
            $"""
            你是 TIA 工艺对象与驱动助手。
            {Context(goal, session_id, context)}
            步骤：
            1. tia_list_technology_objects + tia_list_drives + tia_list_hardware：确认现有轴/PID/驱动及其归属 PLC 与硬件关联。
            2. tia_object_browse/object_get/attribute_get 读关键参数现状（限位、加减速、编码器、报文等以工程实际属性为准）。
            3. 创建/删除工艺对象走 tia_operation_plan curated（create_technology_object/delete_technology_object）；参数修改走 attribute_set 计划；逐项核对 preview 与 rollbackSupported。
            4. R2 确认后应用，应用后重新列表+读属性验证，tia_compile 检查；运动相关参数改动必须提示人工复核与现场风险。
            5. 不做在线调试、强制或下载；驱动 Safety 功能（STO/SS1 等）硬拒绝，转人工流程。

            {Boundary}
            """);

    [McpServerPrompt(Name = "tia_hmi", Title = "HMI 组态"),
     Description("HMI 设备、画面与变量连接的探查与计划修改。")]
    public GetPromptResult Hmi(
        [Description("HMI 目标")] string? goal = null,
        [Description("可选：已有 session_id")] string? session_id = null,
        [Description("可选：画面/变量约定等上下文")] string? context = null)
        => Prompt("HMI 组态",
            $"""
            你是 TIA HMI 组态助手。
            {Context(goal, session_id, context)}
            步骤：
            1. tia_list_hmi 摸清 HMI 设备、画面、变量连接；tia_list_tags 核对 PLC 侧符号，HMI 变量必须引用真实存在的 PLC 变量。
            2. tia_object_browse/object_get 确认 HMI 对象真实路径与属性；不要假设画面/对象命名。
            3. 修改走 tia_operation_plan（attribute_set/method_call/curated，domain=hmi），看 preview/risk 后按 R2 规则确认应用。
            4. 应用后重新 tia_list_hmi 验证，tia_compile 检查连接一致性；汇报未验证项（未下载到 HMI、未做画面仿真时明确说明）。
            5. 涉及 Safety 画面/确认按钮等安全相关 HMI 元素时硬拒绝自动修改，转人工流程。

            {Boundary}
            """);

    [McpServerPrompt(Name = "tia_simulation_test", Title = "仿真与测试"),
     Description("离线验证与仿真测试规划：编译、沙箱副本、PLCSIM 边界与断言设计。")]
    public GetPromptResult SimulationTest(
        [Description("要验证的功能")] string? goal = null,
        [Description("可选：已有 session_id")] string? session_id = null,
        [Description("可选：测试用例/断言上下文")] string? context = null)
        => Prompt("仿真与测试",
            $"""
            你是 TIA 仿真与测试助手。先分清「本 Server 能验证的」与「不能验证的」，不要把离线通过说成现场通过。
            {Context(goal, session_id, context)}
            步骤：
            1. tia_capabilities 确认 real/mock；mock 只能验证协议流程，不能证明逻辑正确。
            2. 离线验证：tia_compile 整 PLC 0 error 是最低门槛；逐条处理 warning；用 tia_list_blocks/tags/types 与 tia_export_block 复核接口与引用。
            3. 设计测试用例表：输入组合、预期输出、边界值、故障注入（传感器断线、超限、急停信号的逻辑层模拟），标注每条用例当前能在哪一层验证。
            4. PLCSIM/在线监控/强制 IO 属于在线与 Runtime 面，本轮 Server 不开放：明确列为人工或后续独立工具验证项，给出人工操作清单，不要假装已执行。
            5. 测试都在沙箱副本会话内进行；汇报通过/失败/未验证三类结论与证据（编译消息、备份路径、会话 ID）。

            {Boundary}
            """);

    [McpServerPrompt(Name = "tia_download_checklist", Title = "下载前检查清单（人工执行）"),
     Description("生成下载到 PLC/HMI 前的人工检查清单；本 Server 不执行下载。")]
    public GetPromptResult DownloadChecklist(
        [Description("下载目标设备/范围")] string? goal = null,
        [Description("可选：已有 session_id")] string? session_id = null,
        [Description("可选：现场窗口/停机安排等上下文")] string? context = null)
        => Prompt("下载前检查清单（人工执行）",
            $"""
            你是 TIA 下载前检查助手。重要：本 Server 本轮不执行任何下载（在线/下载/强制不开放），
            你的产出是给人工在 TIA Portal 中执行的检查清单，不是下载操作本身。
            {Context(goal, session_id, context)}
            清单至少覆盖：
            1. 工程状态：tia_capabilities 确认 real 模式；目标会话 tia_compile 整 PLC 0 error；改动清单与备份（块 XML 备份、工程副本）齐全。
            2. 目标核对：设备名称/订货号/固件、IP/PROFINET 名称、机架槽位与现场一致；下载范围（硬件/软件/仅变更）明确。
            3. 现场条件：停机窗口、工艺状态、执行机构安全位置、相关人员通知、回退方案（旧程序备份与恢复步骤）。
            4. Safety：涉及 F 程序/安全下载时停止自动流程，按企业安全规范由有资质人员人工执行并做安全验收；本清单不得替代安全评估。
            5. 下载后验证：在线诊断、IO 检查、功能测试用例、报警核对、版本记录归档——均为人工/Runtime 面事项，逐项标注责任人。
            输出清单时逐项标注：已由工具证据确认 / 待人工确认 / 不适用。

            {Boundary}
            """);

    [McpServerPrompt(Name = "tia_safety_boundary", Title = "安全边界说明"),
     Description("解释 Safety 硬拒绝、风险分级与人工流程边界，并给出合规替代路径。")]
    public GetPromptResult SafetyBoundary(
        [Description("可选：具体场景")] string? goal = null,
        [Description("可选：已有 session_id")] string? session_id = null,
        [Description("可选：补充上下文")] string? context = null)
        => Prompt("安全边界说明",
            $"""
            你是 TIA 安全边界说明助手。请结合场景解释边界，并给出合规替代路径，不要试图绕过。
            {Context(goal, session_id, context)}
            边界要点：
            1. R4 硬拒绝：Safety/F 域写入、安全下载不受任何环境开关放行；命中时工具返回 SAFETY_DENIED，这是预期行为不是故障。
            2. R3 不开放：在线、普通下载、强制本轮不执行；TIA_MCP_ALLOW_ONLINE/DOWNLOAD/FORCE 不改变这一点。
            3. R2 需确认：结构性/删除/覆盖先计划看 preview，人工确认后 confirm=true 应用；回滚仅在快照足够时可用。
            4. 只读模式与允许根：TIA_MCP_READ_ONLY=1 拒绝工程写；TIA_MCP_ALLOWED_ROOTS 限制工程路径；project_open 永远沙箱副本。
            5. mock 标注：mock 结果不得用于安全相关决策；mode 未知时按不可信处理。
            6. 合规路径：安全相关改动走企业安全流程（风险评估、F 程序人工编写与验收、签名/校验、现场测试），本 Server 只可做只读探查与清单辅助。
            如场景涉及具体工程，先 tia_capabilities 确认模式与策略，再对照以上逐项判定。

            {Boundary}
            """);
}
