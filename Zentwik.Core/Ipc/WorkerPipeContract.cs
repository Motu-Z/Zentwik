using System.Text;

namespace Zentwik.Core.Ipc
{
    /// <summary>UI 进程与 Worker 进程之间的管道契约。单行而不是定长帧：管道是字节流，没有消息边界，靠换行切分是最省事的边界定义， 代价是消息体里不能出现裸换行 —— JSON 序列化会把换行转义成 <c>\n</c>，天然满足。</summary>
    public static class WorkerPipeContract
    {
        /// <summary>协议版本。不匹配一律拒绝，不做兼容降级；两端都用 ValidateVersion，不得自行比较整数。</summary>
        public const int ProtocolVersion = 25;

        /// <summary>
        /// 版本不一致时返回给对端的固定文案。用户看到的第一句话，不随上下文变化。
        /// </summary>
        public const string VersionMismatchMessage = "UI 与 Worker 版本不一致，请重新安装";

        /// <summary>单条消息上限（512 KB）。</summary>
        public const int MaxMessageBytes = 512 * 1024;

        /// <summary>
        /// 管道名（不含 <c>\\.\pipe\</c> 前缀，该前缀由 NamedPipe 类型自己拼）。
        /// </summary>
        public const string PipeName = "Zentwik.Worker";

        /// <summary>Worker 单实例互斥体名。</summary>
        public const string WorkerMutexName = @"Global\Zentwik.Worker.SingleInstance";

        /// <summary>UI 侧的单实例激活管道。反向使用：Worker 托盘用它叫醒或关掉界面。</summary>
        public const string UiActivatePipeName = "Zentwik.UI.Activate";

        /// <summary>激活指令：显示主窗口。</summary>
        public const string UiActivateShow = "show";

        /// <summary>激活指令：界面退出（后台服务继续运行）。</summary>
        public const string UiActivateExit = "exit";

        /// <summary>连通性探测。不产生副作用，可被 UI 高频调用。</summary>
        public const string CommandPing = "ping";

        /// <summary>请求 Worker 优雅退出（刷日志、停监听、释放互斥体）。</summary>
        public const string CommandShutdown = "shutdown";

        /// <summary>注册开机自启（创建计划任务 ZentwikAutoStart）。</summary>
        public const string CommandRegisterAutoStart = "register-autostart";

        /// <summary>注销开机自启（删除同名计划任务）。注销失败会让「关掉自启后仍随机启动」，因此失败必须 原样回传，不得吞掉。</summary>
        public const string CommandUnregisterAutoStart = "unregister-autostart";

        /// <summary>请求 Worker 主动拉起 UI 进程。其余组合（自启关闭、自启仅启动 UI、用户手动启动）Worker 一律不主动拉 UI。</summary>
        public const string CommandOpenUi = "open-ui";

        /// <summary>应用调校；Payload = 方案 Id（非方案名）。</summary>
        public const string CommandApplyTuning = "apply-tuning";

        /// <summary>查询 SMU 可用状态。</summary>
        public const string CommandQuerySmuStatus = "query-smu-status";

        /// <summary>查询模块与能力快照。不得按处理器厂商名推断功能是否存在。</summary>
        public const string CommandQueryCapabilities = "query-capabilities";

        /// <summary>从硬件读回当前调校值（只读，绝不写 SMU）。status 只回答「能不能写」（IsAvailable / LastError，不触发探测）；</summary>
        public const string CommandQuerySmuSnapshot = "query-smu-snapshot";

        /// <summary>读取 Intel 调校现状（只读，不写 MSR）。</summary>
        public const string CommandQueryIntelTuning = "query-intel-tuning";

        /// <summary>写入 Intel 电压偏移与睿频上限。</summary>
        public const string CommandApplyIntelTuning = "apply-intel-tuning";

        /// <summary>读当前生效的功耗上限（只读，不写 SMU）。</summary>
        public const string CommandQueryPowerLimit = "query-power-limit";

