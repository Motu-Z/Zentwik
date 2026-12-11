# 交接：Zentwik 旧版仓库继续开发

> 写给接手的 AI。你没有任何上下文，这份文档自包含。读完 §0–§3 再动手，§4 是待办。

## 0. 你在哪

| 项 | 值 |
|---|---|
| 仓库 | `D:\Projects\Zentwik Project\Zentwik` |
| 基线 | 2.6.0-can16，`bc3c59b` 之上两个提交：`ba268bb`（重构）、`01010ef`（拆分） |
| 工作区 | 干净。之前的 46+ 文件改动已提交进 `ba268bb` |
| 工程 | `Zentwik.Core`（逻辑）/ `Zentwik.Worker`（UAC 提权宿主）/ `Zentwik.UI`（WPF）/ `Zentwik.Tests`，一条 `Zentwik.slnx` 编全 |
| 目标框架 | .NET 10 windows，UI 侧开了 AOT + 源生成 JSON |
| 编译 | `dotnet build Zentwik.slnx` —— 当前 0 警告 0 错误 |
| 测试 | `dotnet test Zentwik.Tests` —— 当前 402 例通过 |

**动手前先提交或 stash**。`ba268bb` 之后工作区是干净的，在这上面接着改就行。

`MERGE_PLAN.md` 是这轮改造的设计与决策记录，写得很细（含每处为什么这么改、什么被撤销了），有疑问先查它，比猜快。注意它有历史层，标注「已撤销 / 已作废」的段落不要照做。

## 1. 用户定的规矩（违反会被打回）

1. **以旧版为基础**，保留旧版功能、交互、简洁结构；Next 只作底层能力来源。不许把 Next 的 `src/...` 多层目录、空壳抽象、花哨 UI 搬进来。
2. **不要过度防御**。兜底只在系统边界（P/Invoke、文件 IO、进程枚举、跨进程通信）用，且失败必须让调用方知道。纯内存逻辑不包 try，写盘失败不许吞。
3. **不要写一堆垃圾注释**。只在反直觉处写一行（单位换算、位域、固件怪癖），不复述代码，不写段落式说明。
4. **不要每次全量验证**。改了哪里验哪里 —— 改 Core 逻辑跑相关测试类，改 XAML 只 build。
5. **不要写凑数的冒烟测试**。测的是行为和不变量，不是「方法被调用了」。
6. 账本/缓存只记真正要改的对象，不做全量记录。
7. 轮询频率决定手段等级：每秒走一次的路径不许每次分配大对象、不许 OpenProcess。

## 2. 架构速查

- UI 不碰硬件。`Zentwik.UI` → 命名管道 → `Zentwik.Worker`（提权）→ `Zentwik.Core`。
- 协议版本在 `Zentwik.Core/Ipc/WorkerPipeContract.cs`，**当前 24**。加命令/改载荷必须同步 bump，并补版本历史注释 + 改 `WorkerPipeContractTests` 里的断言。
- **AOT 陷阱**：`IpcJsonContext` / `AppJsonContext` 必须显式 `[JsonSerializable(typeof(T))]` 登记每个载荷类型，漏了不报错，字段静默丢失。新增任何走 JSON 的类型都要登记，并写一条「存盘再换实例重读」的测试兜住。
- 调校分厂商：`IAmdTuningChannel`（RSMU）/ `IIntelTuningChannel`（MSR），`UnsupportedTuningChannels` 给非对应平台兜空实现。两条路不共用会话、不共用数据结构。
- 方案体系：`PlanEntry`（一个类，靠 `Kind` 区分 Tuning / Scheduling / Power 三类内容）+ `PlanService`（`plans.json`）+ `TuningProfile`（`tuning.json`）+ `TuningApplyService.ApplyFromStore()`（开机重下发）。

## 3. 已完成（不要重做）

| 项 | 结果 |
|---|---|
| 卫生清理 | 删 `IntegrationTest.cs` / `LayoutAudit.cs` / UI 冒烟工程 / `PlaceholderView` / `--itest` / `--selftest` / `tools/xamlcheck.py`；`App.xaml.cs` 1,621 → 348 行 |
| 诊断探针 | 删 10 个参数入口与 20 个辅助方法 |
| 截图工具 | 移到 `Zentwik.UI/Dev/`，Release 下 `Compile Remove` |
| 过度防御 | 删 4 处无效 catch，`ScenarioService.Persist` 改为上报失败（原来吞错还返回成功） |
| 进程快照 | 新增 `SystemProcessSnapshot`：一次 `NtQuerySystemInformation` 取代 Toolhelp + 逐进程 `OpenProcess`/`GetProcessTimes`，单帧 ~2 ms → ~0.3 ms |
| 功耗墙 | 旧版用 MP1 命令号走 RSMU 通道，固件拒收（`0x8007054F`）→ 整块删过。本轮按 Next 的 RSMU DPTC 重做，见下 |
| 管道服务拆分 | `01010ef`：3,177 行 → 572（管道循环 + 分派 + `Fail`）+ 10 个 partial（Settings / Plans / Scheduling / Masks / Logs / Process / Scenario / Power / Tuning / Migration）；只挪不改，2608 行非空代码多重集合比对逐行一致，402 例通过 |

