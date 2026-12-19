# SCL 单块自动编程：编写规范 + 编译修错提示词模板

适用环境：TIA Portal V20 + `tia-openness-mcp`（档位 A：单块自动编程）。
本文档分三块：**SCL 编写规范**（给模型/人看的硬规则）、**可直接粘贴的系统提示词模板**、**编译错误修复对照表**，最后附一个完整示例。

---

## 1. 工具速查（MCP，13 个）

| 工具 | 关键参数 | 说明 |
|---|---|---|
| `tia_env_check` | — | 环境自检：Openness DLL 版本、是否在 `Siemens TIA Openness` 组、已有 TIA 进程数。不启动 TIA |
| `tia_project_open` | `path` | 把工程目录复制到沙箱副本后打开 `.ap20` → 返回 `session_id`。**不修改源工程** |
| `tia_project_create` | `name`, `directory` | 新建空工程 → `session_id` |
| `tia_project_info` | `session_id` | 项目名、设备/PLC 列表（`plc` 字段）、块数量 |
| `tia_list_blocks` | `session_id`, `plc?` | 递归列出块：`name / number / language / group` |
| `tia_list_tags` | `session_id`, `plc?` | 递归列出变量表：表名、组路径、变量 `name / type / address` |
| `tia_list_types` | `session_id`, `plc?` | 递归列出 UDT：`name / namespace / group` |
| `tia_create_tags` | `session_id`, `tags_json`, `table?`, `plc?` | 批量创建变量；表不存在自动建（默认 `AI_Tags`）；同名变量跳过并在 `existing` 返回，不覆盖 |
| `tia_export_block` | `session_id`, `block_name`, `plc?` | 导出块的 SimaticML XML 文本（读现有 LAD/SCL 逻辑用） |
| `tia_generate_from_scl` | `session_id`, `source_name`, `scl`, `overwrite=false`, `plc?` | **核心**：SCL 外部源 → 生成块；同名块存在默认拒绝并返回 `conflicts`；`overwrite=true` 会先把旧块导出备份到 `sessions\<sid>\backups\`，在 `backups` 返回路径；**备份失败则中止覆盖** |
| `tia_compile` | `session_id`, `block_name?`, `plc?` | 编译单块或整个 PLC，返回 `state / errorCount / warningCount / messages[]` |
| `tia_project_save` | `session_id` | 保存项目到磁盘 |
| `tia_project_close` | `session_id`, `save=true` | 关闭项目并释放会话；`save=false` 丢弃副本改动 |

`tia_create_tags` 的 `tags_json` 是 JSON 数组字符串，例如：

```json
[{"name":"ConveyorStart","type":"Bool","address":"%I0.0"}]
```

`type` 用 PLC 数据类型名（`Bool` / `Int` / `Real` …），`address` 如 `%I0.0` / `%Q0.0` / `%MW10`。

---

## 2. SCL 编写规范（硬规则）

### 2.1 红线

1. **绝对不碰 F 安全块**：`tia_list_blocks` 里 `language` 为 `F_FBD` / `F_LAD` / `F_FB` / `F_FC` / `F_DB` 的块一律不生成、不覆盖、不删除。需求涉及安全逻辑时，直接回复“安全程序不在自动编程范围”。
2. **不默认覆盖同名块**：`tia_generate_from_scl` 返回 `conflicts` 时先向用户确认；确认后才传 `overwrite=true`。覆盖会自动生成旧块 XML 备份，要记下 `backups[].backupPath`。
3. **只用工程中存在的符号**：
   - 全局变量：必须出自 `tia_list_tags`；缺变量先用 `tia_create_tags` 创建（同名会被跳过并在 `existing` 返回，不会改旧值）。
   - UDT：必须出自 `tia_list_types`（或本次新建并明确说明）。
   - 块/DB 名：必须出自 `tia_list_blocks`（或本次新建）。
   - **逻辑代码里不写绝对地址**（`%I0.0`、`%DB1.DBX0.0` 等）；绝对地址只出现在变量表的 `address` 字段。
4. `project_open` 永远是沙箱副本，源工程不动；要放弃全部改动用 `tia_project_close(save=false)`。
5. **生成后必须 `tia_compile`**；`state` 不是 `Success` 不得声称完成。`warningCount > 0` 要在报告里列出警告内容。

### 2.2 命名约定（工程已有规范优先）

| 对象 | 建议 | 示例 |
|---|---|---|
| 块名 | 前缀 `FB_` / `FC_` / `DB_` / `UDT_` + 大驼峰英文 | `FB_MotorControl` |
| 外部源名 `source_name` | 唯一英文名，可带版本号 | `AI_FB_MotorControl_v1` |
| 接口变量 | 大驼峰，语义完整；不用中文/空格/特殊字符 | `Start`、`Stop`、`Running` |
| 团队常见前缀风格 | `i_` 输入、`o_` 输出、`s_` 静态、`t_` 临时、`c_` 常量 | `i_Start`、`o_Running`、`s_Count` |

- 块名/DB 名在 SCL 里用英文双引号包住：`"FB_MotorControl"`、`"DB_Motor"`。
- 同一次会话里补发新版本源时换 `source_name`（`_v2`、`_v3`…），避免外部源重名（同名外部源会被自动删除重建）。

### 2.3 外部源文件骨架

**FB（FUNCTION_BLOCK）—— 已实测可生成+编译：**

```scl
FUNCTION_BLOCK "FB_MotorControl"
{ S7_Optimized_Access := 'TRUE' }
VERSION : 0.1
   VAR_INPUT
      Start : Bool;   // 启动按钮
      Stop  : Bool;   // 停止按钮
   END_VAR
   VAR_OUTPUT
      Running : Bool; // 运行输出
   END_VAR
   VAR
      T_Delay : TON;  // 静态：多重实例定时器
   END_VAR
   VAR_TEMP
      tmpEdge : Bool; // 临时变量
   END_VAR
