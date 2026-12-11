# 以旧版为基线的合并清单

- 基线：旧版 `Zentwik` 2.6.0-can16（`bc3c59b`，WPF + Worker 双进程，Apache-2.0）
- 来源：`D:\Projects\Zentwik Next`（2026-12-05 快照，`Contracts/Platform/Core/Service/Cli/Desktop` 六层）
- 依据：两仓库源码逐一对照 + 研究仓库 `project/MIGRATION_MATRIX.md`、`project/KNOWN_LIMITS.md`、`AI_QUICKSTART.md`
- 状态：**待确认，尚未改动任何代码**

## 0. 规模对照（只算源码，不含 bin/obj）

| 项目 | 旧版 | Next | 说明 |
|---|---|---|---|
| 领域/服务 | `Zentwik.Core` 18,380 行 / 114 文件 | `Core` 7,949 行 / 26 文件 | Next 把硬件访问拆到 `Platform` 8,013 行 |
| 界面 | `Zentwik.UI` 29,840 行 / 83 文件（8 页） | `Desktop` 5,660 行 / 7 文件（单窗口 7 页签） | Next 是调试壳：`MainForm` 2,426 + `MainViewModel` 2,821 |
| 后台 | `Zentwik.Worker` 4,741 行 / 6 文件 | `Service` 3,277 行 / 9 文件 | 旧版 UI 拉起提权进程；Next 是 LocalSystem 服务 |
| 契约/客户端 | 无独立层（`Core/Ipc/*` 直接共享） | `Contracts` 3,545 行 / 21 文件 + `Cli` 2,540 行 | 40 个 DTO + `Mapping` + `LegacyModels` 三套并行 |
| 测试 | 6,861 行 / 47 文件 | 8,930 行 / 51 文件 | Next 测试量 > Core 代码量 |

## 一、Next 有、旧版确实没有：只剩 1 项真功能 + 2 处小修

| # | 能力 | Next 证据 | 旧版现状 | 落点 | 风险 |
|---|---|---|---|---|---|
| M1 | **硬件功耗墙 DPTC**（Zen4/5 FAST/SLOW/TDC/EDC，PM 表基线 + 回读比对） | `Core/Plans/PlanService.PowerLimits.cs`(528)、`AmdSmuTuningProvider` 的 PM 表部分、`Contracts/Model/PowerLimits.cs` | 2.6.0-can7 整体移除（`348712a`）。**删除依据是当时实现有缺陷，不是平台不可改**——用户后续复测确认本机功耗可改 | 扩 `Core/Smu/SmuMessages.cs` 命令表；新增 `Core/Services/PowerLimitService.cs`；IPC 加 `query/apply-power-limit`；界面沿用调校页的「读基线 → 写 → 回读 → 不一致报失败」结构 | 中。固件会把写入值按 ~0.8 折算，界面必须同时显示请求值与回读值，不得只显示一个「已应用」 |
| M2 | 删电源方案前留底 | 无（`DeleteScheme` 直接删，不可逆） | 删除前 `powercfg -export` 一份 `.pow` 到数据目录，约 30 行；**不搬** Next 那套 108 行清单+目录管理 | 低 |
| M3 | 管道调用者校验（可选） | `Service/Security/PipeCaller.cs`(116)、`Contracts/PipeIdentity.cs` | DACL 只限当前用户 SID，注释自认「中完整性客户端才连得上」——未提权进程可驱动提权 Worker 写 SMU | 校验调用者进程映像路径与会话，不匹配即拒；约 60 行，**不需要服务化** | 低。安全边界，不影响功能 |

### 已剔除（上一版列错）

