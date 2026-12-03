# Zentwik

Windows 下的 CPU 调校、电源与进程调度管理器。当前阶段以 CLI 为正式产品入口，桌面界面为 WinForms 裸控件（功能优先，视觉后置）。

## 分层

```
Contracts   IPC 契约、DTO、JSON 上下文        ← 表现层唯一依赖
Domain      方案/场景/账本/持久化模型（纯领域，无 IO）
Platform    硬件与系统访问（PawnIO/SMU、电源、调度、遥测、能力探针）
Core        应用服务（方案协调、场景引擎、账本、状态存储、诊断）
Agent       命名管道服务端 + Windows 服务宿主
Cli         命令行客户端
Desktop     WinForms 客户端（裸控件）
```

依赖方向严格单向：`Cli`/`Desktop` → `Contracts`；`Agent` → `Core` → `Domain` + `Platform`。表现层不得引用 `Platform`，不得持有设备句柄，不得承载领域规则。

## 构建与测试

```bash
dotnet build Zentwik.slnx          # 0 警告 0 错误（TreatWarningsAsErrors）
dotnet test  Zentwik.slnx          # 470 个用例
```

界面测试（`tests/Zentwik.Desktop.Tests`）在单个 STA 线程里创建真实窗口，用自动化 peer 校验控件名称、用容器实例化数量校验列表虚拟化。

## 安装包

```powershell
pwsh -File scripts/build-installer.ps1               # 发布 + 打包，产物在 dist\
pwsh -File scripts/build-installer.ps1 -SkipPublish  # 复用 pkg\ 重新打包
```

