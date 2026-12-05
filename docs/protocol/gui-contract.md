# GUI 客户端协议契约（v2）

**用途**：Flutter 客户端（`src/Zentwik.Gui`）对接现有服务的唯一依据。
**来源**：`src/Zentwik.Contracts/Protocol.cs`、`Dtos.cs`、`ClientSession.DispatchAsync`，并用真实管道请求核对过响应（2026-11-28）。
**原则**：客户端不得猜测字段。本文件没写的字段，就是不存在的字段；要新增能力只改后端，不在客户端臆造。

---

## 1. 传输层

| 项 | 值 |
|---|---|
| 管道名 | `\\.\pipe\zentwik-service` |
| 模式 | 字节模式、双工、单连接多路复用（响应与事件共用一条流） |
| 帧格式 | 4 字节**小端** `int32` 长度 + UTF-8 JSON 正文 |
| 单帧上限 | 4 MiB（`4 * 1024 * 1024`） |
| 协议版本 | `v = 2`，字段名固定为 `v` |

### 1.1 请求

```json
{"v":2,"id":1,"op":"service.status"}
{"v":2,"id":2,"op":"telemetry.subscribe","payload":{"intervalMs":1000,"sensorIntervalMs":2000}}
```

- `id`：非 0 整数，由客户端自增；响应原样带回，用来配对。
- `payload`：无参 op 直接省略该字段（不是 `null`）。
- `v` 不匹配时服务端返回 `protocol.version_mismatch` 并关闭连接。

### 1.2 响应

```json
{"v":2,"id":1,"op":"service.status","ok":true,"data":{...},"isEvent":false}
{"v":2,"id":9,"op":"plans.apply","ok":false,"error":"plan.not_found","detail":"...","isEvent":false}
```

- `data` 为 null 时**整个字段被省略**（`JsonIgnoreCondition.WhenWritingNull`），Dart 侧一律按可空处理。
- **`isEvent` 是服务端计算属性，每个响应都带**。客户端应忽略它，事件帧用 `id == 0` 判定。
- 失败只有 `ok`、`error`、`detail` 三个字段可用，`data` 不出现。

### 1.3 事件帧

```json
{"v":2,"id":0,"op":"telemetry.sample","ok":true,"data":{...},"isEvent":true}
```

`id` 恒为 0。当前只有 `telemetry.sample` 一种事件。

### 1.4 序列化口径（踩过的坑）

| 现象 | 说明 |
|---|---|
| 枚举是**数字** | `ledger.list` 的 `status`、`plans` 的 `kind` 与 `lastApply.state` 都是 `0..4`，不是字符串。映射见 §5 |
| 时间戳带偏移 | `DateTimeOffset` 形如 `2026-11-27T17:44:34.816571+00:00`；解析用保留偏移的类型，不要当成 UTC 强转 |
| 中文是 `\uXXXX` | 标准 JSON 转义，`jsonDecode` 自动还原，不需要额外处理 |
| 空字符串 ≠ 缺字段 | `detail: ""` 与字段缺失含义不同：前者是"确定没有说明" |

---

## 2. op 总表（57 个）

阶段口径：**S0** 壳层与协议层 / **S1** 只读页 / **S2** 写操作页 / **S3** 场景与运维。

