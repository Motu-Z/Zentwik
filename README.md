# Zentwik

轻量、离线的 Windows 本地调优工具：处理器调校、进程调度、电源方案与场景自动切换。

![platform](https://img.shields.io/badge/platform-Windows%2010%2B-0078D4)
![.NET](https://img.shields.io/badge/.NET-10-512BD4)
[![license](https://img.shields.io/badge/license-Apache--2.0-blue)](LICENSE)
[![release](https://img.shields.io/github/v/release/Motu-Z/Zentwik)](https://github.com/Motu-Z/Zentwik/releases)

## 主要功能

- **调校**：AMD 逐核 Curve Optimizer、FMax，以及功耗墙（短时 / 长时功耗、持续 / 峰值电流）；Intel 核心 / 核显 / 缓存电压、八档倍频、PL1 / PL2 / Tau。方案按厂商隔离，互不写入。
- **调度**：通过 CPU Sets 或 Affinity Mask 将进程调度至指定核心。
- **电源**：切换电源方案，调整电源策略，可按系统默认值恢复。
- **场景**：监听进程启停与电源通断，自动套用指定方案。

## 运行要求

- Windows 10 1709 及以上，x64
- .NET 10 Desktop Runtime（`Setup.exe` 与 `Standalone.zip` 已自带）
- 调校走两条硬件通道：AMD Ryzen 用 RSMU，Intel 用 MSR。两者都需要 [PawnIO](https://github.com/namazso/PawnIO) 驱动和对应的 `PawnIO` 模块文件；没有驱动、型号不支持或模块缺失时，调校区置灰，其余功能仍然可用
- 首次启动会为后台服务申请一次管理员权限

## 安装

从 [Releases](https://github.com/Motu-Z/Zentwik/releases) 选一个：

| 文件 | 说明 |
| --- | --- |
| `Setup.exe` | 完整安装包，自带运行时 |
| `Setup-Lite.exe` | 精简安装包，需预装 .NET 10 Desktop Runtime |
| `Standalone.zip` | 免安装，自带运行时，解压即用 |
| `Lite.zip` | 免安装，需预装 .NET 10 Desktop Runtime |

安装包可以覆盖安装，行为视为升级。安装版的配置与日志默认位于 `%APPDATA%\Zentwik`，卸载时默认保留。

首次启动会问一次配置与日志放在哪里，三选一（之后可在「高级」页更改，更改时旧数据会整体搬过去）：

| 选项 | 落点 | 适用 |
| --- | --- | --- |
| 用户配置目录 | `%APPDATA%\Zentwik` | 安装版默认位置，按 Windows 用户隔离 |
| 程序目录 | 程序所在目录下的 `data` | 解压版推荐，整个文件夹可搬到别处或 U 盘 |
| 自定义目录 | 任意可写目录 | 放到第二块硬盘、同步盘等 |

选择结果记在数据目录里的 `location.json`：程序目录布局记在 `data` 内，其余记在 `%APPDATA%\Zentwik`，都不会在 exe 旁边丢文件。删掉这个文件，下次启动会重新询问。两个 zip 的 `data` 里带一个空的 `portable.marker`，只用于把「程序目录」预选上，选完即删。注意目标目录需可写，放在 `Program Files` 下会因权限失败 —— 询问窗会当场探测并拦下。

已有配置的用户不会被询问：`%APPDATA%\Zentwik` 里已经有数据时，直接沿用原位置。

## 构建

需要 .NET 10 SDK 与桌面开发工作负载。

```bash
dotnet build Zentwik.slnx -c Release
dotnet build Zentwik.UI/Zentwik.UI.csproj -c Release
dotnet test  Zentwik.Tests/Zentwik.Tests.csproj -c Release
```

## 参考

- [SMUDebugTool](https://github.com/irusanov/SMUDebugTool/)：Ryzen SMU 参数读写的参考实现
- [ZenStates-Core](https://github.com/irusanov/ZenStates-Core)：SMU 命令表、PM 表布局与熔断值命令号的参照
- [RyzenAdj](https://github.com/FlyGoat/RyzenAdj)：TDC / EDC 等调校参数与 PM 表偏移的另一份实现
- [CPUSetSetter](https://github.com/SimonvBez/CPUSetSetter)：CPU Sets 与双 CCD 拓扑识别的行为参照
- [PawnIO](https://github.com/namazso/PawnIO)：SMU 访问的内核驱动
- [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules)：`RyzenSMU`、`IntelMSR` 驱动模块（LGPL-2.1）

## 许可

[Apache-2.0](LICENSE)。`libs/PawnIO/` 下的 `RyzenSMU.bin` 与 `IntelMSR.bin` 来自 [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules)（LGPL-2.1），作为独立文件随包分发，用户可自行替换。
