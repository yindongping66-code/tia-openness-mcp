# Changelog

## 0.2.0-dev（未发布）

- 新增 Server↔Worker 协议 v2：握手/capabilities、显式 Mock 策略、结构化信封与错误、有界队列、超时未知结果冻结、Worker 崩溃重启、operationId/幂等键/deadline。
- 新增策略层：只读模式、允许根目录、复制/输入大小上限、在线/下载/强制默认关闭、Safety/F 域写入与安全下载硬拒绝。
- 新增 MCP prompts/resources 与工具：capabilities、session list、project context、硬件/网络/工艺对象/驱动/HMI/库清单、通用对象浏览/属性读取、operation plan/apply/status/rollback。
- 硬化 SCL 生成、变量创建、编译目标、会话 ID、沙箱 manifest/TTL、备份哈希校验和多 PLC 歧义处理。
- MockWorker 扩展为富对象图并与真实 Worker 共用协议；所有 Mock 结果显式标注。
- 新增 API 覆盖矩阵、安全模型、内部协议契约和跨平台 Python MCP 协议测试。
- 真实 Worker 仍以 TIA Portal V20 为目标；V21/V21.1 需要独立双宿主适配，本版本不宣称真实支持。

## 0.1.0

- 首个发布：TIA Portal V20 Openness MCP Server，13 个工具，SCL 生成与编译修错闭环，沙箱副本与覆盖备份。