| op | 请求 payload | 响应 data | 阶段 |
|---|---|---|---|
| `service.ping` | — | 无（`data` 缺失） | S0 |
| `service.status` | — | `ServiceStatusDto` | S0 |
| `capabilities.list` | — | `CapabilityDto[]` | S0 |
| `telemetry.subscribe` | `{"intervalMs":1000,"sensorIntervalMs":2000}` | `SubscriptionAck` | S0 |
| `telemetry.unsubscribe` | — | 无 | S0 |
| `plans.list` | — | `Plan[]`（完整对象，非摘要） | S2 |
| `plans.get` | `{"id":"..."}` | `Plan` | S2 |
| `plans.save` | `Plan`（完整对象） | `Plan`（保存后，含新 `revision`） | S2 |
| `plans.delete` | `{"id":"..."}` | `bool` | S2 |
| `plans.apply` | `{"id":"...","allowRaise":false}` | `PlanApplyResultDto` | S2 |
| `plans.revert` | `{"id":"..."}` | `PlanApplyResultDto`（`state:"reverted"`） | S2 |
| `scenes.list` | — | `SceneSummaryDto[]` | S3 |
| `scenes.get` | `{"id":"..."}` | `Scene` | S3 |
| `scenes.save` | `Scene` | `Scene` | S3 |
| `scenes.delete` | `{"id":"..."}` | `bool` | S3 |
| `scenes.activate` | `{"id":"..."}` | `SceneActivationDto` | S3 |
| `scenes.deactivate` | — | `SceneActivationDto` | S3 |
| `scenes.enabled.set` | `{"enabled":false}` | `bool` | S3 |
| `ledger.list` | — | `LedgerEntry[]` | S1 |
| `ledger.release` | `{"id":"<target>"}` | `bool` | S2 |
| `power.scheme.list` | — | `PowerSchemeDto[]` | S2 |
| `power.scheme.create` | `{"template":"<guid>","name":"..."}` | `PowerSchemeDto` | S2 |
| `power.scheme.rename` | `{"guid":"<guid>","name":"..."}` | `PowerSchemeDto` | S2 |
| `power.scheme.delete` | `{"guid":"<guid>","noBackup":false}` | `PowerSchemeDeleteResultDto` | S2 |
| `power.scheme.activate` | `{"guid":"<guid>"}` | `PowerSchemeDto` | S2 |
| `power.scheme.backup` | `{"guid":"<guid>"}` | `PowerSchemeBackupDto` | S2 |
| `power.scheme.backups` | — | `PowerSchemeBackupDto[]` | S2 |
| `power.scheme.restore` | `{"backup":"<id 或路径>"}` | `PowerSchemeRestoreResultDto` | S2 |
| `power.policy.read` | — | `PowerPolicyDto` | S1 |
| `power.policy.apply` | `{"changes":[{"item":"epp","value":40,"ac":true,"dc":false}]}` | `PowerPolicyApplyDto` | S2 |
| `settings.get` | — | `SettingsDto` | S0 |
| `settings.set` | `SettingsPatch`（只发改动字段） | `SettingsDto`（生效后全量） | S1 |
| `masks.list` | — | `CpuMaskDto[]` | S1 |
| `masks.save` | `{"id":null,"name":"...","mask":"0x...","type":"affinityMask"}` | `CpuMaskDto[]`（保存后全表） | S2 |
| `masks.delete` | `{"id":"..."}` | `CpuMaskDto[]`（剩余全表） | S2 |
| `boot.guard.status` | — | `BootGuardStatusDto` | S1 |
| `tuning.apply` | — | `BootGuardStatusDto` | S2 |
| `legacy.import` | `{"directory":"...","dryRun":false}` | `LegacyImportResultDto` | S2 |
| `process.list` | `{"selectedPid":1234}`（可缺省） | `ProcessEntryDto[]` | S1 |
| `process.apply` | `{"pid":1234,"cpuMask":"0x...","priority":"High","cpuSets":"..."}` | `ProcessApplyResultDto` | S2 |
| `hardware.tuning.read` | — | `TuningSnapshotDto` | S1 |
| `hardware.tuning.intel` | — | `IntelTuningSnapshotDto` | S1 |
| `hardware.tuning.reset` | — | `ResetTuningResultDto` | S2 |
| `hardware.cs.probe` | — | `CurveShaperDto` | S1 |
| `hardware.fmax.range` | — | `FMaxRangeDto` | S1 |
| `hardware.co.write` | `{"cores":[{"core":0,"offset":-25}]}` | `CoWriteResultDto` | S2 |
| `hardware.fmax.write` | `{"mhz":5400}` | `FMaxWriteResultDto` | S2 |
| `hardware.intel.write` | `{"voltageOffsetMillivolts":-50,"turboRatio1Core":54,"turboRatio8Cores":50}` | `IntelWriteResultDto` | S2 |
| `hardware.oc.probe` | — | `OcProbeDto` | S1 |
| `hardware.oc.write` | `{"pbo":true,"gfx":false,"fastWatts":120,"slowWatts":90,"tdcAmps":0,"edcAmps":0}` | `OcWriteResultDto` | S2 |
| `hardware.power.limit.read` | — | `PowerLimitStateDto` | S1 |
| `hardware.power.limit.apply` | `{"fastWatts":120,"slowWatts":90,"tdcAmps":null,"edcAmps":null,"allowRaise":false}` | `PowerLimitApplyDto` | S2 |
| `hardware.power.limit.baseline` | `{"tdcAmps":105,"edcAmps":140}` | `PowerLimitStateDto` | S2 |
| `state.reset` | — | `bool` | S2 |
| `diagnostics.doctor` | — | `DoctorDto` | S1 |
| `diagnostics.log` | `{"limit":200,"level":"warn"}` | `LogEntryDto[]` | S1 |
| `diagnostics.log.export` | `{"path":"C:////...","limit":5000,"level":null}` | `LogExportResultDto` | S1 |