**功耗墙现状（代码完成，物理未验证）**：
- `SmuSession.TryReadPowerTable / TrySetPowerLimit / GetFusedLimit`、`SmuReader.ReadPowerLimits / ApplyPowerLimits`、`PowerLimits`（纯逻辑：值域 + 判档）
- 命令：Zen4（`0x19/0x61`）与 Zen5（`0x1A`）走 RSMU：FAST `0x56`、SLOW `0xCB`、TDC `0x57`、EDC `0x58`；熔断值 `0xDC/0xDA/0xDB`
- 单位：四个命令都是「用户单位 × 1000」（mW / mA）
- 读当前：`ioctl_resolve_pm_table` → `ioctl_read_pm_table`，前 3 个 qword = 6 个 float，`[0]` STAPM、`[2]` FAST、`[4]` SLOW
- 传输：读到全 0 或刚写完必须发 `0x03` 再等 20 ms 重读；`0x03` 偶发 1359（已有在途），重发一次
- 互斥：读 PM 表期间持 `Global\Access_PCI`（与 HWiNFO / Ryzen Master 共用），500 ms 超时
- 判档：一致 → `Applied`；变了但不等 → `Diverged`（固件折算）；与写前逐字相同 → `Rejected`；无回读通道 → `Accepted`
- 进方案：`PlanEntry.PowerLimit` / `TuningProfile.PowerLimit` / `SavePlanPayload.PowerLimit`，开机重发；只调功耗墙的方案不会被判成「没有可应用的调校」
- 界面：调校页 AMD 栏内（FMax 面板下方），四个字段，随顶栏「保存并应用」一起下发，无独立按钮
- 测试：`PowerLimitTests` 32 例（换算、越界、判档、空载荷/坏 JSON/逐项失败上报、开机重发、落盘往返）

## 4. 还差什么

### P0　功耗墙真机复测（唯一阻塞项，代码已完但没人验过物理效果）

这台机器是 9955HX（Zen5，Family `0x1A`），支持。但「回读一致」不等于「功耗真变了」—— 上一版就是死在「写入没报错、值不变」上，所以必须外部工具确认。

步骤：
1. 管理员运行 UI（Worker 会 UAC 提权）。
2. 调校页看功耗墙四字段：FAST / SLOW 应读出非 0 当前值，状态行显示「STAPM 参考 xx W（只读）」；TDC / EDC 显示「无回读通道」。
3. 把短时功耗改低 10 W → 顶栏「保存并应用」。
4. 状态行应为「回读一致」或「回读 xx，固件按自身比例折算」。两种都算写入成功。
5. **开 HWiNFO 看 Package Power 上限**（或功率计），确认封装功耗真的被压下去了。
6. 重启，确认开机自动重发（设置里要开「开机应用调校」）。

失败判读：

| 现象 | 含义 | 下一步 |
|---|---|---|
| 状态行含「MP1 邮箱」 | `SupportsPowerLimits` 判 false | 查 `Cpu.FamilyId` / `ModelId` 是否 0x1A / 0x19+0x61 |
| 「解析功耗表地址失败（0x…）」 | `ioctl_resolve_pm_table` 没通 | 查 PawnIO 模块版本是否支持该 ioctl |
| 「功耗表传输失败（0x…）」 | `0x03` 两次都被拒 | 记录错误码，可能是 PCI 互斥被占 |
| 「回读与写前相同，值没有落地」 | 命令被收下但没生效 | 查是否少乘 1000、命令号是否对该型号正确 |
| 界面读不出值但 HWiNFO 能读 | 通道问题 | 先确认 `Global\Access_PCI` 没被别人长期占住 |

测出来的真实回读值、错误码，补进 `MERGE_PLAN.md` §十二。

### P1　Intel 方案保存（旧版确实缺，Next 有对照）

**现状**：`PlanEntry` 只有 `CurveOptimizer` / `FMaxMHz` / `PowerLimit` / `ScheduleRules` / `PowerPolicy`，**没有 Intel 字段**。Intel 走 `query-intel-tuning` / `apply-intel-tuning` 直写，`restore` 只能回到「本次运行首次读到的值」—— 进程一退，基线和方案一起没了。Intel 用户既存不了方案，也没有可回退的前值。

