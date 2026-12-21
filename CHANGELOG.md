# Changelog

## 0.2.0-dev（未发布）

- 新增 Server↔Worker 协议 v2：握手/capabilities、显式 Mock 策略、结构化信封与错误、有界队列、超时未知结果冻结、Worker 崩溃重启、operationId/幂等键/deadline。
- 新增策略层：只读模式、允许根目录、复制/输入大小上限、在线/下载/强制默认关闭、Safety/F 域写入与安全下载硬拒绝。
- 新增 MCP prompts/resources 与工具：capabilities、session list、project context、硬件/网络/工艺对象/驱动/HMI/库清单、通用对象浏览/属性读取、operation plan/apply/status/rollback。
- 硬化 SCL 生成、变量创建、编译目标、会话 ID、沙箱 manifest/TTL、备份哈希校验和多 PLC 歧义处理。
- MockWorker 扩展为富对象图并与真实 Worker 共用协议；所有 Mock 结果显式标注。
- 新增 API 覆盖矩阵、安全模型、内部协议契约和跨平台 Python MCP 协议测试。
- 真实 Worker 仍以 TIA Portal V20 为目标；V21/V21.1 需要独立双宿主适配，本版本不宣称真实支持。
- 真机验证修复（2026-12-21，TIA Portal V20）：新增 `tia_hardware_catalog_find` 硬件目录检索与 curated `connect_technology_object_drive`（AxisHardwareConnectionProvider 关联 TO 与驱动报文）；修复子网 `Create(type,name)`、工艺对象组合定位与 `TO_PositioningAxis`/`System.Version` 转换、块导入目标解析、模块/报文子模块插入（含 CanPlugNew 诊断与父项定位）、节点连接与 IP 设置、IO 系统创建/连接的真实对象解析。Mock 同步更新。
- V20 真机验证通过（2026-12-21）：三轴 V90 工程全流程 41 步完成——硬件创建（1511-1 PN、3× V90 PN GSD、KTP700、16DI/16DO）、子网/节点/IP、IO 系统、3 个 TO_PositioningAxis V8.0、报文 102 子模块插入（驱动项 pos2）与 TO–驱动关联、IO 变量表、9 个 LAD 块 SimaticML 导入、编译 0 错误 1 警告（工艺报警文本列表缺失），工程保存关闭。未下载/在线/强制。
- 仍为缺口：V90 GSD 无报文 105（当前报文 102 仅为明确标注的可编译替代，105 需 Startdrive 路线或用户改规格）；TO 机械/回零/软限位等参数未逐项设置；HMI 画面/变量未生成（仅设备与规格）；PROFINET 设备名、IRT/4ms 未设置。

## 0.1.0

- 首个发布：TIA Portal V20 Openness MCP Server，13 个工具，SCL 生成与编译修错闭环，沙箱副本与覆盖备份。