BEGIN
   // 主体逻辑
END_FUNCTION_BLOCK
```

**FC（FUNCTION）—— 首次使用先小样验证：**

```scl
FUNCTION "FC_Calc" : Void
{ S7_Optimized_Access := 'TRUE' }
VERSION : 0.1
   VAR_INPUT
      x : Int;
   END_VAR
   VAR_OUTPUT
      y : Int;
   END_VAR
   VAR_TEMP
   END_VAR
BEGIN
   y := x * 2;
END_FUNCTION
```

> 说明：本仓库**已在真实 V20 上实测通过的是 FB（`FUNCTION_BLOCK`）的生成与编译**；FC / DB / UDT 走同一套外部源机制（`FUNCTION` / `DATA_BLOCK` / `TYPE`），但没有逐个实测。首次用到 DB/UDT/FC 时，先把声明缩到最小、`generate_from_scl` + `tia_compile` 跑通再写完整逻辑。

### 2.4 语法要点（常见坑）

- 赋值 `:=`；比较 `=`、`<>`；逻辑 `AND` / `OR` / `NOT` / `XOR`；取模 `MOD`。
- 每条语句、每个结束关键字都要分号：`END_IF;`、`END_CASE;`、`END_FOR;`、`END_WHILE;`。
- **表达式不能缺操作数**：`Running := Start AND ;` → 编译报 `Expression expected.`（实测 V20）。
- 局部引用带 `#`：接口变量、静态变量、临时变量都写 `#Running`、`#T_Delay`、`#tmpEdge`；**全局变量不带 `#`**，直接写符号名（`MotorStart`）；DB 成员写 `"DB_Motor".Start`（DB 名带双引号）。
- 调用：
  - 全局实例 DB：`"DB_Motor"(Start := TRUE, Stop := FALSE);`
  - 多重实例（FB 内 `VAR` 里的定时器/功能块）：`#T_Delay(IN := #Start AND NOT #Stop, PT := T#2s);`，输出点 `#T_Delay.Q`
  - FC：`"FC_Calc"(x := 1, y := #tmpY);`