需要 [Inno Setup 6](https://jrsoftware.org/isdl.php)（`winget install JRSoftware.InnoSetup`）。**Inno Setup 6.7 起商业使用需购买许可**，非商业免费。

安装器只做四件事：落文件、停旧服务、调 `Zentwik.Agent.exe --install-service`、卸载时先删服务再删文件。服务的创建/升级/删除逻辑只存在于 `src/Zentwik.Agent/Service/ServiceInstaller.cs` 一处，换打包器时服务行为不变。

- 装到 `%ProgramFiles%\Zentwik`，服务名 `ZentwikAgent`（LocalSystem、自动启动、失败重启 5s/15s/60s）。
- 可选组件页勾选「硬件功耗墙」等价于安装时传 `--enable-module power-limits`；不勾选**不会**关闭已启用的模块，升级保留用户选择。
- PawnIO 不是必需项：未检测到只弹一次提示，其余功能照常。
- 卸载默认保留 `%ProgramData%\Zentwik`，在卸载结束时询问。
- 安装包未签名，首次运行会触发 SmartScreen。

## 运行

代理（控制台模式，当前用户数据目录）：

```bash
dotnet run --project src/Zentwik.Agent -- --fake        # 无硬件模拟
dotnet run --project src/Zentwik.Agent                  # 真实探测
```

代理（服务模式，需要管理员）：

```bash
Zentwik.Agent.exe --install-service      # 安装为 LocalSystem 自动启动服务（含崩溃重启恢复动作）
Zentwik.Agent.exe --start-service
Zentwik.Agent.exe --stop-service
Zentwik.Agent.exe --uninstall-service
```

服务启动参数为 `--service --name --data-dir`；安装时把当前用户 SID 写入 `owner.sid`，服务内的管道只接受该用户的中完整性交互会话。客户端连接后校验对端进程属于 SYSTEM 或当前用户，因此服务以 SYSTEM 运行时普通用户也能连上。`--service` 在交互会话中直接启动时退回控制台模式，便于调试。代理自身退出码：`0` 成功、`3` 失败。

CLI：

```bash
dotnet run --project src/Zentwik.Cli -- status
dotnet run --project src/Zentwik.Cli -- tuning --json
```

数据目录：控制台模式 `%LOCALAPPDATA%\Zentwik`，服务或安装模式 `%ProgramData%\Zentwik`。可用 `--data-dir` 覆盖。含 `state.json`、`owner.sid`、`logs\`、`power-backups\`。首次启动时若新目录还没有 `state.json`、而旧目录 `ZentwikNext` 存在，会自动搬迁一次（日志记一行）。控制台模式不用 `%APPDATA%`：那是旧版 Zentwik 的配置目录，同名会互相覆盖。

## CLI

全局：`--json` 机器可读输出、`--pipe NAME` 管道名、`-h/--help`。

| 命令 | 作用 |
| --- | --- |
| `status` | 代理状态、协议版本、能力概览 |
| `caps` | 能力清单与状态 |
| `modules` | 模块状态；`enable <id>` / `disable <id>` 切换可选组件 |
| `monitor [--count N] [--interval MS]` | CPU/内存持续采样；间隔 500–5000 ms，服务端按此下限收敛 |
| `tuning` | AMD：通道状态与逐核 CO 偏移；`--intel`：电压偏移与睿频上限 |
| `powerlimit get\|set` | 硬件功耗墙：读 PM 表当前值与 SMU 熔断值；`set --fast/--slow/--tdc/--edc` 写入。须先启用可选组件；回读与请求不符时两个数都列出，以回读值为准 |
| `plans list\|show\|apply\|revert\|delete\|save\|create` | 方案管理（三类方案独立） |
| `scenes list\|show\|activate\|deactivate\|enable\|disable\|delete\|save\|create` | 场景管理。自动触发四类：进程运行、进程退出、交流供电、电池供电；进程退出属于一次性切换，触发后保持不自动回退 |
| `ledger [release <target>]` | 状态账本、释放用户接管 |
| `power list\|create\|rename\|delete\|backup\|backups\|restore` | Windows 电源方案：列出/派生/改名/删除/备份/恢复。内置拒删、活动方案先切走；删除默认先备份，`--no-backup` 可跳过。列表含不可见的系统模板，带 `hidden` 标记——它们同样可改名、可删除、可作模板 |
| `settings` | 读取或修改语言、主题、强调色、缩放 |
| `doctor` | 运行模式、路径、模块状态、最近错误 |
| `logs [--limit N] [--level error]` | 最近日志 |

退出码：`0` 成功、`1` 代理不可用、`2` 用法错误、`3` 操作失败、`4` 能力不可用、`5` 超时、`6` 部分成功。

电源方案备份：一份备份 = `power-backups\` 下一个 JSON 清单（显示名、说明、全部设置项的 AC/DC 取值）加一个同名的 `.pow` 原件。`.pow` 由 `powercfg -export` 生成，是可脱离本工具手动导入的 Windows 原生格式；导出失败只记日志，不影响备份本身。删除前备份失败会中止删除——删除不可逆，留多余备份无害，删掉再报错就救不回来。

恢复的边界必须说清：系统会给新方案分配新 GUID，原 GUID 回不来；可见性也回不来——`.pow` 导入一个隐藏方案模板，实测得到的是**可见**方案（活动方案不变）。恢复以「平衡」为底再逐项写回备份里的取值，备份中没记录的设置项保持平衡的取值，因此结果不一定与原方案逐项相同。名字被占用时自动追加 `(恢复)`。

方案应用语义：写前记录前值 → 写入 → 回读 → 期望与实际不一致即判定失败；结果落在状态账本，`Owner` 区分 Scene/Plan/User。硬件不可用时返回失败原因，不伪造成功。

硬件功耗墙是可选组件，默认关闭，须 `modules enable power-limits` 后才加载与探测。当前只对 Zen4/Zen5 的 RSMU DPTC 命令开放（FAST `0x56`、SLOW `0xCB`、TDC `0x57`、EDC `0x58`）；Zen3 及更早的 DPTC 命令在 MP1 邮箱，本通道发不出去，报不支持而不是发错命令。STAPM 同在 MP1，仅展示读数，不提供写入。

当前值来自 PM 表。读表前必须发 `0x3` 请求固件把表传输到 DRAM，否则读到的是残留内容；写入后强制重传再回读。结果分四类：`applied`（回读一致）、`diverged`（已改变但与请求不符，固件按自身策略折算，按回读值生效）、`accepted`（TDC/EDC 无回读通道）、`rejected`（被拒或回读未变）。写入前必须先读到可用的 PM 表基线，读不到就不写。

9955HX 实测（2026-11-27）：PM 表 v0x00621202 可读，FAST 100 W / SLOW 68 W / STAPM 56 W；熔断值 FAST 160 W / SLOW 102 W / VDD TDC 108 A。FAST/SLOW 写入被固件接受，但回读是请求值的 80%（95→76、65→52、125→100），写回 125/85 可精确复原 100/68。TDC/EDC 未做写入验证。

调校通道可用性：`available` / `notSupported` / `driverUnavailable` / `moduleMissing` / `privilegeMissing`（PawnIO 拒绝访问，需要管理员运行代理）/ `probeFailed` / `rejected`（通道可用但平台拒绝该操作，例如固件锁定 CO）。

核地址编码固定为 `[31:28]` CCD、`[27:24]` CCX、`[23:20]` 核内序号（数值字段，不是独热位）；写入参数低 16 位放 margin 的补码。核的物理位置优先取自 APOB 固件映射（`ZENTWIK_APOB_TABLE` 指向原始表），否则由 CPUID `0x8000001E` 的硬件核号与系统 L3 缓存域推导，并与物理核数、线程数交叉校验；两种来源都不可用时状态报 `rejected` 并给出原因，不按 `序号 / 8` 推算。

场景恢复：场景退出且 `RestoreOnExit` 为真时回退自己的写入；代理停止时同样回退；上次异常退出遗留的写入在下次启动（同一启动周期内）补回退，整机重启后不擅自改写。

## 当前未实现

- 硬件功耗墙只覆盖 AMD Zen4/Zen5 的 RSMU 通道；Intel PL1/PL2/Tau 与 AMD STAPM（MP1 邮箱）未提供。TDC/EDC 写入无回读通道，无法验证是否在负载下生效。
- Intel 通道已实现 OC Mailbox 写协议（命令字、bit63 忙位轮询、全局互斥、写后回读），但无 Intel 真机验证，仅位域单测。
- GPU 遥测、托盘未实现。桌面端五个页签（监控/方案/场景/调校与账本/设置）已接上真实代理，但尚未逐页手验。
- 服务异常终止后的 SCM 恢复动作尚未实测。
- 真实休眠/唤醒回调、重启后保持、多处理器组绑定未验证。

已真机闭环（9955HX，2026-11-29 复核）：AMD 逐核 CO 读写与回退、FMax 写入闭环、FAST/SLOW 功耗墙写入、CPU Sets/亲和性/优先级三路径、调度持续 enforce、场景接管与回退、Session 0 服务连接。全核 CO `0x07` 也已于 2026-11-29 真机写入：16 核 `0xD5` 回读与请求一致，随后按账本前值逐核还原回原曲线；它与逐核 `0x06` 的路径选择由「纯 `DefaultOffset`、无 CCD/单核覆盖、无 `AutoOverride`」静态判定，日志不记录 SMU 命令号，故「走的是 `0x07`」属条件判定 + 回读一致，不是打点证据。

仅单测 / 位域验证，尚未真机：Curve Shaper（`0x84` 读 / `0xA6` 写）与 Intel 全部通道（`0x150` 电压偏移、`0x1AD` 睿频上限）。Curve Shaper 在本机 Fire Range 9955HX 运行时被固件门控：`0x84` 返回 SMU `0xFD`（前置条件未满足，不是未知命令 `0xFE`），SMU Debug Tool 同样失败，可排除 Zentwik 实现问题；OC / CS 的使能落在 BIOS / APCB，需在 BIOS 中启用，因此 `0xA6` 写入在本机**永久阻塞**（拿不到可还原的基线，也没有回读可验证）。

## 许可

本项目以 **GNU General Public License v3.0** 发布，全文见 [`LICENSE`](LICENSE)。

随包分发的第三方组件（PawnIO 二进制模块 `AMDFamily17.bin` 等）许可见 [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md) 与 [`licenses/`](licenses/)；模块以独立文件形式随包，未与 Zentwik 自身代码静态链接。