- **服务化（LocalSystem 常驻服务）—— 不做。** 用户没开开机自启时，后台就不该有任何常驻进程；旧版的硬约束是「没人看的时候占用必须归零」，常驻服务与之直接冲突。所谓「免 UAC」也不成立：旧版三档开机自启（schtasks）已能在登录时以管理员身份拉起 Worker，本来就不弹 UAC。服务化解决的是旧版已经解决的问题，代价是多一个 LocalSystem 进程与一套 SCM 恢复/升级逻辑。Next 那 3,277 行服务端代码不带。
- **遥测**（温度/功耗/逐核频率）：HWiNFO / Afterburner 读同一批 SMU 寄存器，更全更准；逐核频率靠 APERF 差分本身不稳。**产品内不做**——功耗改动的验收改用外部工具读（见 §五），不在产品里造第二套监控。
- **诊断入口**：旧版日志页已有——`LogsView.xaml` 的「总日志/信息/警告/错误」计数、「最新异常」（时间+级别+消息）、「打开日志目录」、「复制全部诊断信息」、日志路径与目录大小；`LogsViewModel` 有 `ErrorCount`、`LatestIssue*`、`LogFolderDisplay`。所谓「运行模式/路径/最近错误」三项全在里面。**上一版把它当缺口是错的。**

**明确不合入**（看着新、旧版已有等价或更强）：

- 能力状态：旧版 `CapabilityState` 是 5 位标志（Installed/Enabled/HardwareSupported/RuntimeAvailable/Active），比 Next 的 7 值字符串枚举表达力更强，且已区分「驱动缺失 / 平台不匹配 / 未提权」。
- 调度漂移：旧版 `ProcessWatcher.ProbeDrift` + `ScheduleDriftTracker` 已做读回比对、账本变更丢弃、节流上报。Next 的差异只是「漂移后自动重写」，属行为变更，见待决策 D3。
- Intel MSR、FMax、电源 8 项策略、BootGuard、掩码库、三类方案、场景四触发 + 总开关：旧版均已实现。
- CLI（2,540 行）、i18n（`LocalizationCatalog` 238 行）、`LegacyImport`（484 行）：旧版没有对应入口，带进来等于再开一套并行体系。默认不带。

## 二、旧版有、Next 丢了：必须保住（不在本次改动范围内，仅登记）

托盘（服务绘制、深浅色、右键菜单、两档关闭行为）、开机自启三档、`BootGuard` 三振拦截、睡眠恢复重下发、紧急恢复、掩码管理与绑定、方案条（三类方案内联改名/脏值/生效标记）、8 页 WPF 界面、四变体安装包（Setup / Setup-Lite / Standalone / Portable）、AOT 探针。

## 三、旧版要精简（先列，逐条等你确认再动）

| # | 对象 | 现状 | 处理建议 |
|---|---|---|---|
| S1 | `Zentwik.UI/Services/IntegrationTest.cs` + `LayoutAudit.cs` | 3,186 + 96 行版式自检，编进发布程序 | **已删** |
| S2 | `App.xaml.cs` 的十个诊断探针 | `--workerprobe` `--tuningprobe` `--powerprobe` `--powerclean` `--settingsprobe` `--processprobe` `--maskprobe` `--scenarioprobe` `--logsprobe` `--perf` `--perf-empty` 及其 20 个辅助方法 | **已删**：文件 1,621 → 388 行，净减 1,256 行 |
| S3 | `ScreenshotHelper.cs`（322 行）、`--screenshot` / `--trayicons` / `--selftest` | 截图工具与自检入口 | 移到 `Zentwik.UI/Dev/`，csproj 在 Release 下 `Compile Remove`；三处入口包 `#if DEBUG`。Release 产物已不含该类型，Debug 仍可用 |
| S4 | `build/Zentwik.UiSmoke`、`build/uitest`、`build/workertest`、`build/__pycache__`、根 `obj/` | 冒烟工程与构建产物 | **已删**；`build/Zentwik.AotProbe` 保留 |
| S5 | `Zentwik.UI/Views/PlaceholderView.*` | 未知页签兜底，8 页实际全有视图 | **已删**，`CreateView` 兜底改为抛异常 |
| S6 | 结构断言型测试 | `IntegrationTest` 的版式断言、`TryParseLogDateTests`、`IpcLimitsTests` 之类只覆盖格式常量 | 随 S1 一并消失；其余待逐条判断，只留能在真机失败的用例 |

