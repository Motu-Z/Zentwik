namespace Zentwik.Contracts.Model;

/// <summary>
/// 用户设置。外观项由客户端自用，行为项由 Agent 启动路径消费；两者同一个文件、同一条 <c>settings.set</c>。
/// </summary>
public sealed record UserSettings
{
    public string Language { get; init; } = "zh-CN";

    public string Theme { get; init; } = "dark";

    public string Accent { get; init; } = "blue";

    public double UiScale { get; init; } = 1d;

    /// <summary>监控推送间隔。值越小时看到的刷新越快，但推送本身与采样成本同步上升。</summary>
    public int MonitorIntervalMs { get; init; } = UserSettingsRules.DefaultMonitorIntervalMs;

    /// <summary>CPU 温度与封装功耗的读取间隔。读硬件比读系统计数器贵，单独可调。</summary>
    public int SensorIntervalMs { get; init; } = UserSettingsRules.DefaultSensorIntervalMs;

    // ---------- 启动与后台 ----------

    /// <summary>开机静默把已保存的调校写回 SMU。</summary>
    public bool AutoApplyTuning { get; init; } = true;

    /// <summary>连续多次「写入后没走完」时跳过本次开机调校。数据一分不删。</summary>
    public bool SmartAntiBrick { get; init; } = true;

    /// <summary>睡眠/休眠恢复后重新下发调校：SMU 寄存器在 S3 会被清回默认。</summary>
    public bool SmartHibernateAware { get; init; } = true;

    /// <summary>后台按规则给新进程自动调度。</summary>
    public bool WatchProcesses { get; init; } = true;

    /// <summary>
    /// 场景全局总开关。关闭后自动评估完全停止，已生效的场景当场回退；
    /// 场景配置本身一分不删，重新打开即恢复。
    /// </summary>
    public bool ScenesEnabled { get; init; } = true;

    /// <summary>
    /// 硬件功耗墙（PPT FAST/SLOW、TDC、EDC）写入开关。默认关闭：
    /// 这是唯一会绕出厂功耗限制的功能，必须由用户显式承担风险。
    /// </summary>
    public bool PowerLimitsEnabled { get; init; }

    /// <summary>开机自启形态，线上取 <see cref="UserSettingsRules.Startups"/> 之一。</summary>
    public string Startup { get; init; } = UserSettingsRules.StartupServiceTray;

    /// <summary>关闭主窗口的行为，线上取 <see cref="UserSettingsRules.CloseBehaviors"/> 之一。</summary>
    public string CloseBehavior { get; init; } = UserSettingsRules.CloseTray;

    /// <summary>提示停留秒数。</summary>
    public int ToastDurationSeconds { get; init; } = UserSettingsRules.DefaultToastSeconds;

    /// <summary>出错时用系统气泡提示（非阻塞）。错误仍完整写进日志页。</summary>
    public bool ErrorBubble { get; init; } = true;

    /// <summary>托盘成功后提示。</summary>
    public bool NotifyOnTraySuccess { get; init; }

    /// <summary>界面显示小字提示。</summary>
    public bool ShowHintText { get; init; } = true;
}

public static class UserSettingsRules
{
    public static readonly string[] Languages = ["zh-CN", "zh-TW", "en-US"];

    public static readonly string[] Themes = ["dark", "light"];

    public static readonly string[] Accents = ["blue", "violet", "teal", "amber"];

    public const string StartupNone = "None";

    public const string StartupServiceOnly = "WorkerOnly";

    public const string StartupServiceTray = "WorkerWithTray";

    public const string StartupServiceWindow = "WorkerWithUI";

    /// <summary>沿用旧版字面量：换名字等于让老客户端的取值失去意义。</summary>
    public static readonly string[] Startups =
        [StartupNone, StartupServiceOnly, StartupServiceTray, StartupServiceWindow];

    public const string CloseExit = "Exit";

    public const string CloseTray = "Tray";

    public const string CloseWorkerOnly = "WorkerOnly";

    public static readonly string[] CloseBehaviors = [CloseExit, CloseTray, CloseWorkerOnly];

    public const double MinScale = 0.8d;

    public const double MaxScale = 1.6d;

    /// <summary>推送间隔下限 500 ms：2Hz 已超出界面可辨范围，再快只是按倍数烧采样与 IPC。</summary>
    public const int MinMonitorIntervalMs = 500;

    public const int MaxMonitorIntervalMs = 5000;

    public const int DefaultMonitorIntervalMs = 1000;

    /// <summary>传感器上限 30 秒：温度与功耗是慢变量，更慢就该改成按需读取而不是常驻订阅。</summary>
    public const int MinSensorIntervalMs = 500;

    public const int MaxSensorIntervalMs = 30000;

    public const int DefaultSensorIntervalMs = 1000;

    public const int MinToastSeconds = 1;

    public const int MaxToastSeconds = 30;

    public const int DefaultToastSeconds = 3;