        /// <summary>写功耗墙（RSMU DPTC：FAST / SLOW / TDC / EDC）。值只在本会话有效：固件重启后复位，不能对外宣称「重启后仍生效」。</summary>
        public const string CommandApplyPowerLimit = "apply-power-limit";


        /// <summary>查询某一类方案（调校 / 调度 / 电源）的列表与生效项。</summary>
        public const string CommandQueryPlans = "query-plans";

        /// <summary>一次问出三类方案各自当前生效的 Id。</summary>
        public const string CommandQueryActivePlans = "query-active-plans";

        /// <summary>新建或覆盖一份方案。调校页的值可能还没应用，必须由界面送上来；</summary>
        public const string CommandSavePlan = "save-plan";

        /// <summary>删除一份方案；Payload = {"kind":…,"id":"…"}。</summary>
        public const string CommandDeletePlan = "delete-plan";

        /// <summary>给方案改名。改名不改 Id —— 场景规则引用的是 Id。</summary>
        public const string CommandRenamePlan = "rename-plan";

        /// <summary>应用一份方案：把它的内容下发到本类对应的那一块。</summary>
        public const string CommandApplyPlan = "apply-plan";

        /// <summary>查询当前进程列表（含调度规则命中情况）。</summary>
        public const string CommandQueryProcesses = "query-processes";

        /// <summary>解除 CPU Set 绑定，把目标进程恢复成由系统默认调度。</summary>
        public const string CommandClearAllSchedules = "clear-all-schedules";

        /// <summary>取回 Worker 侧日志快照。统计是本次运行累计，界面拿它显示右侧栏的数字 —— 列表只给最近 200 条，不能用条数当总数。</summary>
        public const string CommandSnapshotLogs = "snapshot-logs";

        /// <summary>清空 Worker 的内存日志缓冲与已落盘的日志文件。</summary>
        public const string CommandClearLogs = "clear-logs";

        /// <summary>新增或覆盖一条进程调度规则。</summary>
        public const string CommandSaveSchedulingRule = "save-scheduling-rule";

        /// <summary>删除一条调度规则。按名字删只在「用户不会改名字」的前提下成立。</summary>
        public const string CommandDeleteSchedulingRule = "delete-scheduling-rule";

        /// <summary>查询全部调度规则。</summary>
        public const string CommandQuerySchedulingRules = "query-scheduling-rules";

        /// <summary>查询全部自定义核心掩码。<c>save-scheduling-rule</c> 的 <c>targetType=mask</c> 要求传掩码 **Id**， 而 Id 只有持有 <c>masks.json</c> 的这一侧知道。</summary>
        public const string CommandQueryMasks = "query-masks";

        /// <summary>新增或按 Id 覆盖一套自定义掩码。界面自己判一遍只是提前提示，真正的关卡必须在持有唯一主副本的这一侧 —— 否则绕过界面（以后的导入 / 迁移）就能写进第十一套。</summary>
        public const string CommandSaveMask = "save-mask";

        /// <summary>删除一套自定义掩码。</summary>
        public const string CommandDeleteMask = "delete-mask";

        /// <summary>查询一个掩码被多少处引用（当前规则集与已保存的调度方案）。</summary>
        public const string CommandQueryMaskUsage = "query-mask-usage";

        /// <summary>查询本机 CPU 拓扑（掩码网格要按真实核关系生成）。</summary>
        public const string CommandQueryCpuTopology = "query-cpu-topology";

        /// <summary>查询全部场景规则。</summary>
        public const string CommandQueryScenarioRules = "query-scenario-rules";

        /// <summary>新增或覆盖一条场景规则。非空 <c>id</c> 必须是已存在的规则，否则失败（不静默改写成新建）。</summary>
        public const string CommandSaveScenarioRule = "save-scenario-rule";

        /// <summary>删除一条场景规则。</summary>
        public const string CommandDeleteScenarioRule = "delete-scenario-rule";

        /// <summary>查询场景自动切换的总闸状态。</summary>
        public const string CommandQueryScenarioState = "query-scenario-state";

