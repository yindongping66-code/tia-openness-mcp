# TIA Portal V20 Openness MCP

用 MCP（Model Context Protocol）驱动 Siemens TIA Portal V20 的「自动编程」网关：
**LLM 写 SCL → Openness 落盘 → 编译器当裁判 → 工具把编译消息回给模型修**。

GitHub：<https://github.com/yindongping66-code/tia-openness-mcp> ｜ 发布包：[Releases](../../releases/latest)

> 写 SCL / 接模型时的规则与提示词：见 [`docs/SCL编写规范与编译修错提示词.md`](docs/SCL编写规范与编译修错提示词.md)。

## 安装（从 GitHub）

**方式 A：直接下载发布包（推荐，目标机不用编译、不用装 .NET 10）**

1. 到 [Releases](../../releases/latest) 下载 `tia-openness-mcp-v0.1.0-win-x64.zip`（约 36 MB：含 self-contained Server、Openness Worker、MockWorker、脚本与文档）。
2. 解压到任意目录，例如 `C:\Tools\tia-openness-mcp`。
3. 把 `app\` 配进 MCP Host（见下方「接入 MCP Host」）。首次真机运行前先看 `docs/部署与调用说明.md` 2.1 节「Openness 访问授权」。
4. 自检（在解压目录执行）：

```powershell
pwsh -File scripts\openness-whitelist.ps1 -Check   # 检查 Openness 访问白名单
pwsh -File scripts\smoke-mcp.ps1                  # mock 协议冒烟（21 项，不启动 TIA）
pwsh -File scripts\real-block-test.ps1            # 真实 V20 块级闭环（会启动无界面 TIA）
```

**方式 B：克隆源码，自行构建/打包**

```powershell
git clone https://github.com/yindongping66-code/tia-openness-mcp.git
cd tia-openness-mcp
dotnet build TiaOpennessMcp.sln          # 需 .NET 10 SDK（Server）+ .NET 8 SDK（MockWorker）
pwsh -File scripts\smoke-mcp.ps1         # mock 冒烟
pwsh -File scripts\package.ps1           # 打发布包 dist\tia-openness-mcp-v0.1.0-win-x64.zip
```

> 环境要求：Windows x64 + 交互式桌面会话 + TIA Portal V20 + 当前用户在 `Siemens TIA Openness` 组（加组后需注销重登）。详见 [`docs/部署与调用说明.md`](docs/部署与调用说明.md)。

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
│   └─ TiaTools.cs          13 个 MCP 工具（tia_*）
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
    ├─ smoke-mcp.ps1        MCP 协议级冒烟（mock，21 项断言）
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
pwsh -File scripts\package.ps1 -Version 0.1.0
```

产物：`dist\tia-openness-mcp-v0.1.0-win-x64\` 与同名 `.zip`。`app\` 内 Server 为 self-contained win-x64（目标机无需装 .NET 10），同目录带 `TiaMcp.Worker.exe`；包内还有 `mock\`、`scripts\`、`docs\`、`config\mcp-config.example.json`。脚本会自动跑包内 mock 冒烟 + 默认 Worker 发现验证。交给别的 agent 调用见 [`docs/部署与调用说明.md`](docs/部署与调用说明.md)。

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

`env` 两项都可省略（Server 默认拉起同目录 `TiaMcp.Worker.exe`，超时默认 600 秒）。更完整的 Host 配置（Python/Node SDK、原生 JSON-RPC）见 [`docs/部署与调用说明.md`](docs/部署与调用说明.md)。

> 源码调试布局：`command` 指向 `src\TiaMcp.Server\bin\Debug\net10.0\TiaMcp.Server.exe`，`TIA_MCP_WORKER` 指向 `src\TiaMcp.Worker\bin\Debug\net48\TiaMcp.Worker.exe`（需要本机有 .NET 10 运行时，或设 `DOTNET_ROOT`）。把 `TIA_MCP_WORKER` 换成 MockWorker 的 exe 即可在没装 TIA 的环境里联调。

### 环境变量

| 变量 | 作用 | 默认 |
|---|---|---|
| `TIA_MCP_WORKER` | Worker 可执行文件路径（真实或 mock） | Server 同目录 |
| `TIA_MCP_TIMEOUT_SEC` | 单次 Worker 调用超时（TIA 冷启动/编译较慢） | 600 |
| `TIA_MCP_SANDBOX` | `project_open` 副本存放根目录 | `%LOCALAPPDATA%\TiaMcp\sessions` |
| `TIA_OPENNESS_DIR` | Openness DLL 目录（Worker） | `...\Portal V20\PublicAPI\V20` |

## 工具（13 个）

| 工具 | 作用 |
|---|---|
| `tia_env_check` | 环境自检（DLL 版本、用户组、TIA 进程数），不启动 TIA |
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
| `tia_project_save(session_id)` | 保存项目 |
| `tia_project_close(session_id, save=true)` | 关闭项目、释放会话 |

典型闭环（档位 A 单块自动编程）：`env_check → project_create/open → list_blocks + list_tags + list_types（摸清工程上下文）→ generate_from_scl → compile →（把 messages 回给模型改 SCL）→ generate_from_scl(overwrite=true，自动备份旧块) → compile → save/close`。

## Worker 内部 JSON-RPC 方法

`env_check` / `session_list` / `project_create` / `project_open` / `project_info` / `list_blocks` / `list_tags` / `list_types` / `create_tags` / `export_block` / `generate_from_scl` / `compile` / `project_save` / `project_close` / `shutdown`

请求：`{"jsonrpc":"2.0","id":1,"method":"...","params":{...}}`；响应：`{"jsonrpc":"2.0","id":1,"result":{...}}` 或 `{"error":{"code":-32000,"message":"..."}}`。
stdout 只走协议，日志全部 stderr。

## 测试

```powershell
# 1) mock 全链路（无需 TIA）
pwsh -File scripts\smoke-mcp.ps1