校验：UI 项目 Release / Debug 均 0 警告 0 错误；`Zentwik.slnx`（Core / Worker / Tests）0 警告 0 错误。

## 四、绝不带进来的 Next 结构

1. 六层工程 + 三套并行模型（领域模型 / `Dtos.cs` 40 个 record / `LegacyModels` + `Mapping`），改一个字段要动三处。
2. 分层本身已破：`Zentwik.Desktop.csproj` 第 22 行直接引用 `Zentwik.Core`，与 README 的「表现层不得引用 Core」矛盾——说明这层隔离是装饰。
3. `Platform/Fakes/FakeHardware.cs` 1,034 行编译进生产程序集，仅被 `Service/Program.cs --fake` 使用。
4. 51 个测试文件 / 8,930 行，其中 `tests/Zentwik.Desktop.Tests/MainFormSmokeTests.cs` 自述「能测的就是结构没塌」，断言页签数量与按钮文案。
5. 单体界面：`MainForm` 2,426 + `MainViewModel` 2,821 行两个文件。
6. `Contracts/ServiceConnection.cs` 609 行客户端连接逻辑塞在契约层。

## 五、校验口径（先定什么算证据）

现有测试的实际情况：旧版 306 个用例 / 22 个文件靠 Fake 驱动；Next 404 个用例 / 18 个文件靠 Fake。它们证明的是「代码按预期调用了假实现」，不证明硬件真的变了。桌面测试断言页签数量与按钮文案，`IntegrationTest.cs` 断言版式令牌与尺寸——SMU 命令写错一个字节，这三类照样全绿。

因此本计划只承认三级证据：

| 级别 | 含义 | 可否作为交付依据 |
|---|---|---|
| A 真机闭环 | 用系统侧独立工具复核（`powercfg`、`Get-Process`、`GetProcessDefaultCpuSets`、SMU 回读） | 可以，必须附读数 |
| B 真机可观测 | 界面/日志出现预期读数，但无独立工具复核 | 可以，须标注「单侧观测」 |
| C Fake / 单测 / 结构断言 | 只覆盖控制流与数据格式 | **不作为交付依据**，只用于防回归 |

配套约束：`回读一致 ≠ 实际生效`（固件可能接受后钳住）；`测试全绿` 不写进交付说明；删掉的测试不留替代品，删就是删。

## 六、执行批次（每批独立可编译、可回滚）

| 批次 | 内容 | 验收（按 §五 口径） |
|---|---|---|
| B0 | 卫生清理（S1 已删；S3/S4 待做） | A：程序能起、8 页能切、托盘在、Worker 能连；不要求测试数不变 |
| B1 | M1 功耗墙 + M2 删除前留底 + §7.2 电源解耦三条 | A：9955HX 读 PM 表 → 写 FAST/SLOW → 回读比对 → 复原；**外部工具（HWiNFO 或功率计）确认封装功耗随写入变化**，只回读一致不算通过；导出的 `.pow` 能脱离本工具 `powercfg -import`；点列表不再切计划；改完能一键恢复前值 |
| B2 | §7.1 Intel 方案保存 | A：Intel 机上存方案 → 应用 → 回读 → 切方案 → 恢复基线 |
| B3 | M4 场景退出方案（**仅在你要求时**） | A：场景进入/退出双态回放，账本来源可区分 |
| B4 | M3 管道调用者校验（可选，安全边界） | A：未提权进程直接连管道被拒，UI 正常连接不受影响 |

## 七、已确认的两处缺口（本轮新增）

### 7.1 Intel 方案保存：旧版确实没有

