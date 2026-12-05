namespace Zentwik.Cli;

public static class Help
{
    public static void Print(string? command)
    {
        switch (command)
        {
            case "plans":
                Console.WriteLine("""
                    zentwik plans <subcommand>

                      list                        列出方案
                      show <id>                   查看方案详情
                      apply <id> [--allow-raise]  应用方案并回读校验
                                                  含 TDC/EDC 且高于基准时须加 --allow-raise
                      revert <id>                 回退方案写入
                      delete <id>                 删除方案（被场景引用时拒绝）
                      save --file <path|->        从 JSON 保存方案
                      create --kind <kind> --id <id> --name <name>
                          cpuTuning  --core 核=CO值 ... [--fmax MHz] [--intel-voltage mV]
                                     [--power-fast W] [--power-slow W] [--power-tdc A] [--power-edc A]
                          power      --scheme GUID [--set 子组/设置/ac|dc=值 ...]
                          scheduling --rule 进程=掩码:优先级 ...
                    """);
                break;
            case "scenes":
                Console.WriteLine("""
                    zentwik scenes <subcommand>

                      list                        列出场景
                      show <id>                   查看场景详情
                      activate <id>               激活场景（手动优先）
                      deactivate                  停用当前场景并回退
                      enable <id> | disable <id>  启用或停用场景
                      delete <id>                 删除场景
                      save --file <path|->        从 JSON 保存场景
                      create --id <id> --name <name> --plan ID ... [--priority N]
                             [--exit-plan ID ...] [--trigger 类型[:参数] ...]
                      global                      查看场景全局总开关
                      on | off                    打开或关闭场景总开关（关闭时已生效的场景当场回退）

                    触发类型
                      process:<进程名>           该进程正在运行时生效
                      processExited:<进程名>     该进程退出那一刻切换过去，之后保持（不自动回退）
                      powerSource:ac|dc          交流或电池供电时生效
                      manual                     只能手动激活

                    多个 --trigger 同时给出时须全部成立；不给则按 manual。
                    场景里的 exitPlans 是退出方案：场景不再生效时应用，先回退本场景的写入再应用它。
                    """);
                break;
            case "monitor":
                Console.WriteLine("""
                    zentwik monitor [--count N] [--interval MS] [--sensor-interval MS] [--clocks] [--per-core]

                    订阅遥测。不带间隔参数时用 zentwik settings 里的值。
                      推送间隔    500–5000 ms
                      传感器间隔  500–30000 ms；两次读取之间沿用上一次温度、功耗与频率
                    --clocks 追加逐核频率（MHz，按 CCD 与核号列出）。数值是窗口内平均频率，
                             核心睡眠的时间也算在内；整窗睡眠的核不出现。单行的 clk 是最高一核的值。
                    --per-core 追加逐逻辑处理器占用率（0–100，索引是操作系统处理器序号，
                             含 SMT，与 --clocks 的核号不是同一编号）。

                    温度是封装 Tctl，功耗是封装能量计数器在相邻两次读取之间的平均值。
                    响应行里的 interval/sensors 是服务端实际生效的值，请求值可能被夹到上下限。
                    """);
                break;
            case "ledger":
                Console.WriteLine("""
                    zentwik ledger [release <target>]

                    列出状态账本；release 释放用户接管。
                    """);
                break;
            case "settings":
                Console.WriteLine("""
                    zentwik settings [--language zh-CN|zh-TW|en-US] [--theme dark|light]
                                     [--accent blue|violet|teal|amber] [--scale 0.8..1.6]
                                     [--monitor-interval MS] [--sensor-interval MS]

                    不带参数时读取当前设置。
                    监控间隔 500–5000 ms；传感器间隔 500–30000 ms。两个间隔只在这里持久化，
                    zentwik monitor 不带参数时按它们采样。
                    """);
                break;
            case "masks":
                Console.WriteLine("""
                    zentwik masks <subcommand>

                      list                                       列出掩码库
                      save [--id ID] --name <名称> --mask <0xHEX> [--type cpuSets|affinityMask]
                                                                 新建或按 Id 覆盖
                      delete --id ID                             删除掩码

                    名称按显示宽度算，上限 12（6 个中文或 12 个英文）；自建掩码最多 10 套。
                    """);
                break;
            case "boot":
                Console.WriteLine("""
                    zentwik boot [status|apply]

                    status  启动护栏状态与最近一次开机重放的结论
                    apply   手动重放已保存的调校（不受启动开关约束），成功后清空护栏计数
                    """);
                break;
            case "import":
                Console.WriteLine("""
                    zentwik import --dir <旧数据目录> [--dry-run]

                    导入旧版 %APPDATA%\Zentwik 的 plans.json / scenarios.json / masks.json /
                    schedules.json / tuning.json / ui-settings.json。按 Id 补缺，已存在的跳过。
                    """);
                break;
            case "power":
                Console.WriteLine("""
                    zentwik power <subcommand>

                      list                        列出 Windows 电源方案
                      create --template <GUID|balanced|saver|performance|ultimate> --name <name>
                                                  以模板派生新方案
                      activate --id <GUID>       切换系统活动方案（用户操作，不记账本）
                      rename --id <GUID> --name <name>
                                                  改方案显示名
                      delete --id <GUID> [--no-backup]
                                                  删除方案（默认先备份；内置拒删；活动方案先切走）
                      backup --id <GUID>          把方案的设置项与说明存成一份备份
                      backups                     列出已有备份
                      restore --backup <ID|路径>  从备份重建方案（新 GUID，名字冲突时自动加后缀）
                      policy                      读 AC/DC 详细策略（EPP、Boost、处理器状态、散热、
                                                  停泊、C-State、ASPM）
                      policy-set --item <项> --value <整数> [--ac] [--dc]
                                                  写一项策略；不给 --ac/--dc 时只改交流电那一份

                    备份写在服务的 power-backups 目录：一份 JSON 清单 + 一个可选的 .pow 原件。
                    恢复不会还原原 GUID，也不保证可见性——系统按当前策略决定新方案可不可见。

                    policy-set 的项名与允许范围
                      epp                0–100      能效偏好，越大越省电
                      boostMode          0–4        升频模式，部分主板只认 0/1
                      maxProcessorState  50–100     下限刻意收在 50：设更低会让整机卡到无法操作
                      minProcessorState  0–100
                      coolingPolicy      0–1        0 被动（先降频）1 主动（先加风扇）
                      coreParkingMin     0–100      100 = 不停泊
                      idleDisable        0–1        1 = 禁用空闲（关 C-State），沿用系统语义
                      aspm               0–2        PCIe 链路电源管理

                    写完会重新激活一次当前方案：只改存储值系统不会立刻按新值调度。
                    """);
                break;
            case "fmax":
                Console.WriteLine("""
                    zentwik fmax <subcommand>

                      probe                       探测固件允许的 FMax 窗口（MHz）

                    做法：写一个极低值和一个极高值，回读得到固件钳制后的上下限，随后还原原值。
                    读不到「默认 Boost」，所以只能靠钳制行为反推；若平台对越界值直接拒绝，会报 unsupported。
                    """);
                break;
            case "powerlimit":
                Console.WriteLine("""
                    zentwik powerlimit <subcommand>

                      get                         读取当前生效上限与出厂熔断值
                      set --fast <W> --slow <W>   写入功耗上限，至少给一项
                          [--tdc <A>] [--edc <A>] [--allow-raise]
                                                  TDC/EDC 高于基准时须加 --allow-raise
                      baseline --tdc <A> --edc <A> 声明 TDC/EDC 基线（请求值，非回读值）
                          [--clear]               清除已声明的基线

                    当前值来自 PM 表；FAST/SLOW 写入后回读校验，TDC/EDC 无回读通道，只表示 SMU 已接受命令，
                    无法确认值是否生效。把 TDC/EDC 抬到声明基线/熔断值之上需要 --allow-raise 显式确认。
                    请求值与回读值不符时两个数都会列出：固件可能把写入值折算成 CPU 份额，以回读值为准。
                    需先在设置里打开「硬件功耗墙」开关。
                    """);
                break;
            case "tuning":
                Console.WriteLine("""
                    zentwik tuning [--intel]

                    读取 CPU 调校通道状态与逐核电压偏移；--intel 读取 Intel 的电压偏移与睿频上限。不可用时给出原因。
                    清零请用 zentwik reset tuning。
                    """);
                break;
            case "reset":
                Console.WriteLine("""
                    zentwik reset <subcommand>

                      tuning      安全清零：所有核 CO 归 0、FMax 归 0，并丢掉账本里的对应记录
                      state --yes 出厂重置：清空方案、场景、账本、掩码与功耗墙基线（设置保留）

                    reset tuning 用于「调过头了想立刻回到默认」，写完会回读确认；
                    reset state 会删除配置，必须加 --yes 才执行。
                    """);
                break;
            case "doctor":
                Console.WriteLine("""
                    zentwik doctor

                    输出运行模式、路径、模块状态与最近错误。
                    """);
                break;
            case "bundle":
                Console.WriteLine("""
                    zentwik bundle [--out 路径]

                    把状态、能力、模块、方案、场景、账本、调校读数、诊断与最近 200 条日志打成单个 zip，
                    并尽量附加数据目录里的 state.json 与 service 日志文件（读不到会写在 summary.txt 里）。
                    只读命令，不触发任何硬件写入。不传 --out 时写到当前目录。
                    """);
                break;
            default:
                PrintGlobal();
                break;
        }
    }

    public static void PrintGlobal()
    {
        Console.WriteLine("""
            zentwik — Zentwik 服务命令行

            用法
              zentwik <command> [options]

            命令
              status                    服务状态与能力概览
              caps                      能力清单
              monitor                   持续采样 CPU 与内存
              tuning                    读取 CPU 电压偏移
              plans                     方案管理
              scenes                    场景管理
              ledger                    状态账本
              power                     Windows 电源方案与 AC/DC 策略管理
              powerlimit                硬件功耗墙读写
              settings                  界面与语言设置
              masks                     自定义掩码库
              boot                      启动护栏状态与手动重放调校
              import                    导入旧版配置
              reset                     硬件清零 / 出厂重置
              doctor                    诊断信息
              logs [--level L] [--export 路径]  最近日志 / 导出日志
              bundle [--out 路径]       一键打包诊断材料（zip）
              help [command]            帮助
              version                   版本

            全局参数
              --json                    机器可读输出
              --pipe NAME               管道名
              -h, --help                帮助

            退出码
              0 成功   1 代理不可用   2 用法错误   3 操作失败
              4 能力不可用   5 超时   6 部分成功
            """);
    }
}