`scenes.enabled.set` 关闭时会先回退当前活动场景再改开关：客户端不要自己再发一次 `scenes.deactivate`。

`hardware.tuning.reset` 只清零 CO；FMax 没有「恢复默认」的固件消息，因此只还原账本记录的前值，还原不了就在 `details` 里如实说明，不谎称已清。

---

## 3. DTO 字段（照抄，不要改写命名）

### 3.1 ServiceStatusDto

```json
{"version":"0.1.0","protocolVersion":2,"machineName":"MOTUIC-LAPTOP","elevated":true,
 "runningAsService":true,"simulated":false,"processorCount":32,"physicalCoreCount":16,
 "processorGroups":1,"startedAt":"2026-11-27T23:49:47.7340302+08:00","uptimeSeconds":6879,
 "dataDirectory":"C:\\ProgramData\\Zentwik","planCount":0,"sceneCount":0,"ledgerEntryCount":2}
```

`activeSceneId` 仅在存在活动场景时出现。

### 3.2 CapabilityDto

```json
{"id":"hardware.amd.smu","state":"running","detail":"SMU 0x04621A00，16 个物理核 / 32 线程。…","requires":[]}
```

- `state` 是**字符串**（与上文的账本枚举不同），取值见 §5。
- `detail` 是给用户看的中文句子，可能为空串或缺失。

可选功能不再是「模块」：硬件功耗墙由 `SettingsDto.powerLimitsEnabled` 表达，场景总开关由 `SettingsDto.scenesEnabled` 表达。原先的 `modules.*` 三个 op 与 `ModuleDto` 已删除，客户端改走 `settings.get` / `settings.set`。

### 3.3 TelemetryDto（`telemetry.sample` 事件）

```json
{"timestamp":"2026-11-27T17:44:34.816571+00:00","cpuTotalPercent":9.616295594504974,
 "memoryTotalBytes":33485860864,"memoryAvailableBytes":19368648704,"processCount":354,
 "processorCount":32,"temperatureCelsius":73.75,"packagePowerWatts":33.74272290087188,
 "coreClocks":[{"ccd":0,"core":0,"megahertz":310}],
 "processorUtilization":[9.23076923076923,23.076923076923077,0]}
```

| 字段 | 口径 |
|---|---|
| `cpuTotalPercent` | 全系统 CPU 占用率，0–100 |
| `memoryTotalBytes` / `MemoryAvailableBytes` | 字节。**可用**不等于空闲，不要用 `total - available` 当"已用"以外的含义 |
| `processCount` | 比任务管理器口径更接近真实（含受保护/跨会话进程），不要与 `Win32_Process` 数量对比后判为错误 |
| `temperatureCelsius` | 可缺失。缺失 = 读不到，**不是 0** |
| `packagePowerWatts` | 可缺失，同上 |
| `sensorDetail` | 传感器失败原因，正常时不出现 |
| `coreClocks` | 物理核的平均频率；**睡眠核不出现**，缺失不等于 0 MHz |
| `processorUtilization` | 逐**逻辑**处理器占用率，索引是操作系统处理器序号，**与 `coreClocks.core` 不是同一编号体系**，不要混用 |

### 3.4 LedgerEntry

```json
{"target":"cpu.co.0","planId":"gaming","previousValue":"0","desiredValue":"-25",
 "actualValue":"-25","source":"plan:gaming","status":0,
 "updatedAt":"2026-11-26T14:56:37.2378083+00:00","restorable":true,"drifted":false}
```

- `source` 标明这条写入来自谁：`plan:<id>`、`scene:<id>`、`scene-exit:<id>`、`ui:direct`。账本按「最后一次写入生效」记录，**没有** `owner` 与 `priority`，客户端不要再按来源做仲裁。
- `drifted` 由服务端算好（`desiredValue != actualValue`），客户端直接展示「当前读取值与方案值不一致」，不要自己比字符串。
- `restorable` 为假表示这条写入没有可靠的回退依据（例如用户在界面上直写），`ledger.release` 是唯一的处理方式。