**落点**：
1. `Zentwik.Core/Services/PlanService.cs`：`PlanEntry` 加 Intel 块（电压三平面 + `int[] Ratios`），照 `ClonePowerLimit` 的写法加 `CloneIntel`，补四处映射（默认方案创建、`Apply(PlanKind.Tuning)` 写 `_tuning.Save`、`CaptureCurrent`）。
2. `Zentwik.Core/Helpers/TuningStore.cs`：`TuningProfile` 加同名字段，`ResetToFactory` 里置 null。
3. `Zentwik.Core/Services/TuningApplyService.cs`：加 Intel 应用路径 —— 写前读基线、写后回读、容差比对，`AnythingApplied` 要把 Intel 也算进去（否则「只存了 Intel」的方案会被当成没东西可应用）。
4. `Zentwik.Core/Ipc/PlanPayloads.cs` + `Zentwik.Worker/PipeServerService.cs`（`RunSavePlanAsync` 的 Tuning 分支、`ToPayload`）。
5. 两个 JSON 上下文登记新类型。
6. `Zentwik.UI/ViewModels/ProfileSession.cs`（`PlanItem` 字段、`SaveAsync` 参数、`ApplyPayload`、`DescribePlan`）+ `TuningViewModel.Intel.cs`（方案条接入）+ `TuningView.xaml`（Intel 页显示方案名与生效标记）。
7. 测试：落盘往返、`ApplyFromStore` 只含 Intel 时不判空、写后回读失败要报错。

**验收**：Intel 机上存方案 → 应用 → 回读 → 切方案 → 恢复基线。

### P2　电源方案「恢复默认」（已定：只做 Windows 默认，不做前值账本）

**现状**：`PowerPolicyService` 只有读快照与写入，没有恢复入口；改坏了只能靠控制面板手工调回。

**要做**：

1. `IPowerPolicyApi` 加两个调用：`ReadAcDefaultIndex` / `ReadDcDefaultIndex`（`powrprof.dll` 的 `PowerReadACDefaultIndex` / `PowerReadDCDefaultIndex`，本机已确认有导出）。
2. `PowerPolicyService` 加 `ReadDefaults(Guid scheme)`，返回与快照同形的对象，`Supported` 逐项保留。
3. 写入：恢复就是把读到的默认值原样走现有 `Write*`，**不新增写入通道**。
4. 界面：电源页给一个「恢复默认」，作用于当前选中的方案（与「选谁改谁」一致）。
5. 测试：假 API 驱动 —— 默认值读回、不支持的项跳过且不写 0、目标方案 GUID 正确传递。

**必须踩对的三个点**：

- 默认值 **per-scheme**：必须在目标方案 GUID 上读，不能在活动方案上读（与「选中 ≠ 当前」同一类坑）。
- 只处理用户会改的那 8 项 × AC/DC = 16 个，逐项读，不做全量记录。
- `BoostMode` / `IdleDisable`（有别名）/ 台式机的 DC 项会返回 `ERROR_NOT_SUPPORTED`，账本存「不支持」状态，恢复时**跳过**，绝不写 0。

**不做**：前值账本、撤销上次应用。`powercfg -export` 路线已撤销（非管理员返回 `0x522` 还留 0 字节文件）。

### ~~P3 PipeServerService 拆分~~　已完成（`01010ef`）

已拆成 10 个 partial，见 §3。不要再拆第二次。

### P4　Intel 功耗墙（未拍板，先别动）

Intel 走 PL1/PL2：MSR `0x610`（bit 14:0 PL1、46:32 PL2、时间窗 23:16 / 55:48，单位由 `MSR 0x606` 的 power unit 指数换算），或 MCHBAR `0x59xx` MMIO。

技术上可行：`IntelMsrDevice` 已有通用 `ioctl_read_msr` / `ioctl_write_msr`。但两个实际问题：多数消费级主板 BIOS 会 lock 掉 `0x610`，写完回读不变（与旧版功耗墙一个症状）；只改 `0x610` 不动 MMIO `0x59xx`，部分平台两处值打架。

**旧实现可从本仓库 git 取回**（不用去抄别的项目）：

| commit | 内容 |
|---|---|
| `84bb998` | feat: Intel 平台支持功耗限制（加入） |
| `348712a` | refactor: 移除 AMD 与 Intel 功耗限制（can7，协议升 22）—— AMD 那套走错通道，Intel 被连带删掉，不是因为错 |

`git show 348712a^:Zentwik.Core/Services/IntelTuning.cs`（511 行，常量与编解码齐全）、`Zentwik.Tests/IntelTuningCodecTests.cs`、`Zentwik.Core/Ipc/IntelTuningPayload.cs`。旧实现是「写入 + 回读逐项校验」，没有 `Diverged` 判档，也没有进方案 / 开机重发 —— 抄编码，别抄判档。