# 2) 真实 V20（会启动无界面 TIA，耗时数分钟）
pwsh -File scripts\real-smoke.ps1

# 3) 真实 V20 块级闭环（打开项目1沙箱副本 → list_tags/list_types → 生成块 → 编译 → 覆盖备份 → 坏块编译 → 丢弃副本）
pwsh -File scripts\real-block-test.ps1

# 4) Openness 白名单检查（可选；未授权时真实测试会弹「Openness 访问」，点【全部确定】即可）
pwsh -File scripts\openness-whitelist.ps1 -Check
```

## 安全设计（P0 + 档位 A）

- `project_open` 永远操作**沙箱副本**（`%LOCALAPPDATA%\TiaMcp\sessions\<sid>`），不动源工程。
- `generate_from_scl` 默认**拒绝覆盖**同名块，需显式 `overwrite=true`；覆盖前先把旧块导出 XML 到 `sessions/<sid>/backups\<块名>_<时间戳>.xml`，备份失败则中止覆盖；备份路径在结果 `backups` 中返回。
- 没有任何下载到真实 PLC 的工具（P4 才做，且两段式确认）。
- 同一时间只允许一个 TIA 实例；`shutdown`/退出时自动关闭会话并 `Dispose` TiaPortal。

## V20 API 要点（实测/反射确认）

- `Project.Path` 是 `FileInfo`（取 `.FullName`）。
- 编译入口：`ICompilable.Compile()`。`ICompilable` 继承自 `IEngineeringService`，直接 `item.GetService<ICompilable>()` 即可（不反映射 internal `CompileProvider`）。块级编译服务挂在块自身（`block.GetService<ICompilable>()`，失败时退到 `plc.BlockGroup`）；整 PLC 编译用 `plc.GetService<ICompilable>()`，拿不到再逐块兜底。实测 V20：好块 Success / 0 错 0 警；故意语法错误块 → State=Error、ErrorCount=1、message="Expression expected."。
- SCL 外部源：`plc.ExternalSourceGroup.ExternalSources.CreateFromFile(name, path)` → `GenerateBlocksFromSource()`。
- 编译消息：`CompilerResult.State/ErrorCount/WarningCount/Messages`，消息按状态/路径/描述递归展开（不依赖本地化文案）。

## 后续（未做）

- P1（档位 A 单块自动编程，进行中）：工程上下文只读+变量创建已做（`tia_list_tags` / `tia_list_types` / `tia_create_tags`）、覆盖前块级备份已做；待做：变量表/UDT XML 导入导出、命名规范 Skill、编译修错闭环提示词模板
- P2：覆盖保护增强（审计日志）、增量修改（读现状 → 只改单块）
- P3：PLCSIM Advanced 下载/强制 IO/断言
- P4：真实 PLC 下载门禁（白名单 + 两段式）