        /// <summary>场景自动切换总闸；Worker 据此决定是否订阅进程 / 电源事件。</summary>
        public const string CommandSetScenarioEnabled = "set-scenario-enabled";

        /// <summary>读取当前电源策略（EPP / Boost / 最大处理器状态 / C-State / ASPM）。</summary>
        public const string CommandQueryPowerPolicy = "query-power-policy";

        /// <summary>修改电源策略（增量语义：只改 Payload 里出现的项）。必须对同一方案再调 <c>PowerSetActiveScheme</c>，电源管理器才会重新加载。</summary>
        public const string CommandApplyPowerPolicy = "apply-power-policy";

        /// <summary>把方案里八项 × AC/DC 写回系统默认值。默认值只在方案性格（内置的平衡 / 节能 / 高性能）上存在。</summary>
        public const string CommandRestorePowerDefaults = "restore-power-defaults";

        /// <summary>把方案八项写回「上次应用之前」的取值。前值在第一次应用前记录，没有记录时不做事。</summary>
        public const string CommandRestorePowerPrevious = "restore-power-previous";

        /// <summary>从 .pow 文件导入一份方案，并把它当时的八项取值记成基线（恢复默认优先用它）。</summary>
        public const string CommandImportPowerScheme = "import-power-scheme";

        /// <summary>列出本机全部电源方案。方案 GUID 随机器而变：只有「平衡 / 高性能 / 节能」三个是 Windows 内置的， 「卓越性能」默认隐藏、需要手动开启，OEM 还会预置自己的方案。</summary>
        public const string CommandQueryPowerSchemes = "query-power-schemes";

        /// <summary>切换当前活动的电源方案。合成一条会让「只想切方案」的调用也必须带一份改值请求， 而改值请求一旦为空又会触发「没有要修改的字段」。</summary>
        public const string CommandSetActivePowerScheme = "set-active-power-scheme";

        /// <summary>新建电源方案：以某个模板派生一份，改名后立即设为活动方案。</summary>
        public const string CommandCreatePowerScheme = "create-power-scheme";

        /// <summary>改电源方案的显示名。</summary>
        public const string CommandRenamePowerScheme = "rename-power-scheme";

        /// <summary>删除电源方案；响应带回重新枚举的列表与活动 GUID。</summary>
        public const string CommandDeletePowerScheme = "delete-power-scheme";

        /// <summary>读取界面设置（自启形态 / 关闭行为 / 三个后台开关 / 提示时长）。</summary>
        public const string CommandQueryUiSettings = "query-ui-settings";

        /// <summary>写入界面设置（增量：只改 Payload 里出现的字段）。</summary>
        public const string CommandSaveUiSettings = "save-ui-settings";

        /// <summary>把调校恢复成默认安全参数（逐核 CO = 0、FMax = 0，并下发一次）。</summary>
        public const string CommandResetTuningSafe = "reset-tuning-safe";

        /// <summary>清除全部用户数据（方案 / 调度规则 / 掩码 / 场景 / 日志 / 界面设置）。</summary>
        public const string CommandFactoryReset = "factory-reset";

        /// <summary>读取启动护栏状态（连续异常启动次数 / 是否已触发拦截）。这个计数只有 Worker 知道（它写在 boot-guard.json），界面要显示真实值 而不是写死 0，就必须问一次。</summary>
        public const string CommandQueryBootGuard = "query-boot-guard";

        /// <summary>两端共用的编码。</summary>
        public static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

        /// <summary>版本协商的唯一入口。</summary>
        public static bool ValidateVersion(int received, out string error)
        {
            if (received == ProtocolVersion)
            {
                error = string.Empty;
                return true;
            }

            error = VersionMismatchMessage;
            return false;
        }

        /// <summary>构造「版本不一致」这一条失败响应。</summary>
        public static PipeResponse VersionMismatchResponse() => new()
        {
            Version = ProtocolVersion,
            Success = false,
            Message = VersionMismatchMessage,
            Payload = null
        };
    }
}