### 3.5 SubscriptionAck

```json
{"intervalMs":1000,"sensorIntervalMs":2000}
```

`telemetry.history` 与 `HistoryDto` 已删除：历史缓冲只在订阅期间有意义，客户端要曲线就自己留。

### 3.6 SettingsDto / SettingsPatch

```json
{"language":"zh-CN","theme":"dark","accent":"blue","uiScale":1.0,
 "monitorIntervalMs":1000,"sensorIntervalMs":1000,
 "autoApplyTuning":true,"smartAntiBrick":true,"smartHibernateAware":true,
 "watchProcesses":true,"powerLimitsEnabled":false,"scenesEnabled":true,
 "startup":"ServiceTray","closeBehavior":"Tray","toastDurationSeconds":3,
 "errorBubble":true,"notifyOnTraySuccess":false,"showHintText":true}
```

`settings.set` 只发改动字段（`SettingsPatch` 全字段可空），响应返回生效后的**全量**。

`powerLimitsEnabled` 与 `scenesEnabled` 是功能开关：前者决定 `hardware.power.limit.*` 是否可用，后者决定场景是否自动评估。通过 `settings.set` 把 `scenesEnabled` 置假时，服务端同样会回退活动场景。

### 3.7 方案与场景

`Plan` 是抽象基类，序列化后按 `kind` 区分子类（`kind` 为数字，见 §5）：

| kind | 类型 | 专有字段 |
|---|---|---|
| 0 | `CpuTuningPlan` | `platformId`、`defaultOffset`、`ccdOffsets`、`cores[]`（`coreIndex`/`ccdIndex`/`auto`/`offset`/`maxFrequencyMhz`）、`fMaxLimitMhz`、`intelVoltageOffsetMillivolts` |
| 1 | `PowerPlan` | `baseSchemeGuid`、`settings[]`（`settingId`/`subGroupId`/`acValue`/`dcValue`） |
| 2 | `SchedulingPlan` | `rules[]`（`processMatch`/`cpuMask`/`priority`/`cpuSets`/`enforce`） |

公共字段：`id`、`name`、`revision`、`createdAt`、`updatedAt`、`lastApply`（`state`/`appliedAt`/`persistsAcrossReboot`/`outcome`）、`kind`。

`Scene`：`id`、`name`、`priority`、`enabled`、`triggers[]`（`kind`/`argument`）、`actions[]`（`planId`）、`exitActions[]`（`planId`）、`restoreOnExit`、`lastActivatedAt`、`lastOutcome`。
触发 `kind` 取值：`manual` / `process` / `processExited` / `powerSource`（`argument` 为 `ac`/`dc` 或进程名）。

`actions` 是进入方案，`exitActions` 是退出方案：场景不再生效时先回退本场景的写入，再应用退出方案。同一方案不能同时出现在两者里（`scene.invalid`）。

### 3.8 电源策略

```json
{"activeScheme":"381b4222-f694-41f0-9685-ff5bb260df2e","activeSchemeName":"平衡",
 "items":[{"item":"epp","acSupported":true,"ac":40,"dcSupported":false,"dcError":"电池能效偏好（EPP）读取失败：…"}]}
```

`items` 固定 8 项，顺序为 `epp`、`boostMode`、`maxProcessorState`、`minProcessorState`、`coolingPolicy`、`coreParkingMin`、`idleDisable`、`aspm`。

- `acSupported` / `dcSupported` 为假时对应值是 `null`，原因在 `acError` / `dcError`。台式机没有电池，DC 侧整列为「读不到」是正常状态，**不要**显示成故障。
- `idleDisable` 沿用系统语义：`1` = 禁用空闲（关 C-State），`0` = 允许空闲。客户端不要取反。
- 写请求 `{"changes":[{"item":"epp","value":40,"ac":true,"dc":false}]}`：`ac`/`dc` 至少一个为真，值越界或项名未知时整条请求被拒绝（`power.policy_invalid` / `power.policy_unknown_item`），不会半份生效。
- 响应 `PowerPolicyApplyDto`：`writes[]`（`item`/`side`/`success`/`value`/`error`）、`reactivated`、`reactivateError`。`reactivated` 为假表示值已写进方案但没生效 —— 这是「重启后生效」，不是「写入失败」，提示措辞要分开。

