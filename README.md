# TIA Portal Openness MCP（v0.2.0）
[![M8ven Score](https://m8ven.ai/badge/mcp/yindongping66-code-tia-openness-mcp-x2ed32?v=e4ccc6e1baee77269a69e358b0be017a)](https://m8ven.ai/mcp/yindongping66-code-tia-openness-mcp-x2ed32?s=readme)
本地 agent 直接用的 Siemens TIA Portal MCP：agent 在装有博图的同一台 Windows 电脑上以 stdio 子进程拉起本 Server，驱动 TIA Portal 工程自动化：**提示词规划 → 工程上下文 → 硬件/网络/工艺对象/PLC/HMI 组态 → SCL 生成 → 编译回错 → 计划确认与回滚**。

> **本地使用**：本仓库只提供本地 stdio MCP（Claude Code / Codex / Cursor 等本地 agent 直接接入），不包含 HTTP 远程服务、常驻服务或远程控制电脑的功能。
>
> **状态诚实声明**：v0.2.0-dev 真实 Worker 仍以 TIA Portal **V20** 为目标；V21/V21.1 是模块化程序集架构断点，需要独立双宿主适配，本分支不宣称 V21 真实支持。覆盖范围见 [`docs/API覆盖矩阵.md`](docs/API覆盖矩阵.md)，安全边界见 [`docs/安全模型.md`](docs/安全模型.md)。Mock 结果全程标注，不能当作真实 TIA 证据。

GitHub：<https://github.com/yindongping66-code/tia-openness-mcp> ｜ 发布包：[Releases](../../releases/latest)

> 写 SCL / 接模型时的规则与提示词：见 [`docs/SCL编写规范与编译修错提示词.md`](docs/SCL编写规范与编译修错提示词.md)。

## 一键安装（推荐）

前提：Windows x64、交互式桌面会话、已安装 **TIA Portal V20**、当前用户在 `Siemens TIA Openness` 组（加组后需注销重登）。在 PowerShell 里执行一条命令（免管理员，装到 `%LOCALAPPDATA%\tia-openness-mcp`，自动检测博图/Openness 并注册到 Claude Code / Codex）：

```powershell
irm https://raw.githubusercontent.com/yindongping66-code/tia-openness-mcp/main/install.ps1 | iex
```

脚本优先下载 Release 预编译包（Server/MockWorker 自包含 + 预编译 Worker，不含 Siemens 程序集），下不到则自动源码构建。首次真机运行会弹「Openness 访问」确认，点【全部确定】。卸载：删除 `%LOCALAPPDATA%\tia-openness-mcp` 并从 agent 配置删除 `tia` 一节。

## 安装（从 GitHub）

**方式 A：直接下载发布包（目标机不用编译、不用装 .NET 10）**

1. 到 [Releases](../../releases/latest) 下载 `tia-openness-mcp-v0.2.0-win-x64.zip`（含 self-contained Server、Openness Worker、MockWorker、脚本与文档）。
2. 解压到任意目录，例如 `C:\Tools\tia-openness-mcp`。
3. 把 `app\` 配进 MCP Host（见下方「接入 MCP Host」）。首次真机运行前先看 `docs/部署与调用说明.md` 2.1 节「Openness 访问授权」。
4. 自检（在解压目录执行）：

```powershell
pwsh -File scripts\openness-whitelist.ps1 -Check   # 检查 Openness 访问白名单
pwsh -File scripts\smoke-mcp.ps1                  # mock 协议冒烟（不启动 TIA）
pwsh -File scripts\real-block-test.ps1            # 真实 V20 块级闭环（会启动无界面 TIA）
```

**方式 B：克隆源码，自行构建/打包**

```powershell
git clone https://github.com/yindongping66-code/tia-openness-mcp.git
cd tia-openness-mcp
dotnet build TiaOpennessMcp.sln          # 需 .NET 10 SDK（Server）+ .NET 8 SDK（MockWorker）
pwsh -File scripts\smoke-mcp.ps1         # mock 冒烟
pwsh -File scripts\package.ps1           # 打发布包 dist\tia-openness-mcp-v0.2.0-win-x64.zip
```

> 环境要求：Windows x64 + 交互式桌面会话 + TIA Portal V20 + 当前用户在 `Siemens TIA Openness` 组（加组后需注销重登）。详见 [`docs/部署与调用说明.md`](docs/部署与调用说明.md)。

## v0.2 新增能力

- **协议与策略**：Worker 握手/capabilities、显式 Mock 策略、结构化信封/错误、有界队列、超时未知结果冻结、Worker 崩溃重启、只读模式、允许根目录、大小上限、在线/下载/强制默认关闭、Safety/F 硬拒绝。
- **工程上下文**：`tia_capabilities`、`tia_session_list`、`tia_project_context`，以及硬件、网络、工艺对象、驱动、HMI、库清单工具。
- **受控通用层**：`tia_object_browse/get`、`tia_attribute_get`、`tia_operation_plan/apply/status/rollback`。属性写与方法调用只能经白名单计划、哈希、过期与确认门禁。
- **Prompts/Resources**：规划、块编程、工程修改、硬件设计、工艺对象、HMI、仿真测试、下载清单、安全边界提示词；capabilities/policy/SCL 规则/安全边界资源。
- **硬化**：128 位 session ID、沙箱 manifest/TTL、`source_name` 路径遍历修复、SCL 声明失败关闭、备份 SHA256 校验、变量批量预校验、多 PLC 歧义报错、编译精确目标范围。

## 架构（双进程）

```
MCP Host（Claude Desktop / Cursor / 自研 Agent）
   │  MCP over stdio
   ▼
TiaMcp.Server（net10.0）── WorkerClient（逐行 JSON-RPC 2.0）
   │
   ▼
TiaMcp.Worker（net48 / x64，引用 Portal V20 的 Siemens.Engineering.dll）
   ├─ TiaPortal(WithoutUserInterface) 懒加载，单实例
   ├─ Project / PlcSoftware / PlcBlock 对象模型操作
   ├─ 外部源 SCL → GenerateBlocksFromSource
   └─ 编译 → 结构化编译消息
```

- **为什么要拆两个进程**：V20 的 Openness DLL 是 .NET Framework 4.8（x64）且与 TIA 大版本严格绑定；MCP C# SDK 2.x 需要 .NET 10。拆开后 Server 可单独测试（`MockWorker` 不需要 TIA），TIA 崩溃也隔离在 Worker 里。
- **TiaPortal 实例懒加载、全进程唯一**，所有请求在 Worker 内串行处理（TIA Openness 本就要求串行）。
- **会话（sessionId）**：`project_create` 新建项目 / `project_open` 把工程复制到沙箱副本再打开（不改源工程）并返回 sessionId。

## 目录

```
tia-openness-mcp/
├─ src/TiaMcp.Server/       MCP Server（net10.0）
│   ├─ Program.cs           stdio host + 日志强制 stderr
│   ├─ WorkerClient.cs      Worker 子进程管理 + JSON-RPC + 超时
│   ├─ TiaTools.cs          31 个 MCP 工具（tia_*）
│   ├─ TiaPrompts.cs        9 个 prompts
│   └─ TiaResources.cs      capabilities/policy/SCL/safety/session resources
├─ src/TiaMcp.Worker/       Openness Worker（net48 / x64）
│   ├─ Program.cs           stdio JSON-RPC 循环 + AssemblyResolve
│   └─ WorkerHost.cs        全部 TIA 操作实现
├─ mock/TiaMcp.MockWorker/  同协议的假 Worker（不启动 TIA）
├─ docs/
│   ├─ SCL编写规范与编译修错提示词.md   档位 A 的 SCL 规范 + 系统提示词模板 + 编译错误对照表
│   └─ 部署与调用说明.md              发布包结构、MCP Host 配置（Claude Desktop/Cursor/Python/Node/原生 JSON-RPC）、环境变量、排错
├─ config/
│   └─ mcp-config.example.json      MCP Host 配置样例（mcpServers 结构）
└─ scripts/
    ├─ package.ps1          打包发布：publish Server(self-contained) + Worker + Mock + docs → dist\*.zip
    ├─ smoke-mcp.ps1        MCP 协议级冒烟（mock）
    ├─ real-smoke.ps1       真实 V20 Worker 冒烟（env_check → create → info → save → close）
    ├─ real-block-test.ps1  真实 V20 块级闭环（open 沙箱副本 → tags/types → SCL 生成 → 编译 → 覆盖备份 → 坏块 → 丢弃副本）
    └─ openness-whitelist.ps1  TIA V20 Openness 访问白名单管理（-Check / 管理员写入 / -Remove）
```

## 构建

```powershell
# 需要 .NET 10 SDK（Server）与 .NET 8 SDK（MockWorker）；Windows + PowerShell 7
dotnet build TiaOpennessMcp.sln
```

产物：
- `src\TiaMcp.Server\bin\Debug\net10.0\TiaMcp.Server.exe`
- `src\TiaMcp.Worker\bin\Debug\net48\TiaMcp.Worker.exe`
- `mock\TiaMcp.MockWorker\bin\Debug\net8.0\TiaMcp.MockWorker.exe`

## 打包发布

```powershell
pwsh -File scripts\package.ps1 -Version 0.2.0-dev
```

产物：`dist\tia-openness-mcp-v0.2.0-dev-win-x64\` 与同名 `.zip`。`app\` 内 Server 为 self-contained win-x64（目标机无需装 .NET 10），同目录带 `TiaMcp.Worker.exe`；包内还有 `mock\`、`scripts\`、`docs\`、`config\mcp-config.example.json`。脚本会自动跑包内 mock 冒烟 + 默认 Worker 发现验证。交给别的 agent 调用见 [`docs/部署与调用说明.md`](docs/部署与调用说明.md)。

> **首次真机运行要过一次 Openness 授权**：TIA V20 对没见过的 exe（按 完整路径 + 修改时间(UTC) + SHA256 判定）会弹模态框「Openness 访问 (0033:000666)」，点【全部确定】即写入白名单并永久记住；无人点击时 `project_open`/`project_create` 会一直挂起直到超时。无人值守部署先以管理员运行 `scripts\openness-whitelist.ps1` 预授权，`-Check` 可只检查不写。重新编译或换目录后需重新授权。

## 环境前提

| 项 | 要求 |
|---|---|
| 操作系统 | Windows x64，有交互式桌面会话（Openness 不能跑在 Session 0 / Windows 服务里） |
| TIA Portal V20 + Openness DLL | `C:\Program Files\Siemens\Automation\Portal V20\PublicAPI\V20\Siemens.Engineering.dll`（20.0.0.0）；非默认安装路径设 `TIA_OPENNESS_DIR` |
| 用户组 | 当前用户需在 `Siemens TIA Openness` 组，**改完要注销/重启** |
| Openness 访问授权 | 每个新 Worker exe 首次运行要在桌面弹窗点【全部确定】，或管理员跑 `scripts\openness-whitelist.ps1` 预写白名单 |
| .NET Framework 4.8 | Worker 运行库（Windows 自带/系统组件） |
| .NET 10 runtime | 仅源码运行/构建 Server 时需要；**发布包里的 Server 是 self-contained，不需要装** |
| PLCSIM V20 / PLCSIM Advanced 7.0 | 可选，后续 P3 仿真验证用 |

## 接入 MCP Host

推荐直接用发布包（`app\` 目录拷到目标机即可），配置示例（Claude Desktop / Cursor 的 `mcpServers` 结构）：

```json
{
  "mcpServers": {
    "tia-portal-v20": {
      "command": "C:\\Tools\\tia-openness-mcp\\app\\TiaMcp.Server.exe",
      "args": [],
      "env": {
        "TIA_MCP_WORKER": "C:\\Tools\\tia-openness-mcp\\app\\TiaMcp.Worker.exe",
        "TIA_MCP_TIMEOUT_SEC": "600"
      }
    }
  }
}
```

Claude Code（项目根目录 `.mcp.json`，结构同上）或命令行：

```powershell
claude mcp add tia-portal-v20 -- C:\Tools\tia-openness-mcp\app\TiaMcp.Server.exe
```

Codex（`~/.codex/config.toml`）：

```toml
[mcp_servers.tia-portal-v20]
command = 'C:\Tools\tia-openness-mcp\app\TiaMcp.Server.exe'
args = []
env = { TIA_MCP_WORKER = 'C:\Tools\tia-openness-mcp\app\TiaMcp.Worker.exe', TIA_MCP_TIMEOUT_SEC = '600' }
```

`env` 两项都可省略（Server 默认拉起同目录 `TiaMcp.Worker.exe`，超时默认 600 秒）。更完整的 Host 配置（Python/Node SDK、原生 JSON-RPC）见 [`docs/部署与调用说明.md`](docs/部署与调用说明.md)。

> 源码调试布局：`command` 指向 `src\TiaMcp.Server\bin\Debug\net10.0\TiaMcp.Server.exe`，`TIA_MCP_WORKER` 指向 `src\TiaMcp.Worker\bin\Debug\net48\TiaMcp.Worker.exe`（需要本机有 .NET 10 运行时，或设 `DOTNET_ROOT`）。把 `TIA_MCP_WORKER` 换成 MockWorker 的 exe 即可在没装 TIA 的环境里联调。

### 环境变量

| 变量 | 作用 | 默认 |
|---|---|---|
| `TIA_MCP_WORKER` | Worker 可执行文件路径（真实或 mock） | Server 同目录真实 Worker；不静默回退 Mock |
| `TIA_MCP_ALLOW_MOCK` | 是否允许默认发现 MockWorker | `0` |
| `TIA_MCP_READ_ONLY` | 只读模式，拒绝工程写与计划应用 | `0` |
| `TIA_MCP_ALLOWED_ROOTS` | 允许项目根目录（`;` 分隔） | 空（不限制） |
| `TIA_MCP_MAX_PROJECT_COPY_MB` / `TIA_MCP_MAX_INPUT_KB` | 沙箱复制 / 单次文本输入上限 | `2048` / `1024` |
| `TIA_MCP_ALLOW_ONLINE` / `TIA_MCP_ALLOW_DOWNLOAD` / `TIA_MCP_ALLOW_FORCE` | 在线/下载/强制开关；本轮真实执行仍不开放，Safety 下载硬拒绝 | `0` |
| `TIA_MCP_TIMEOUT_SEC` | 单次 Worker 调用超时（TIA 冷启动/编译较慢） | 600 |
| `TIA_MCP_SANDBOX` | `project_open` 副本存放根目录 | `%LOCALAPPDATA%\TiaMcp\sessions` |
| `TIA_OPENNESS_DIR` | Openness DLL 目录（Worker） | `...\Portal V20\PublicAPI\V20` |

## 工具（31 个）

| 工具 | 作用 |
|---|---|
| `tia_env_check` | 环境自检（DLL 版本、用户组、TIA 进程数），不启动 TIA |
| `tia_capabilities` | Server/Worker 模式、协议、TIA 版本目标、领域、策略与支持边界 |
| `tia_session_list` | 会话状态、TTL、源/沙箱路径与 mock 标记 |
| `tia_project_context` | 项目摘要与硬件/PLC/块/标签/类型/工艺/HMI/库索引（分页/限量） |
| `tia_list_hardware` / `tia_list_networks` / `tia_list_technology_objects` / `tia_list_drives` / `tia_list_hmi` / `tia_list_libraries` | 领域清单与对象路径 |
| `tia_object_browse` / `tia_object_get` / `tia_attribute_get` | 受控通用 Openness 对象浏览与属性读取 |
| `tia_operation_plan` / `tia_operation_apply` / `tia_operation_status` / `tia_operation_rollback` | 白名单属性/方法/精选领域操作的计划、确认应用、状态与回滚 |
| `tia_project_create(name, directory)` | 新建 V20 项目 → sessionId（首次会启动 TIA，1–3 分钟） |
| `tia_project_open(path)` | 复制工程到沙箱后打开 `.ap20` → sessionId |
| `tia_project_info(session_id)` | 项目名/版本/设备与 PLC 列表/块数量 |
| `tia_list_blocks(session_id, plc?)` | 递归列出块（名/编号/语言/分组） |
| `tia_list_tags(session_id, plc?)` | 递归列出变量表：表名/组路径/变量（名/数据类型/地址） |
| `tia_list_types(session_id, plc?)` | 递归列出用户数据类型 UDT：名/命名空间/组路径 |
| `tia_create_tags(session_id, tags_json, table?, plc?)` | 批量创建变量（表不存在自动建，默认 `AI_Tags`）；同名变量跳过并在 `existing` 返回，不覆盖 |
| `tia_export_block(session_id, block_name, plc?)` | 导出块 SimaticML XML（读现有逻辑） |
| `tia_generate_from_scl(session_id, source_name, scl, overwrite=false, plc?)` | **核心**：SCL 外部源 → 生成块；默认拒绝覆盖同名块并返回 `conflicts`；`overwrite=true` 时先把旧块导出 XML 备份到 `sessions/<sid>/backups/` 并在 `backups` 中返回路径，备份失败则中止覆盖 |
| `tia_compile(session_id, block_name?, plc?)` | 编译（整 PLC 或单块）→ state/errorCount/messages |
| `tia_hardware_catalog_find(query, limit?)` | 按订货号/名称查硬件目录，返回 TypeIdentifier |
| `tia_probe_to_network(session_id)` | 只读探测 TO 参数路径/当前值与网络接口、IoSystem、节点、IoConnector、MC_Servo 属性 |
| `tia_project_save(session_id)` | 保存项目 |
| `tia_project_close(session_id, save=true)` | 关闭项目、释放会话 |

典型闭环（档位 A 单块自动编程）：`env_check → project_create/open → list_blocks + list_tags + list_types（摸清工程上下文）→ generate_from_scl → compile →（把 messages 回给模型改 SCL）→ generate_from_scl(overwrite=true，自动备份旧块) → compile → save/close`。

## Worker 内部 JSON-RPC 方法

`handshake` / `capabilities` / `env_check` / `session_list` / `project_create` / `project_open` / `project_info` / `project_context` / `list_blocks` / `list_tags` / `list_types` / `list_hardware` / `list_networks` / `list_technology_objects` / `list_drives` / `list_hmi` / `list_libraries` / `create_tags` / `export_block` / `generate_from_scl` / `compile` / `project_save` / `project_close` / `object_browse` / `object_get` / `attribute_get` / `operation_plan` / `operation_apply` / `operation_status` / `operation_rollback` / `shutdown`（见 `docs/内部协议-v0.2.md`）

请求：`{"jsonrpc":"2.0","id":1,"method":"...","params":{...}}`；响应：`{"jsonrpc":"2.0","id":1,"result":{...}}` 或 `{"error":{"code":-32000,"message":"..."}}`。
stdout 只走协议，日志全部 stderr。

## 测试

```powershell
# 1) mock 全链路（无需 TIA；跨平台协议测试）
python tests/test_mcp_protocol.py
TIA_MCP_TEST_READ_ONLY=1 python tests/test_mcp_protocol.py  # PowerShell: $env:TIA_MCP_TEST_READ_ONLY=1
pwsh -File scripts\smoke-mcp.ps1

# 2) 真实 V20（会启动无界面 TIA，耗时数分钟）
pwsh -File scripts\real-smoke.ps1

# 3) 真实 V20 块级闭环（打开项目1沙箱副本 → list_tags/list_types → 生成块 → 编译 → 覆盖备份 → 坏块编译 → 丢弃副本）
pwsh -File scripts\real-block-test.ps1

# 4) Openness 白名单检查（可选；未授权时真实测试会弹「Openness 访问」，点【全部确定】即可）
pwsh -File scripts\openness-whitelist.ps1 -Check
```

## 安全设计（v0.2）

- `project_open` 永远操作**沙箱副本**（`%LOCALAPPDATA%\TiaMcp\sessions\<sid>`），不动源工程。
- `generate_from_scl` 默认**拒绝覆盖**同名块，需显式 `overwrite=true`；覆盖前先把旧块导出 XML 到 `sessions/<sid>/backups\<块名>_<时间戳>.xml`，备份失败则中止覆盖；备份路径在结果 `backups` 中返回。
- 没有真实在线/下载/强制执行工具；开关默认关闭且本轮不放行。Safety/F 域写入与安全下载硬拒绝。详见 `docs/安全模型.md`。
- 同一时间只允许一个 TIA 实例；`shutdown`/退出时自动关闭会话并 `Dispose` TiaPortal。

## V20 API 要点（实测/反射确认）

- `Project.Path` 是 `FileInfo`（取 `.FullName`）。
- 编译入口：`ICompilable.Compile()`。`ICompilable` 继承自 `IEngineeringService`，直接 `item.GetService<ICompilable>()` 即可（不反映射 internal `CompileProvider`）。块级编译服务挂在块自身（`block.GetService<ICompilable>()`，失败时退到 `plc.BlockGroup`）；整 PLC 编译用 `plc.GetService<ICompilable>()`，拿不到再逐块兜底。实测 V20：好块 Success / 0 错 0 警；故意语法错误块 → State=Error、ErrorCount=1、message="Expression expected."。
- SCL 外部源：`plc.ExternalSourceGroup.ExternalSources.CreateFromFile(name, path)` → `GenerateBlocksFromSource()`。
- 编译消息：`CompilerResult.State/ErrorCount/WarningCount/Messages`，消息按状态/路径/描述递归展开（不依赖本地化文案）。

## 后续（未做/需真机验证）

- Windows + TIA V20 真机矩阵：核心路径已于 2026-12-21 验证（三轴 V90 工程：硬件/网络/IO 系统/3 个定位轴 TO/2025 版 GSD 报文 105 插入与 TO 关联/TO 参数/PROFINET 设备名/IRT 4ms 与拓扑/9 个 LAD 块导入/46 步编译 0 错误，见 `docs/API覆盖矩阵.md` 真机验证记录）；其余仍待验证：库实例化、HMI 画面生成、通用层成员白名单全集、F 对象识别、大工程性能与崩溃恢复。
- V21/V21.1 独立 Worker 宿主与双版本测试矩阵；不得混用模块化程序集，不得复制/再分发 Siemens 程序集。
- PLCSIM Advanced / Test Suite 仿真测试适配器。
- 在线只读比较/上传与非安全下载门禁（目标白名单 + 两段式确认）；Safety 下载保持人工流程。
- VCI/Git、CAx/AML、Multiuser、SiVArc、Startdrive 深度精选工具按覆盖矩阵逐项真机验证后开放。