**已定口径**：Intel 三个值在 `PlanEntry` 里开独立块，不与 `PowerLimitRequest` 混用；AMD 方案不写 Intel 字段，Intel 方案不写 AMD 字段。

**建议**：等用户明确要做再做，语义按「写 → 回读 → 判 `Rejected` 时明确告诉用户 BIOS 锁了」对齐 AMD 那套。别自作主张开做。

### 可选优化

`ProcessRefresher.Collect()` 每帧给 300 个进程各 `new Entry`（class），1 Hz 下约 300 obj/s。gen0 很便宜，优先级低；真要做就改成 `readonly record struct` 或复用池。别为了这个把 300 个对象塞进账本。

### 等用户拍板（别自己决定）

- **D2 Curve Shaper**：Next 的 CS 在本机被固件门控（`0x84` 返回 `0xFD`，SMU Debug Tool 同样失败），只能读不能写。要不要带「只读展示」？
- **D3 调度漂移**：旧版漂移只记日志不重写，Next 会自动重写回方案值。要哪种？
- **D4 精简边界**：`build/` 下的截图与自检工具是保留还是删？

### 已定（2026-12-12，别再问）

- **P2 恢复语义只做「Windows 默认」**，不做前值账本。读法：`PowerReadACDefaultIndex` / `PowerReadDCDefaultIndex`（本机 `powrprof.dll` 已确认导出），**在目标方案 GUID 上读**，不是活动方案。台式机 DC 项与 `BoostMode` / `IdleDisable`（有别名）会返回不支持，账本要存「不支持」状态，恢复时跳过，不许写 0。
- **平台隔离**：`PlanEntry` 加 `Vendor`，只对 `PlanKind.Tuning` 有意义；`Scheduling` / `Power` 保持跨平台通用。应用 Tuning 前按 `CpuVendorProbe.Detect()` 校验，不匹配报错拒写，不静默跳过。空 `Vendor` = 旧方案，读时按字段推断。
- **Intel 独立块**，AMD / Intel 字段互不写入（见 P4）。
- `.pow` 导入**没做**，也没计划；真要做先解决「导入方案的默认值取不到」（`DefaultPowerSchemeValues` 里没有新 GUID 的项）。

## 5. 坑（已经踩过，别重踩）

1. **MP1 vs RSMU**：`PawnIoDevice` 只走 `ioctl_send_smu_command`（RSMU）。MP1 命令号（`0x4F/0x3E/0x5F`、`0x14/0x15/0x16`）在这个通道上会被当 RSMU 解释，固件拒收且**不报错**。功耗墙上一版就是这么废掉的。
2. **单位**：DPTC 四个命令都要 ×1000。按安培直送 = 把上限写成 1/1000。
3. **PM 表残留**：没传过的表内容解出来是 `1e-23` 这类极小正数，用 `raw > 0` 判断会被骗过，必须用区间（1–1000 W）过滤。
4. **AOT 静默丢字段**：漏登记 `IJsonSerializable` 不报错，存盘后字段消失。测试必须换实例重读才测得出来。
5. **集合属性必须可 set**：`PowerLimitResult.Items` 写成 `{ get; }` 时反序列化后是空集合，测试才暴露。
6. **`powercfg -export` 非管理员返回 `0x522` 并留下 0 字节文件**，只判 `File.Exists` 会把失败当成功。这个功能后来整体撤销了（应用内无法恢复 `.pow`，导入会分配新 GUID），误删防护由删除按钮的二次确认承担。
7. **`Global\Access_PCI` 是共享的**：HWiNFO / Ryzen Master 也持有。500 ms 拿不到就报占用，别死等。
8. **不要为了「保险」加 catch**：用户对过度防御零容忍，改完自己扫一遍有没有「吞掉异常继续跑」的地方。

## 6. 验证口径

| 改了什么 | 验什么 |
|---|---|
| 纯逻辑（`PowerLimits` 之类） | 对应测试类 |
| Core 服务 / IPC | 相关测试类 + 若动了协议，`WorkerPipeContractTests` |
| XAML | 只 `dotnet build`，别跑全量测试 |
| 拆分/移动代码 | 全量测试（这类改动唯一标准就是行为不变） |
| 新增 JSON 载荷 | 必须有一条「存盘 → 换实例重读」的测试 |

UI 侧没有自动化测试（冒烟工程已删），涉及界面的改动要人眼看：8 页能切、托盘在、Worker 能连。

## 7. 别碰

- `.workbuddy-ai/` 目录（工具数据）。
- `Zentwik.UI/Dev/`（截图工具，Release 已排除编译，别删也别加回来）。
- `build/` 下的东西 —— 等 D4 拍板。
- 不要把 `MERGE_PLAN.md` 里标注「已撤销」的方案重新实施（服务化、删除前 `.pow` 备份、独立功耗墙按钮、DPTC 不进方案，都是被明确否掉的）。
