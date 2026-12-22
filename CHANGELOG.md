# Changelog

## 0.2.0-dev（未发布）

- 本地化：移除 HTTP 传输/远程模式，仓库只保留本地 agent 以 stdio 直接接入的完整博图 MCP（31 个工具）；README 补 Claude Code / Codex 本地配置示例。

- 新增 Server↔Worker 协议 v2：握手/capabilities、显式 Mock 策略、结构化信封与错误、有界队列、超时未知结果冻结、Worker 崩溃重启、operationId/幂等键/deadline。
- 新增策略层：只读模式、允许根目录、复制/输入大小上限、在线/下载/强制默认关闭、Safety/F 域写入与安全下载硬拒绝。
- 新增 MCP prompts/resources 与工具：capabilities、session list、project context、硬件/网络/工艺对象/驱动/HMI/库清单、通用对象浏览/属性读取、operation plan/apply/status/rollback。
- 硬化 SCL 生成、变量创建、编译目标、会话 ID、沙箱 manifest/TTL、备份哈希校验和多 PLC 歧义处理。
- MockWorker 扩展为富对象图并与真实 Worker 共用协议；所有 Mock 结果显式标注。
- 新增 API 覆盖矩阵、安全模型、内部协议契约和跨平台 Python MCP 协议测试。
- 真实 Worker 仍以 TIA Portal V20 为目标；V21/V21.1 需要独立双宿主适配，本版本不宣称真实支持。
- 真机验证修复（2026-12-21，TIA Portal V20）：新增 `tia_hardware_catalog_find` 硬件目录检索与 curated `connect_technology_object_drive`（AxisHardwareConnectionProvider 关联 TO 与驱动报文）；修复子网 `Create(type,name)`、工艺对象组合定位与 `TO_PositioningAxis`/`System.Version` 转换、块导入目标解析、模块/报文子模块插入（含 CanPlugNew 诊断与父项定位）、节点连接与 IP 设置、IO 系统创建/连接的真实对象解析。Mock 同步更新。
- V20 真机验证通过（2026-12-21）：三轴 V90 工程全流程 41 步完成——硬件创建（1511-1 PN、3× V90 PN GSD、KTP700、16DI/16DO）、子网/节点/IP、IO 系统、3 个 TO_PositioningAxis V8.0、报文 102 子模块插入（驱动项 pos2）与 TO–驱动关联、IO 变量表、9 个 LAD 块 SimaticML 导入、编译 0 错误 1 警告（工艺报警文本列表缺失），工程保存关闭。未下载/在线/强制。
- 新增 TO 参数与 PROFINET/IRT 精选路径：只读 `tia_probe_to_network` 枚举 TO 参数与网络属性；curated `set_to_parameters`（含 PlcTag 型硬限位/回零开关地址）与 `set_profinet_names_irt`（Node `PnDeviceName`、IoConnector `RtClass`、发送周期、等时同步、拓扑、MC_Servo `Factor`），逐项读回校验，失败逐项报告。Mock 同步更新。
- V20 真机验证通过（2026-12-21，报文 105）：2025 版 V90 GSD（`SINAMICS_V90-20250306`）含 `IDS_TEL105` 子模块；三轴工程全流程 46 步完成——报文 105 插入与 TO 关联、TO 参数（机械/动态/软限位/硬限位/回零）、PROFINET 设备名、IRT 4ms/等时同步/拓扑、9 个 LAD 块导入，编译 0 错误 1 警告（工艺报警文本列表缺失），未下载/在线/强制。
- 仍为缺口：HMI 画面/变量未生成（仅设备与规格）；在线/下载/强制、Safety、V21/V21.1、PLCSIM/Test Suite 未启用或未验证。

## 0.1.0

- 首个发布：TIA Portal V20 Openness MCP Server，13 个工具，SCL 生成与编译修错闭环，沙箱副本与覆盖备份。