允许范围（服务端本地校验，越界不发生系统调用）：`epp` 0–100、`boostMode` 0–4、`maxProcessorState` 50–100、`minProcessorState` 0–100、`coolingPolicy` 0–1、`coreParkingMin` 0–100、`idleDisable` 0–1、`aspm` 0–2。

---

## 4. 错误码（33 个，全部字符串）

```
protocol.version_mismatch  protocol.malformed  request.unknown_operation  request.payload_invalid
request.unauthorized  service.internal
plan.not_found  plan.invalid  scene.not_found  scene.invalid  ledger.entry_missing
hardware.unavailable  hardware.write_failed  hardware.verify_failed
power.scheme_not_found  power.scheme_builtin  power.scheme_name_conflict  power.scheme_create_failed
power.scheme_delete_failed  power.scheme_backup_failed  power.scheme_backup_not_found  power.scheme_restore_failed
power.scheme_activate_failed
power.limit_rejected  power.limit_raise_confirm  power.limit_invalid  power.limit_unsupported
power.policy_unknown_item  power.policy_invalid
process.stale
```

客户端处理原则：

- **不重试写操作**（`hardware.write_failed` / `hardware.verify_failed` 重试只会重复写硬件）
- `request.unauthorized`：提示需要以管理员运行，不自行提权
- `hardware.unavailable`：可能是驱动缺失、权限不足或设置开关未打开；先看 `diagnostics.doctor`，不要自动重试
- `power.limit_raise_confirm`：需要用户在界面上确认后带 `allowRaise:true` 重发，不要静默重试
- `process.stale`：目标进程已退出或 PID 被复用，提示用户重新选择进程

---

## 5. 枚举映射

| 类型 | 值 |
|---|---|
| `LedgerEntry.status` | `0` Applied / `1` Reverted / `2` Failed / `3` Skipped / `4` Unknown |
| `Plan.kind` | `0` CpuTuning / `1` Power / `2` Scheduling |
| `lastApply.state` | `0` NotApplied / `1` Applied / `2` Partial / `3` Failed |
| `CapabilityDto.state`（字符串） | `unavailable` / `installed` / `enabled` / `loaded` / `running` / `degraded` / `failed` |

`unknown`（`status=4`）**不得**显示为成功或失败，它是"写了但读不回来"。

---

## 6. 订阅节奏（客户端必须照此实现）

1. `telemetry.subscribe` 的 `intervalMs` 会被服务端夹到 `500..5000`，`sensorIntervalMs` 夹到 `0`（关闭传感器）或 `500..30000`。
2. **一律使用 ack 返回的生效值**算超时；用请求值会在被抬到下限时误报超时。
3. 传感器字段（温度/功耗/逐核频率）按 `sensorIntervalMs` 更新，中间帧沿用上一次读数；`processorUtilization` 与 `cpuTotalPercent` 每拍都新。
4. 无订阅者时后端完全不采样——客户端退出前必须 `unsubscribe` 或断开连接。
5. 服务端不保存历史：要曲线就在客户端自己留窗口，`telemetry.history` 已删除。

---

## 7. 客户端硬约束

- **仅 Windows**：后端是 Windows 服务（LocalSystem），管道与 `PawnIO` 都是 Windows 专有。
- 连接方身份：服务接受 SYSTEM 或当前登录用户；客户端不需要提权即可读，写操作由服务端判断。
- 一帧 4 MiB 上限：`plans.list` / `ledger.list` 在极端配置下可能逼近上限，客户端不要对单帧做「越大越好」的假设。
- 客户端**不允许**直接读写 `state.json`：唯一写入方是服务，绕过它会导致账本与磁盘不一致。

---

## 8. 本文件未覆盖的部分

- 功耗墙四态文案与 `PowerLimitApplyDto.note` 的展示口径 → 见 `docs/protocol/telemetry.md`
- `hardware.tuning.read` 返回的 `TuningSnapshotDto` 只含 CO 分核偏移；FMax 走 `plans.save` 的 `fMaxLimitMhz` 或 `hardware.fmax.write`
- `power.policy.*` 的 8 个设置项 GUID 与允许范围的出处 → 见 `src/Zentwik.Core/Power/PowerPolicyService.cs` 顶部注释