证据：`PlanEntry` 只有 `CurveOptimizer` / `FMaxMHz` / `ScheduleRules` / `PowerPolicy`，**无 Intel 字段**；Intel 走 `query-intel-tuning` / `apply-intel-tuning` 直写通道，`restore` 只回到「本次运行首次读到的值」——进程一退，基线和方案一起没了。等于 Intel 用户既没有方案可存，也没有可回退的前值。

Next 有对照实现：`IntelTuningConfig`（核心/核显/缓存三平面 mV + 八档倍频）挂在调校方案里。

落点：`PlanEntry` 增加 Intel 块（三平面 + `int[] Ratios`）；`TuningApplyService` 增加 Intel 应用路径（写前读基线、写后回读、容差比对）；`ProfileSession` / `TuningViewModel.Intel` 接入方案条；`TuningView` Intel 页显示方案名与生效标记。

### 7.2 电源方案与系统计划：数据层已解耦，写入层和交互层没解耦

| 层 | 现状 | 判断 |
|---|---|---|
| 数据 | `PlanEntry.PowerPolicy` 是独立快照；`PowerSchemeGuid` 可空，注释写明「系统计划只是应用时要不要顺手切过去的附加选项，不再是方案的载体」 | **已解耦**，你原本要的这层做了 |
| 写入 | `PowerPolicyService` 只写「当前活动方案」（`PipeServerService` 注释：快照必须在切完系统计划之后写）。方案未绑计划时，值被写进用户当前任意一份计划，**且没有前值账本，改坏无法还原** | **未解耦，且会污染系统计划** |
| 交互 | `PowerViewModel.OnSelectedSchemeChanged`：点列表某一行就直接 `SwitchSchemeAsync` | **浏览即改系统状态**，这是「改电源计划导致方案出问题」的体感来源 |

修法三条（B2 一起做）：

1. 选中行只用于浏览，切换系统计划改成显式动作（按钮或右键菜单），不再由选中触发。
2. 应用前把目标计划涉及的 8 项（EPP / Boost / 最大最小处理器状态 / 散热方式 / 最少可用核心 / PCIe 电源管理 / 空闲保持唤醒）存前值进账本，提供「恢复」——与调校的基线口径一致。
3. 方案未绑计划时，应用前明确提示「将写入当前活动计划 X」，并提供「新建专用计划」这一选项，不静默写入。

**执行状态（2026-12-12）**：1 已做（选中只浏览，「设为当前计划」是独立按钮）；3 在电源页已被 1 的改法消解 —— 写入目标恒为当前查看的那份方案；只剩「应用方案」这条路仍是「按当前活动方案写」，那是方案未绑计划时的既有语义，保留。2（8 项前值账本 + 恢复）未做，属新增状态与入口，等你点头。

## 八、待你拍板

- ~~**D1 服务化**~~：已撤销，见 §一「已剔除」。
- **D2 Curve Shaper**：Next 的 CS 在本机被固件门控（`0x84` 返回 `0xFD`，SMU Debug Tool 同样失败），只能读不能写。要不要带「只读展示」？
- **D3 调度漂移**：旧版漂移只记日志不重写，Next 会自动重写回方案值。要哪种？
- **D4 精简边界**：S1/S2 的截图与自检工具是移到 `build/` 保留，还是直接删？

## 九、本轮已执行（2026-12-11 夜）

| 项 | 结果 |
|---|---|
| 自检与冒烟 | 删 `IntegrationTest.cs`(3,186) + `LayoutAudit.cs`(96) + `build/Zentwik.UiSmoke`(716) + `PlaceholderView`；`--itest` 入口清除 |
| 诊断探针 | 删 10 个参数入口与 20 个辅助方法，`App.xaml.cs` 1,621 → 348 行 |
| 截图工具 | `ScreenshotHelper.cs` → `Zentwik.UI/Dev/`，Release 下 `Compile Remove`；入口包 `#if DEBUG` |
| 颜色自检 | 删 `ColorMathSelfTest`(69) 与 `--selftest` 入口 |
| XAML 检查脚本 | 删 `tools/xamlcheck.py`(333)，CI 从未调用 |
| 命名 | `Smu.CoreMask` → `Smu.CoreAddress`，`MakeCoreMask` → `MakeCoreAddress`（与 `Helpers.CoreMask` 128 位掩码区分） |
| 解决方案 | `Zentwik.slnx` 加入 UI 工程，一条命令编全 |
| `.gitignore` | 删三条针对已删工程的规则 |

