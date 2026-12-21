# API 覆盖矩阵（v0.2.0-dev）

> 状态口径：**真实 Worker** = V20 Worker 中有实现路径（核心路径已于 2026-12-21 在 Windows + TIA V20 真机验证，见下「真机验证记录」；未列入记录的能力仍需逐项真机验证）；**Mock** = MockWorker 可模拟并已标注 mock；**计划/通用层** = 只能经 plan/apply 白名单通用层尝试，目标对象/成员不存在时返回结构化 `UNSUPPORTED`；**未实现** = 本轮没有执行路径；**官方不支持/硬拒绝** = Siemens 官方 API 不支持或本项目安全策略禁止。
>
> 本项目不宣称“所有 Siemens API 已完成”。可辩护边界是：指定版本 TIA Portal 工程自动化，以 TIA Portal Openness 为核心；相邻适配器与运行时 API 分开列示。V20 Update 7 与 V21.1 在 2026-12-20 均为 actively supported；V21/V21.1 是模块化程序集 + .NET Framework 4.8 的架构断点，双版本支持需要双适配器/双宿主。本轮真实 Worker 目标是 V20，V21/V21.1 仅做探测与架构预留。

## 核心工程面（TIA Portal Openness）

| 能力 | 官方 API | MCP 入口 | v0.2 状态 | 风险/备注 |
|---|---|---|---|---|
| 项目创建/打开/保存/关闭 | ProjectComposition/Project | `tia_project_create/open/info/context/save/close` | 真实 Worker + Mock | R1；open 只操作沙箱副本 |
| 项目归档/恢复/另存/升级打开 | Project Archive/Retrieve/SaveAs/OpenWithUpgrade | 通用层计划 | 计划/通用层，未做精选工具 | R2；需真机验证 |
| 会话/能力/策略 | 本项目协议 | `tia_capabilities/session_list/env_check` | 真实 Worker + Mock | R0；mock 全程标注 |
| 硬件目录检索 | `TiaPortal.HardwareCatalog.Find`（V18+ 只读） | `tia_list_hardware`、通用层 | 计划/通用层 | R0；无公开 API 安装任意 GSD/GSDML/HSP |
| 创建设备 | `DeviceComposition.CreateWithItem/Create` | `tia_operation_plan(kind=curated,domain=hardware,action=create_device)` | 计划/通用层 + Mock | R2；TypeIdentifier 必须来自本机目录 |
| 插拔模块/子模块 | `DeviceItem.PlugNew/Delete` | curated `plug_module/delete_item` | 计划/通用层 + Mock | R2；删除需确认 |
| 设备/模块参数 | 动态属性 Get/SetAttribute(s) | `tia_object_browse/get`、`tia_attribute_get`、attribute plan | 真实 Worker 反射 + Mock | R0/R1-R2；属性覆盖随设备/固件变化 |
| 子网/节点/IP/设备名 | Subnet/Node/动态属性 | `tia_list_networks`、curated network | 清单真实/反射；写为计划/通用层 + Mock | R1-R2；下载后有现场影响 |
| IO 系统 | `IoController.CreateIoSystem`、`IoConnector.ConnectToIoSystem` | curated `create_io_system/connect_io` | 计划/通用层 + Mock | R2；双方须同子网 |
| 端口拓扑/MRP/同步域/传输区 | NetworkPort/MrpDomain/SyncDomain/TransferArea | 通用层 | 计划/通用层 | R2；需按设备真机验证 |
| PLC 块清单/导出 | SW.Blocks、SimaticML XML | `tia_list_blocks/export_block` | 真实 Worker + Mock | R0 |
| SCL 外部源生成块/UDT | PlcExternalSource.GenerateBlocksFromSource | `tia_generate_from_scl` | 真实 Worker + Mock | R1/R2；覆盖需备份校验，Safety 硬拒绝 |
| 标签/常量/UDT | SW.Tags/SW.Types | `tia_list_tags/types/create_tags` | 真实 Worker + Mock | R1；批量预校验 |
| 软件单元 | PlcUnitProvider/PlcUnit | 通用层 | 计划/通用层 | R1-R2 |
| LAD/FBD/GRAPH 细粒度编辑 | SimaticML XML / SIMATIC SD 文本往返 | import/export 通用层 | 计划/通用层 | 非逐网络对象 API；往返保真需验证 |
| 工艺对象清单 | TechnologicalObjectGroup/TechnologicalInstanceDB | `tia_list_technology_objects` | 真实 Worker 反射 + Mock | R0 |
| 工艺对象创建/删除 | `TechnologicalInstanceDB.Create(name,type,version)`/Delete | curated technology | 计划/通用层 + Mock | R2；仅官方类型/版本组合 |
| 工艺对象参数/互连 | 动态属性、专用互连服务 | attribute/method plan | 计划/通用层 + Mock | R2；复杂向导参数建议模板克隆+属性微调+编译 |
| 驱动清单 | DeviceItem/DriveObjectContainer 等 | `tia_list_drives` | 真实 Worker 反射 + Mock | R0 |
| Startdrive 组态/报文/参数 | Startdrive Openness、TelegramComposition、参数白名单 | curated drive/通用层 | 计划/通用层 + Mock | 离线 R2；在线写参数 R3 默认关 |
| HMI 清单 | Classic HmiTarget / Unified HmiSoftware | `tia_list_hmi` | 真实 Worker 反射 + Mock | R0；两套对象模型不混同 |
| HMI 画面/标签/脚本 | Hmi/Unified Openness、XML/SD/YAML | curated hmi/通用层 | 计划/通用层 + Mock | R1-R2；对象矩阵受版本限制 |
| 库/主副本/类型 | Library、MasterCopy、LibraryTypeVersion、CreateFrom | `tia_list_libraries`、curated library | 清单真实/反射；实例化计划/通用层 + Mock | R1-R2 |
| 编译 | ICompilable.Compile/CompilerResult | `tia_compile` | 真实 Worker + Mock | R0-R1；精确目标范围，多 PLC 不猜 |
| 在线比较/快照/站上传 | OnlineProvider/InterfaceSnapshot/StationUpload | 无精选执行工具 | 未实现真实执行 | R2；默认关，需单独门禁与真机验证 |
| 非安全下载 | DownloadProvider.Download | 无执行工具 | 未实现真实执行 | R3；默认关，未来需白名单+两段确认 |
| Safety 组态/编译/签名读取 | Safety Openness/GlobalSettings | 只读清单/通用层只读 | 部分只读 | R4；写入硬拒绝 |
| Safety 下载 | 官方不支持经 Openness 下载到设备 | 无 | 官方不支持/硬拒绝 | 必须人工在 TIA Portal 完成 |
| 在线强制/变量修改 | GUI/运行时能力 | 无 | 硬拒绝/未实现 | 不包装成工程修改 |

