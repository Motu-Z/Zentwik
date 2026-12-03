# Zentwik.Gui

Zentwik 的 Flutter 桌面客户端。界面复用 FlClash 的 `prism_ui` 设计系统，
业务数据全部走 `\\.\pipe\zentwik-agent` 与 `Zentwik.Agent` 交互。

## 目录

```
lib/
  main.dart              启动：取系统强调色 → 建应用 → 连代理
  app.dart               主题（种子色 → 明暗两套）、PrismApp、ViewScope
  shell/shell.dart       左侧导航（7 页）+ 底部连接状态条
  pages/                 监控 / 调校 / 进程 / 电源 / 场景 / 日志 / 设置
  protocol/              信封、错误、客户端与 DTO（对照 Zentwik.Contracts/Dtos.cs）
  platform/              Win32 命名管道通道（dart:ffi，直调 kernel32）
  state/                 AppState：连接、设置、遥测环形缓冲、场景事件
  ui/                    从 FlClash lib/ui 迁入的通用组件（见下）
  format/units.dart      读数格式化，null 一律显示「—」
third_party/
  prism_ui/              FlClash 的设计系统，整包引入，未改一行
  dynamic_color/         Windows DWM 强调色插件
```

## 第三方来源与许可

本目录包含 GPL-3.0 代码，整体按 **GPL-3.0** 分发，与仓库根 `LICENSE` 一致。

| 来源 | 内容 | 许可 |
|---|---|---|
| `Motu-Z/FlClash` @ `6c52225a` `plugins/prism_ui` | 设计系统（Sidebar / Scaffold / Card / LineChart / ProportionBar / SegmentedControl / ListRow 等） | GPL-3.0，见 `third_party/prism_ui/LICENSE`；其内含 MIT / Apache-2.0 / BSD 改编部分，见 `third_party/prism_ui/NOTICE` |
| `Motu-Z/FlClash` @ `6c52225a` `plugins/dynamic_color` | 系统强调色 | GPL-3.0，见 `third_party/dynamic_color/LICENSE` |
| `Motu-Z/FlClash` @ `6c52225a` `lib/ui/{scaffold,list_item,nested_sheet,setting_text_card,icons}` | 通用组件与 132 个图标 | GPL-3.0 |
| 本仓库历史提交 `225303c` `src/Zentwik.Gui` | Windows runner、命名管道通道、帧协议、格式化 | 本仓库自有 |

未迁入：`lib/views/`、`lib/providers/`、`lib/models/`、`lib/database/`、`lib/l10n/`、
`core/`（Mihomo）与 `plugins/rust_api`——它们与代理业务绑定，与 Zentwik 无关。

## 构建

需要 Flutter 3.50+ / Dart 3.14+。

```bash
flutter pub get
flutter analyze
flutter test
flutter build windows --debug
```

### 插件符号链接（Windows 必读）

`dynamic_color` 是带原生代码的插件，`flutter build windows` 需要符号链接能力：

- 首选：打开「设置 → 系统 → 开发者选项 → 开发人员模式」。
- 或者用目录联接（junction）顶替，不需要开发者模式：

```powershell
$link = "src\Zentwik.Gui\windows\flutter\ephemeral\.plugin_symlinks\dynamic_color"
$target = (Resolve-Path "src\Zentwik.Gui\third_party\dynamic_color").Path
New-Item -ItemType Junction -Path $link -Target $target
```

拿不到强调色时界面回落到默认蓝，不影响其余功能。

## 联调

```bash
# 代理（模拟数据）
dotnet run --project src/Zentwik.Agent -- --fake

# 真机端到端（连接、取状态、订阅遥测）
ZENTWIK_LIVE=1 flutter test test/agent_pipe_live_test.dart
```

## 约定

- 写入类操作只回显服务端回读值；`success=false` 一律显示原因，不在本地假装成功。
- TDC/EDC 无回读通道：界面只说「SMU 已接受命令」，不说「已生效」。
- 进程下发必须带列表里的 `startTicks`，PID 会被复用。
- 文案集中在 `lib/l10n/ui_strings.dart` 与各页常量，不散落在控件里。