合计 −5,768 / +24 行。校验：`Zentwik.slnx` Release 与 Debug 均 0 警告 0 错误；`dotnet test` 360 例通过。

**待办（用户要求排在功耗墙之后）**：拆分 `Zentwik.Worker/PipeServerService.cs`（3,076 行，管道循环 + 命令分派 + 业务拼装同处一文件）。

## 十、测试合并与电源留底（2026-12-11 夜，续）

**测试合并**：调度规则的 4 条守卫（组越界 / 未知掩码 / 未知目标类型 / 未知优先级）合并为一个 `Theory`（4 行数据）；场景规则的 2 条守卫（未知方案 / 进程触发缺参数）合并为一个 `Theory`（2 行）。方法数 306 → 302，执行次数仍为 360，全部通过。

未合并的：`CreateScheme_RejectsDuplicateName` 与 `CreateScheme_ReportsDuplicateFailure` 名字像，实际是两条不同失败路径（名字冲突在复制前拦、复制失败走回滚），保留。其余守卫分属不同命令，合并要靠委托传命令，反而更难读。

**电源方案删除前留底（M2 已实现，随后撤销）**：`PowerPolicyService.DeleteScheme` 在删除前调用 `powercfg -export`，文件落到 `<数据目录>\PowerBackups\scheme-<guid>-<时间>.pow`；退出码为 0 **且文件非空**才继续，否则中止删除并写 WARN。

实测坑：非管理员下 `powercfg -export` 返回 `0x522 客户端没有所需的特权`，同时留下一个 **0 字节文件**。只判断 `File.Exists` 会把失败当成功，因此加了大小校验与空文件清理。

**撤销原因**：`PowerView.xaml:228` 已有二次确认（点一次删除图标先变成「确认删除」），误删风险已覆盖；备份在应用内无法恢复（`.pow` 导入会分配新 GUID），且 `powercfg -export` 需要提权，失败即拒绝删除，把简单操作变脆。误删防护由二次确认承担，不叠加不可用的备份。

**下一项待定**：功耗墙需要复测数据（RSMU DPTC 还是 MP1、写入/回读值）；电源解耦的交互层（点列表不再切计划）需要先定切换入口放在哪。

## 十一、过度防御清理（2026-12-11 夜，第三轮）

**原则**：兜底只在系统边界（P/Invoke、文件 IO、进程枚举、跨进程通信）使用，且失败必须让调用方知道。纯内存逻辑不包 try；写盘失败不许吞。

**已删**：
1. `MainWindow.BootWorkerAsync`：`try { await WorkerLauncher.EnsureRunningAsync(); } catch { }` —— 注释自认「自身不抛」。
2. `ScenarioService` 电源记账：`try { _plans.MarkActive(...) } catch { }` —— 纯内存列表操作。
3. `PipeServerService.RunSetActivePowerScheme` 同一处记账兜底。
4. `ScenarioService` 进程枚举：`try { ids.Add(process.Id); } catch (InvalidOperationException) { }` —— `Process.Id` 取自快照，不抛。

**已改（吞错 → 上报）**：
- `ScenarioService.Persist()` 原来 catch 后只记日志，`Save`/`SetEnabled` 仍返回成功 → 界面提示「已保存」而磁盘没写。改为 `Persist` 返回 bool，`Save`/`SetEnabled` 返回落盘结果，IPC 返回失败文案。
- 对齐项目既有约定：`PlanService.Persist` 注释写着「不吞：写盘失败必须让调用方知道」，`SchedulingStore`/`TuningStore`/`MaskStore` 也都是记日志后 `throw`。场景服务是唯一的例外。