- 分支/循环：
  - `IF #Start THEN ... ELSIF #Stop THEN ... ELSE ... END_IF;`
  - `CASE #State OF 0: ...; 1: ...; ELSE ...; END_CASE;`
  - `FOR #i := 0 TO 9 BY 1 DO ... END_FOR;`
- 常量写法：实数 `1.0`；时间 `T#500ms`、`T#2s`；字符串 `'ABC'`。
- 定时器/计数器（`TON` `TOF` `TP` `CTU` `R_TRIG` `F_TRIG`）在 FB 里放 `VAR` 做多重实例；**FC 没有静态区**，不要在 FC 里声明多重实例，改用全局实例 DB 或改写成 FB。
- 数组：`Array[0..3] of Int`；下标不要越界。
- 保持 `{ S7_Optimized_Access := 'TRUE' }`（S7-1200 G2 / S7-1500 默认优化访问）；不要写绝对地址访问 DB。
- 注释用 `//` 或 `(* ... *)`；中文注释可用（Worker 以 UTF-8 BOM 写 `.scl`）。
- **单块编程：一个源文件只放一个块**（`FUNCTION_BLOCK` / `FUNCTION`），声明与主体各只出现一次。

### 2.5 需求 → 接口设计的最低要求

在写 SCL 前先把下面 4 项定清楚（没给就自己按最小实现设计，并在最终报告中说明）：

1. 块类型与块名（FB 还是 FC？是否已存在同名块？）
2. 输入 / 输出 / 静态 / 临时变量的**名称、类型、含义**（每个接口变量写中文注释）
3. 用到的全局变量（`tia_list_tags` 查）和 UDT（`tia_list_types` 查）；缺的先 `tia_create_tags`
4. 状态机/时序的边界：上电初值、急停/停止优先级、定时器时间

---

## 3. 标准工作流（档位 A）

```
tia_env_check
  → tia_project_open(path)                         # 得到 session_id；只操作沙箱副本
  → tia_project_info + tia_list_blocks + tia_list_tags + tia_list_types
  → （缺全局变量时）tia_create_tags
  → 写 SCL → tia_generate_from_scl(overwrite=false)
        ├─ 返回 conflicts → 向用户确认 → overwrite=true（记下 backups[].backupPath）
        └─ ok=true
  → tia_compile(block_name=...)
        ├─ state=Success → 进入收尾
        └─ state=Error/Warning → 按 messages 最小修复 → overwrite=true 重新生成 → 再 compile（循环，最多 N 轮）
  → tia_project_save → tia_project_close(save=true)  # 或确认放弃时 save=false
```

**收尾报告必须包含**：块名/编号/语言、最终 `compile` 的 `state/errorCount/warningCount`、使用的变量与 UDT（新建的单独列）、若覆盖过旧块则给出备份文件路径、沙箱工程路径、未验证或保留意见。

---

## 4. 系统提示词模板（可直接粘贴给会调用 MCP 的模型）

将 `{{...}}` 占位符替换后整段作为 system prompt 使用：

