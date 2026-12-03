using System.Text.Json.Serialization;

namespace Zentwik.Contracts.Legacy;

/// <summary>
/// 旧版（main 分支 WPF 前端 + Worker）在 <c>%APPDATA%\Zentwik</c> 落下的配置文件形状。
/// 只为一次性导入而存在，字段名必须保持 PascalCase 原样：旧文件的键没有命名策略。
/// </summary>
/// <remarks>
/// 枚举在旧文件里是数字（源生成上下文没挂字符串转换器），所以这里一律用 int 承载，
/// 由 <see cref="LegacyEnums"/> 翻译。写死枚举顺序反而会因为将来对不上而静默错位。
/// </remarks>
public sealed class LegacyPlanFile
{
    public List<LegacyPlanEntry> Plans { get; set; } = [];
}

public sealed class LegacyPlanEntry
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    /// <summary>0 调校 / 1 调度 / 2 电源。</summary>
    public int Kind { get; set; }

    public string? UpdatedAt { get; set; }

    public int[] CurveOptimizer { get; set; } = [];

    public long FMaxMHz { get; set; }

    public List<LegacyScheduleRule> ScheduleRules { get; set; } = [];

    public string? PowerSchemeGuid { get; set; }

    public string? PowerSchemeName { get; set; }
}

public sealed class LegacyScheduleFile
{
    public List<LegacyScheduleRule> Rules { get; set; } = [];
}

public sealed class LegacyScheduleRule
{
    public string? Id { get; set; }

    /// <summary>进程名（如 <c>msedge.exe</c>）。</summary>
    public string? Name { get; set; }

    /// <summary>0 无 / 3 按掩码。旧版只有这两档。</summary>
    public int Target { get; set; }

    public string? MaskId { get; set; }

    /// <summary>掩码快照，十六进制文本。掩码被删后仍能按它下发。</summary>
    public string? TargetMask { get; set; }

    public string? Path { get; set; }

    public string? MaskName { get; set; }

    public string? Priority { get; set; }

    /// <summary>0 CPU Sets / 1 关联掩码。</summary>
    public int BindType { get; set; }

    public bool Enabled { get; set; } = true;

    public string? Label { get; set; }
}

public sealed class LegacyMaskEntry
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public string? Mask { get; set; }

    /// <summary>0 CPU Sets / 1 关联掩码。</summary>
    public int Type { get; set; }

    public bool Preset { get; set; }
}

public sealed class LegacyScenarioFile
{
    public bool Enabled { get; set; } = true;

    public List<LegacyScenarioRule> Rules { get; set; } = [];
}

public sealed class LegacyScenarioRule
{
    public string? Id { get; set; }

    /// <summary>0 进程运行 / 1 电池 / 2 交流 / 3 进程退出。</summary>
    public int Trigger { get; set; }

    public string? Argument { get; set; }

    public string? ProfileId { get; set; }

    public string? MaskId { get; set; }

    public string? PowerSchemeId { get; set; }

    public int Priority { get; set; }

    public bool Enabled { get; set; } = true;
}

public sealed class LegacyTuningFile
{
    public int[] CurveOptimizer { get; set; } = [];

    public long FMaxMHz { get; set; }

    public long FMaxBaselineMHz { get; set; }

    public string? AppliedAt { get; set; }
}

public sealed class LegacyUiSettingsFile
{
    public bool SmartAntiBrick { get; set; } = true;

    public bool SmartHibernateAware { get; set; } = true;

    public int ToastDurationSeconds { get; set; } = 3;

    /// <summary>0 不自启 / 1 仅服务 / 2 服务+托盘 / 3 服务+窗口。</summary>
    public int Startup { get; set; } = 2;

    /// <summary>0 收进托盘 / 1 全部退出 / 2 只关窗口。</summary>
    public int CloseBehavior { get; set; }

    public bool AutoApplyTuning { get; set; } = true;

    public bool WatchProcesses { get; set; } = true;

    public bool ErrorBubble { get; set; } = true;

    public bool NotifyOnTraySuccess { get; set; }

    public bool ShowHintText { get; set; } = true;
}

/// <summary>旧文件里的数字枚举 → 新版的线上字面量。</summary>
public static class LegacyEnums
{
    public static string Startup(int value) => value switch
    {
        1 => "WorkerOnly",
        2 => "WorkerWithTray",
        3 => "WorkerWithUI",
        _ => "None",
    };

    public static string CloseBehavior(int value) => value switch
    {
        1 => "Exit",
        2 => "WorkerOnly",
        _ => "Tray",
    };

    public static string MaskType(int value) => value == 1 ? "affinityMask" : "cpuSets";
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(LegacyPlanFile))]
[JsonSerializable(typeof(LegacyScheduleFile))]
[JsonSerializable(typeof(LegacyMaskEntry[]))]
[JsonSerializable(typeof(LegacyScenarioFile))]
[JsonSerializable(typeof(LegacyTuningFile))]
[JsonSerializable(typeof(LegacyUiSettingsFile))]
public sealed partial class LegacyJson : JsonSerializerContext;