**保留的 catch 不是过度防御**（删了会崩在正常情况）：
- `ProcessWatcher` 绑定进程时进程恰好退出 → `InvalidOperationException`，删掉整个扫描循环会死。
- `LogService` 写日志时文件被占用 → 删掉会在记录错误时崩溃。
- `WorkerPipeClient` 断线后冲刷 → 删掉会在退出时抛。
- `AutoStartService` 临时文件清理失败 → 删掉会让自启注册半途而废。

## 十二、功耗墙改走 RSMU DPTC（2026-12-12）

**旧版为什么不行**：`27dc193` 那版用的是 **MP1 邮箱命令**（HX 用 `0x4F/0x3E/0x5F`，APU 用 `0x14/0x15/0x16`），而 `PawnIoDevice` 只走 `ioctl_send_smu_command`（RSMU）。MP1 命令号被当 RSMU 解释，固件直接拒收（`0x8007054F`），所以「写入成功但值不变」。`22` 号协议把整块删掉了。

**这次按 Next 的做法重做**（`AmdSmuTuningProvider` 的 DPTC 段）：

| 环节 | 做法 |
|---|---|
| 命令 | Zen4（`0x19/0x61`）与 Zen5（`0x1A`）走 RSMU DPTC：FAST `0x56`、SLOW `0xCB`、TDC `0x57`、EDC `0x58` |
| 单位 | 四个命令都是「用户单位 × 1000」：功率 mW、电流 mA。按安培直送等于把上限写成 1/1000 |
| 读当前 | `ioctl_resolve_pm_table` 拿版本与地址，`ioctl_read_pm_table` 读前 3 个 qword = 6 个 float，`[0]` STAPM、`[2]` FAST、`[4]` SLOW |
| 传输 | 表内容由固件按需传输：读到全 0 或刚写完，必须发 `0x03` 后隔 20 ms 重读 |
| 互斥 | 读 PM 表期间持 `Global\Access_PCI`（与 HWiNFO / Ryzen Master 共用），500 ms 拿不到就报占用 |
| 熔断值 | `0xDC` PPT、`0xDA` APU slow、`0xDB` VDD TDC，作滑块上限；EDC 没有熔断通道 |
| 核对 | FAST / SLOW 写后强制重传回读：一致 → Applied，变了但不等 → Diverged（固件折算），与写前逐字相同 → Rejected；TDC / EDC 无回读通道，只能 Accepted |

**落在哪**：`SmuSession.TryReadPowerTable / TrySetPowerLimit / GetFusedLimit`、`SmuReader.ReadPowerLimits / ApplyPowerLimits`、`PowerLimits`（值域与判档，纯逻辑）、`query-power-limit` / `apply-power-limit`（协议 24）、调校页 AMD 栏内「POWER LIMIT / 功耗墙」四字段（与 CO / FMax 平级，随顶栏「保存并应用」一起下发，无独立按钮）。

**进方案（与最初的判断相反，以用户口径为准）**：DPTC 确实是会话级、固件重启即复位，但那不是「不进方案」的理由 —— FMax、CO 同样重启丢失，做法就是开机重新下发。因此 `PlanEntry.PowerLimit` / `TuningProfile.PowerLimit` / `SavePlanPayload.PowerLimit` 三处落盘，`TuningApplyService.ApplyFromStore()` 开机重写；只调了功耗墙的方案也不会被判成「没有可应用的调校」。

**校验**：`dotnet build` 0 警告 0 错误；`dotnet test` 402 例通过（新增 `PowerLimitTests` 32 例：换算、越界、判档、空载荷/坏 JSON/逐项失败上报、开机重发、落盘往返）。真机物理验证（HWiNFO 或功率计确认封装功耗随写入变化）**尚未做**。