    /// <summary>
    /// 加载状态文件时用：STJ 对缺失的数值属性填 0，不能把 0 当作"用户把间隔调成 0"。
    /// 越界值同样回落默认——新增设置项不能让旧状态文件加载失败。
    /// </summary>
    public static UserSettings Normalize(UserSettings settings) => settings with
    {
        MonitorIntervalMs = settings.MonitorIntervalMs is < MinMonitorIntervalMs or > MaxMonitorIntervalMs
            ? DefaultMonitorIntervalMs
            : settings.MonitorIntervalMs,
        SensorIntervalMs = settings.SensorIntervalMs is < MinSensorIntervalMs or > MaxSensorIntervalMs
            ? DefaultSensorIntervalMs
            : settings.SensorIntervalMs,
        ToastDurationSeconds = settings.ToastDurationSeconds is < MinToastSeconds or > MaxToastSeconds
            ? DefaultToastSeconds
            : settings.ToastDurationSeconds,
        // 字符串项缺失时是 null，不能落成空串；不认识的值回落默认而不是拒绝加载。
        Startup = MatchOr(Startups, settings.Startup, StartupServiceTray),
        CloseBehavior = MatchOr(CloseBehaviors, settings.CloseBehavior, CloseTray),
    };

    /// <summary>外观与采样间隔。非法值整条拒绝：静默修正会让界面显示与实际生效不一致。</summary>
    public static bool TryApply(
        UserSettings current,
        string? language,
        string? theme,
        string? accent,
        double? uiScale,
        out UserSettings updated,
        out string? error,
        int? monitorIntervalMs = null,
        int? sensorIntervalMs = null)
    {
        updated = current;
        error = null;

        if (language is not null)
        {
            var match = Languages.FirstOrDefault(l => string.Equals(l, language, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                error = $"不支持的语言：{language}";
                return false;
            }

            updated = updated with { Language = match };
        }

        if (theme is not null)
        {
            var match = Themes.FirstOrDefault(t => string.Equals(t, theme, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                error = $"不支持的主题：{theme}";
                return false;
            }

            updated = updated with { Theme = match };
        }

        if (accent is not null)
        {
            var match = Accents.FirstOrDefault(a => string.Equals(a, accent, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                error = $"不支持的强调色：{accent}";
                return false;
            }

            updated = updated with { Accent = match };
        }

        if (uiScale is not null)
        {
            if (uiScale is < MinScale or > MaxScale)
            {
                error = $"界面缩放超出范围 {MinScale}–{MaxScale}。";
                return false;
            }

            updated = updated with { UiScale = Math.Round(uiScale.Value, 2) };
        }

        if (monitorIntervalMs is not null)
        {
            if (monitorIntervalMs is < MinMonitorIntervalMs or > MaxMonitorIntervalMs)
            {
                error = $"监控间隔超出范围 {MinMonitorIntervalMs}–{MaxMonitorIntervalMs} ms。";
                return false;
            }

            updated = updated with { MonitorIntervalMs = monitorIntervalMs.Value };
        }

        if (sensorIntervalMs is not null)
        {
            if (sensorIntervalMs is < MinSensorIntervalMs or > MaxSensorIntervalMs)
            {
                error = $"传感器间隔超出范围 {MinSensorIntervalMs}–{MaxSensorIntervalMs} ms。";
                return false;
            }

            updated = updated with { SensorIntervalMs = sensorIntervalMs.Value };
        }

        return true;
    }

    /// <summary>启动与后台行为。与 <see cref="TryApply"/> 分开，避免一个二十参数的方法。</summary>
    public static bool TryApplyBehavior(
        UserSettings current,
        string? startup,
        string? closeBehavior,
        bool? autoApplyTuning,
        bool? smartAntiBrick,
        bool? smartHibernateAware,
        bool? watchProcesses,
        bool? powerLimitsEnabled,
        bool? errorBubble,
        bool? notifyOnTraySuccess,
        bool? showHintText,
        out UserSettings updated,
        out string? error,
        int? toastDurationSeconds = null,
        bool? scenesEnabled = null)
    {
        updated = current;
        error = null;

        if (startup is not null)
        {
            var match = Startups.FirstOrDefault(s => string.Equals(s, startup, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                error = $"不支持的启动形态：{startup}";
                return false;
            }

            updated = updated with { Startup = match };
        }

        if (closeBehavior is not null)
        {
            var match = CloseBehaviors.FirstOrDefault(c => string.Equals(c, closeBehavior, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                error = $"不支持的关闭行为：{closeBehavior}";
                return false;
            }

            updated = updated with { CloseBehavior = match };
        }

        if (toastDurationSeconds is not null)
        {
            if (toastDurationSeconds is < MinToastSeconds or > MaxToastSeconds)
            {
                error = $"提示时长超出范围 {MinToastSeconds}–{MaxToastSeconds} 秒。";
                return false;
            }

            updated = updated with { ToastDurationSeconds = toastDurationSeconds.Value };
        }

        updated = updated with
        {
            AutoApplyTuning = autoApplyTuning ?? current.AutoApplyTuning,
            SmartAntiBrick = smartAntiBrick ?? current.SmartAntiBrick,
            SmartHibernateAware = smartHibernateAware ?? current.SmartHibernateAware,
            WatchProcesses = watchProcesses ?? current.WatchProcesses,
            PowerLimitsEnabled = powerLimitsEnabled ?? current.PowerLimitsEnabled,
            ScenesEnabled = scenesEnabled ?? current.ScenesEnabled,
            ErrorBubble = errorBubble ?? current.ErrorBubble,
            NotifyOnTraySuccess = notifyOnTraySuccess ?? current.NotifyOnTraySuccess,
            ShowHintText = showHintText ?? current.ShowHintText,
        };

        return true;
    }

    private static string MatchOr(string[] allowed, string? value, string fallback) =>
        value is null
            ? fallback
            : allowed.FirstOrDefault(item => string.Equals(item, value, StringComparison.OrdinalIgnoreCase)) ?? fallback;
}