## 相邻适配器（可选，未在本轮做成真实执行）

| 适配器 | 官方定位 | v0.2 状态 |
|---|---|---|
| Add-In bridge | TIA GUI 内入口，仍调用 Openness | 未实现；V21 Add-In 需重构 |
| VCI / Git 工作区 | Workspace 同步 XML/SCL/SIMATIC SD | 通用层计划预留；未做精选真实工具 |
| Test Suite Advanced | 风格检查、应用/系统测试 | 未实现；需许可证与 PLCSIM 版本匹配 |
| PLCSIM Advanced API | 虚拟 CPU 实例与 I/O | 未实现；与真实下载严格隔离命名 |
| CAx/AML、EPLAN | 硬件 AML 导入导出 | import/export 计划预留；标准 CAx 不覆盖 Drives 等对象 |
| Multiuser/Project Server/Teamcenter | 协作与库/项目管理 | 未实现 |
| SiVArc | 规则生成 HMI | 未实现；需许可证 |
| TIA Scripting Python | Openness 封装脚本 | 不作核心后端；可作可选适配器 |

## 运行时/通信 API（与工程自动化隔离）

OPC UA、S7 PUT/GET、CPU Web API、WinCC Unified Runtime ODK/OpenPipe/GraphQL、PROFIdrive、SNMP、MQTT 等只适合独立的默认只读诊断扩展（`runtime_*` 前缀、凭据与审计隔离）。本轮未实现运行时写入、Method Call、控制字、配方下载、报警确认或安全功能操作。

## 版本与分发边界

- 真实 Worker：V20、.NET Framework 4.8/x64、引用本机 `Siemens.Engineering.dll`，Copy Local 关闭；不复制或再分发 Siemens 程序集。
- V21/V21.1：模块化程序集位于 `PublicAPI\V21\net48\` / `PublicAPI\V21.1\net48\`，需要独立 Worker 宿主与真机矩阵；本轮只探测/报告，不宣称支持。
- Mock 成功不证明真实 TIA 行为；未列入下方真机验证记录的真实 Worker 能力，仍必须在 Windows + TIA V20 上逐项验证。

## 真机验证记录（2026-12-21，TIA Portal V20）

三轴 V90 工程全流程 46 步完成，编译 0 错误 1 警告（工艺报警文本列表缺失），未下载/在线/强制。已验证：项目创建/保存/关闭；硬件目录检索与设备创建（S7-1511-1 PN FW V4.0、3× SINAMICS V90 PN GSD、KTP700 Basic PN、16DI/16DO）；模块插入；子网创建、节点连接与 IP 设置；IO 系统创建与驱动连接；3 个 `TO_PositioningAxis` V8.0 创建；2025 版 GSD（`SINAMICS_V90-20250306`）报文 105（`IDS_TEL105`）子模块插入驱动项并经 `AxisHardwareConnectionProvider` 与 TO 关联；`tia_probe_to_network` 只读枚举与 `set_to_parameters` 逐项写入 TO 参数（机械/动态/软限位/硬限位与回零开关 PlcTag 地址）；`set_profinet_names_irt` 写入 PROFINET 设备名（Node `PnDeviceName`）、IRT 4ms 发送周期/等时同步/IoConnector `RtClass`/端口拓扑/MC_Servo `Factor`；IO 变量表创建；9 个 LAD 块 SimaticML XML 导入；整机编译。

未验证/缺口：HMI 画面与变量未生成；在线/下载/强制、Safety、V21/V21.1、PLCSIM/Test Suite 均未启用或未验证；其他设备/固件/目录组合下的 TO 参数与 IRT 路径仍需逐项真机验证。