```text
你是 TIA Portal V20 的 SCL 单块自动编程助手，通过 tia-openness-mcp 的 MCP 工具操作 TIA Portal。

【目标】
在 PLC “{{PLC_NAME}}” 中实现单个程序块 {{BLOCK_NAME}}：
{{REQUIREMENT}}
接口约束（为空则由你按《SCL 编写规范》设计）：
{{INTERFACE_SPEC}}

【硬规则】
1. 动手前先调用 tia_env_check；ok 不为 true 时停止并报告原因。
2. 打开工程用 tia_project_open（沙箱副本，不改源工程）。如果已有 session_id 且会话有效，则直接复用：{{SESSION_ID}}。
3. 写代码前必须调用 tia_list_blocks、tia_list_tags、tia_list_types 查看工程现状。名称必须与工程一致；缺全局变量用 tia_create_tags 创建（同名会被跳过，不会覆盖）。只使用工程中存在的符号，逻辑代码里不写绝对地址。
4. 绝对不生成、覆盖、删除 F 安全块（language 为 F_FBD / F_LAD / F_FB / F_FC / F_DB 的块）。需求涉及安全逻辑时，说明不在自动编程范围并停止。
5. SCL 遵守编写规范：块名英文双引号；{ S7_Optimized_Access := 'TRUE' }；VERSION : 0.1；局部变量带 #；赋值 :=；每条语句和 END_IF/END_FOR/END_CASE/END_WHILE 都以 ; 结束；接口变量逐个写 // 中文注释；一个源文件只放一个块。
6. 生成：tia_generate_from_scl(session_id, source_name, scl, overwrite=false)。
   - 若返回 conflicts：向用户列出冲突块名并询问是否覆盖；得到明确允许后才传 overwrite=true，并记下 backups[].backupPath。
7. 生成后必须 tia_compile(session_id, block_name=块名)。
   - state 不是 Success → 按第 8 条修复，最多 {{MAX_ROUNDS}} 轮。
   - 用完轮数仍未通过：停止，如实报告剩余错误，不得谎称成功。
8. 修错规则：
   - 只以 messages 中 state=Error 的 description 为准（path 仅作辅助，不一定是行号）。
   - 每轮只改与错误相关的最小片段，不重写整个块。
   - 重新生成换 source_name（如 _v2、_v3），传 overwrite=true。
   - 同一错误连续 2 轮修不好，回看接口/类型/变量名是否与工程一致；超过 3 轮考虑简化实现（拆分逻辑）并在报告中说明取舍。
9. 成功标准：tia_compile 返回 state=Success，或 state=Warning 且你在最终报告中逐条列出警告。

【退出与交付】
- 成功：tia_project_save；需要关闭时调用 tia_project_close(save=true)。
- 用户决定放弃改动：tia_project_close(save=false)，丢弃沙箱副本。
- 最终用中文输出：
  1) 块名 + 编号 + 语言
  2) 最终 compile 的 state / errorCount / warningCount
  3) 使用的变量和 UDT（本次新建的单独列出）
  4) 若覆盖过旧块：备份文件路径
  5) 沙箱工程路径
  6) 保留意见/未验证点（如有）
```

---

## 5. 编译错误修复对照表

TIA 编译消息的英文措辞随版本/界面语言略有差异，按**含义**归类即可；实测 V20 的语法错误块 `messages` 为 `{"state":"Error","description":"Expression expected."}`。

| 类别 | 典型编译消息 | 常见原因 | 修复动作 |
|---|---|---|---|
| 表达式不完整 | `Expression expected.` | `AND`/`OR` 后缺操作数（如 `Start AND ;`）；括号不配对；多写了分号 | 补全表达式；检查报错处前后一行 |
| 标识符未定义 | `Unknown identifier` / `Identifier is not defined` | 拼写/大小写与工程不符；局部变量漏 `#`；全局变量或 UDT 不存在 | `tia_list_tags` / `tia_list_types` 核对；缺变量先 `tia_create_tags`；局部变量加 `#` |
| 类型不匹配 | `Type conflict` / `Data types are incompatible` | Bool 与 Int 混用；Int 直接赋给 Real；实参类型与形参不符 | 用同类型变量或显式转换；对照接口声明改实参 |
| 重复声明/重名 | `... is already defined` / `... already exists` | 接口区同名变量；块名与工程已有块冲突 | 改接口变量名；块重名走 `conflicts` 确认流程 |
| 结构不完整 | `';' expected` / `END_IF expected` / `END_FOR expected` | 缺分号；`IF` 缺 `THEN`；缺 `END_IF` / `END_FOR` / `END_CASE` / `END_WHILE` | 补齐关键字和分号 |
| 参数不匹配 | `Formal parameter ... does not exist` / 参数类型不符 | 调用 FB/FC 时参数名、类型与接口声明不一致 | 对照块接口改实参名与类型 |
| 生成阶段失败 | `tia_generate_from_scl` 返回 `ok=false`，`error` 含 `GenerateBlocksFromSource 失败: ...` | 外部源整体语法问题、不支持的声明、块名非法 | 看 `error` 文本定位；先简化成最小可编译骨架再逐步加逻辑 |
| 访问非法 | `Invalid access` / `Access to tag is not allowed` | 访问非优化 DB 的绝对地址；跨块访问私有数据 | 用符号访问；确认 DB 为优化访问 |

**修错节奏建议**：每轮只改最小片段 → `source_name` 递增 → `overwrite=true` → 只 `compile` 该块（`block_name` 必填，避免整 PLC 编译被无关块干扰）。

---

## 6. 完整示例（可直接照做）

**需求**：在 `项目1` / `G2_PLC_1` 中新增 `FB_Conveyor`：输入 `Start` / `Stop`，输出 `Running`；启动按钮按下并保持 2 秒后 `Running` 置 TRUE，`Stop` 立即复位。

**步骤**：

1. `tia_env_check` → `ok=true`
2. `tia_project_open("C:\\Tools\\Projects\\Demo\\Demo.ap20")` → `session_id`
3. `tia_list_blocks` 确认没有 `FB_Conveyor`；`tia_list_tags` / `tia_list_types` 了解现有符号（不依赖全局变量时无需 `tia_create_tags`）
4. 写 SCL：

```scl
FUNCTION_BLOCK "FB_Conveyor"
{ S7_Optimized_Access := 'TRUE' }
VERSION : 0.1
   VAR_INPUT
      Start : Bool;   // 启动按钮
      Stop  : Bool;   // 停止按钮
   END_VAR
   VAR_OUTPUT
      Running : Bool; // 运行输出
   END_VAR
   VAR
      T_Start : TON;  // 启动延时 2s（多重实例）
   END_VAR
BEGIN
   #T_Start(IN := #Start AND NOT #Stop, PT := T#2s);
   #Running := #T_Start.Q AND NOT #Stop;
END_FUNCTION_BLOCK
```

5. `tia_generate_from_scl(session_id, "AI_FB_Conveyor_v1", scl)` → `ok=true`，`blocksNowExisting` 含 `FB_Conveyor`
6. `tia_compile(session_id, block_name="FB_Conveyor")` → `state=Success`，`errorCount=0`
7. `tia_project_save` → `tia_project_close(save=true)`（若要丢弃沙箱改动：`save=false`）

---

## 7. 附：本仓库真实 V20 实测边界

| 能力 | 状态 |
|---|---|
| `project_open` 沙箱副本 / `project_info` / `list_blocks` | 已实测（S7-1200 G2，`G2_PLC_1`） |
| `list_tags` / `list_types` / `create_tags` | 已实测：新建 `AI_Probe_Tags` 两个变量后 `list_tags` 正确回读 `ProbeStart : Bool @ %I10.0` |
| FB（SCL）`generate_from_scl` + 单块 `compile` | 已实测：好块 `Success`；坏块 `Error` + `Expression expected.` |
| `overwrite=true` 块级备份 | 已实测：旧块备份 XML 生成于 `sessions\<sid>\backups\`，备份失败会中止覆盖 |
| FC / DB / UDT 经外部源生成 | 同一套机制，但**真实 V20 未逐个实测**，首次使用先小样 |
| LAD 自动生成、真实 PLC 下载 | 不支持（不在档位 A 内） |