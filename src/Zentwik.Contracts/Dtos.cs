namespace Zentwik.Contracts.Dto;

/// <summary>能力状态字符串常量。与 <c>Zentwik.Domain.Capabilities.CapabilityState</c> 一一对应。</summary>
public static class CapabilityStates
{
    public const string Unavailable = "unavailable";
    public const string Installed = "installed";
    public const string Enabled = "enabled";
    public const string Loaded = "loaded";
    public const string Running = "running";
    public const string Degraded = "degraded";
    public const string Failed = "failed";
}

public sealed record CapabilityDto(
    string Id,
    string State,
    string? Detail,
    IReadOnlyList<string> Requires);

/// <summary>
/// 一帧遥测。ProcessorUtilization 是逐逻辑处理器的占用率（索引即操作系统处理器序号，与 CoreClocks 的核号不是同一编号）；
/// 它每拍都读，CoreClocks 按传感器间隔读，两段节奏不同所以分开。
/// </summary>
public sealed record TelemetryDto(
    DateTimeOffset Timestamp,
    double CpuTotalPercent,
    ulong MemoryTotalBytes,
    ulong MemoryAvailableBytes,
    int ProcessCount,
    int ProcessorCount,
    double? TemperatureCelsius = null,
    double? PackagePowerWatts = null,
    string? SensorDetail = null,
    IReadOnlyList<TelemetryCoreClockDto>? CoreClocks = null,
    IReadOnlyList<double>? ProcessorUtilization = null);

/// <summary>
/// 一个物理核在采样窗口内的平均频率。Ccd 与 Core 是 SMU 核掩码字段，与 CO 的核编号同源。
/// 睡眠核不出现在列表里，客户端不能把它当作 0 MHz。
/// </summary>
public sealed record TelemetryCoreClockDto(int Ccd, int Core, double Megahertz);

public sealed record ServiceStatusDto(
    string Version,
    int ProtocolVersion,
    string MachineName,
    bool Elevated,
    bool RunningAsService,
    bool Simulated,
    int ProcessorCount,
    int PhysicalCoreCount,
    int ProcessorGroups,
    DateTimeOffset StartedAt,
    long UptimeSeconds,
    string DataDirectory,
    string? ActiveSceneId,
    int PlanCount,
    int SceneCount,
    int LedgerEntryCount);

public sealed record PlanSummaryDto(
    string Id,
    string Kind,
    string Name,
    int Revision,
    string State,
    DateTimeOffset? AppliedAt,
    bool PersistsAcrossReboot,
    string? Outcome);

public sealed record SceneSummaryDto(
    string Id,
    string Name,
    int Priority,
    bool Enabled,
    IReadOnlyList<string> TargetPlanIds,
    DateTimeOffset? LastActivatedAt,
    bool Active,
    string? LastOutcome);

public sealed record SettingsDto(
    string Language,
    string Theme,
    string Accent,
    double UiScale,
    int MonitorIntervalMs,
    int SensorIntervalMs,
    bool AutoApplyTuning,
    bool SmartAntiBrick,
    bool SmartHibernateAware,
    bool WatchProcesses,
    bool PowerLimitsEnabled,
    bool ScenesEnabled,
    string Startup,
    string CloseBehavior,
    int ToastDurationSeconds,
    bool ErrorBubble,
    bool NotifyOnTraySuccess,
    bool ShowHintText);

/// <summary>部分更新：null 字段表示不修改。</summary>
public sealed record SettingsPatch(
    string? Language,
    string? Theme,
    string? Accent,
    double? UiScale,
    int? MonitorIntervalMs = null,
    int? SensorIntervalMs = null,
    string? Startup = null,
    string? CloseBehavior = null,
    bool? AutoApplyTuning = null,
    bool? SmartAntiBrick = null,
    bool? SmartHibernateAware = null,
    bool? WatchProcesses = null,
    bool? PowerLimitsEnabled = null,
    bool? ScenesEnabled = null,
    bool? ErrorBubble = null,
    bool? NotifyOnTraySuccess = null,
    bool? ShowHintText = null,
    int? ToastDurationSeconds = null);

/// <summary>SensorIntervalMs 为 null 时用设置里的值。</summary>
public sealed record SubscriptionRequest(int IntervalMs, int? SensorIntervalMs = null);

/// <summary>返回实际生效的间隔：请求值可能被抬到下限，客户端须按这里算超时。</summary>
public sealed record SubscriptionAck(int IntervalMs, int SensorIntervalMs = 0);

public sealed record EmptyPayload;

public sealed record IdRequest(string Id);

/// <summary>方案应用请求。AllowRaise 只对含 TDC/EDC 的 CPU 调校方案有意义。</summary>
public sealed record PlanApplyRequest(string Id, bool AllowRaise = false);

/// <summary>Level 为 null 表示不过滤（info / warn / error）。</summary>
public sealed record LogRequest(int Limit, string? Level = null);

/// <summary>导出日志。Path 为空时写到数据目录的 logs/exports 下，由服务端决定文件名。</summary>
public sealed record LogExportRequest(string? Path = null, string? Level = null, int Limit = 2000);

public sealed record LogExportResultDto(string Path, int Lines, long Bytes);

/// <summary>
/// 一个 Windows 电源方案。Guid 是系统标识，Name 是显示名。
/// Visible=false 表示方案存在且可读写，但不出现在枚举里（需激活才短暂可见）。
/// </summary>
public sealed record PowerSchemeDto(Guid Guid, string Name, bool Active, bool BuiltIn, bool Visible);

/// <summary>以模板派生新方案：Template 可为内置 GUID 或现有方案 GUID。</summary>
public sealed record PowerSchemeCreateRequest(Guid Template, string Name);

/// <summary>改名：Guid 定位方案，Name 是新显示名。</summary>
public sealed record PowerSchemeNameRequest(Guid Guid, string Name);

/// <summary>按 GUID 定位一个电源方案。</summary>
public sealed record PowerSchemeTarget(Guid Guid);

/// <summary>删除电源方案。NoBackup=true 表示不留备份（默认留）。</summary>
public sealed record PowerSchemeDeleteRequest(Guid Guid, bool NoBackup = false);

/// <summary>删除结果：Backup 为删除前自动生成的备份，--no-backup 时为 null。</summary>
public sealed record PowerSchemeDeleteResultDto(Guid Guid, bool Deleted, PowerSchemeBackupDto? Backup);

/// <summary>
/// 一份方案备份。Id 即备份文件名，用它恢复；PortablePath 是附带的 .pow 原件，可能为 null。
/// Visible 为 null 表示备份未记录原方案的可见性。
/// </summary>
public sealed record PowerSchemeBackupDto(
    string Id,
    string Path,
    Guid SourceGuid,
    string Name,
    bool? Visible,
    DateTimeOffset CreatedAt,
    int SettingCount,
    int UnreadableCount,
    string? PortablePath);

/// <summary>从备份恢复：Backup 可为备份 ID，也可为备份文件路径。</summary>
public sealed record PowerSchemeRestoreRequest(string Backup);

/// <summary>
/// 恢复结果：新建的方案与写入统计。Failures 只列前若干条原因。
/// SourceVisible 是备份记录的原方案可见性，Scheme.Visible 是恢复后实测值。
/// </summary>
public sealed record PowerSchemeRestoreResultDto(
    PowerSchemeDto Scheme,
    int Applied,
    int Failed,
    string[] Failures,
    bool? SourceVisible);

public sealed record TargetOutcomeDto(
    string Target,
    string? Previous,
    string? Desired,
    string? Actual,
    string Status,
    string? Failure);

public sealed record PlanApplyResultDto(
    string PlanId,
    string State,
    DateTimeOffset? AppliedAt,
    bool PersistsAcrossReboot,
    string? Outcome,
    IReadOnlyList<TargetOutcomeDto> Targets);

public sealed record SceneActivationDto(
    string SceneId,
    bool Active,
    string Outcome,
    IReadOnlyList<string> PlanIds);

/// <summary>功耗墙读数。当前值来自 PM 表，熔断值来自 SMU fused 命令，两者不能互相替代。</summary>
public sealed record PowerLimitStateDto(
    bool Supported,
    bool Available,
    string? Error,
    int? StapmWatts,
    int? FastWatts,
    int? SlowWatts,
    int? FusedFastWatts,
    int? FusedSlowWatts,
    int? FusedTdcAmps,
    string? FusedDetail,
    bool Simulated,
    // TDC/EDC 没有硬件回读通道：这里是用户声明的基线（请求值），不是观测到的当前生效值。
    int? BaselineTdcAmps = null,
    int? BaselineEdcAmps = null);

/// <summary>Curve Shaper 探测结果。Values 为 15 项（频段 0→4 的低/中/高），无回读时为空。</summary>
public sealed record CurveShaperDto(bool Supported, int[]? Values, string? Detail);

/// <summary>FMax 允许窗口。Supported=false 表示探测失败或平台不钳制，此时三个值无意义。</summary>
public sealed record FMaxRangeDto(bool Supported, int? FloorMhz, int? CeilingMhz, int? CurrentMhz, string? Detail);

/// <summary>声明 TDC/EDC 基线。null 表示该项未声明；两项都为 null 即清空。</summary>
public sealed record PowerLimitBaselineRequest(int? TdcAmps, int? EdcAmps);

/// <summary>功耗墙写入请求，null 表示该项不改；功率 W、电流 A。</summary>
/// <summary>AllowRaise 为真表示调用方已确认「把 TDC/EDC 抬到基准之上」的风险。</summary>
public sealed record PowerLimitApplyRequest(
    int? FastWatts,
    int? SlowWatts,
    int? TdcAmps,
    int? EdcAmps,
    bool AllowRaise = false);

public sealed record PowerLimitWriteDto(string Item, int Requested, int? Actual, string State, string? Detail);

/// <summary>Note 是对「写入被接受但回读不符」的解释，只描述回读比例，不代替用户换算。</summary>
public sealed record PowerLimitApplyDto(
    IReadOnlyList<PowerLimitWriteDto> Items,
    int? BeforeFastWatts,
    int? BeforeSlowWatts,
    int? AfterFastWatts,
    int? AfterSlowWatts,
    string? RejectedReason,
    bool Simulated,
    string? Note = null);

public sealed record LogEntryDto(
    DateTimeOffset Timestamp,
    string Level,
    string Message);

public sealed record DoctorDto(
    string Version,
    int ProtocolVersion,
    string MachineName,
    bool Elevated,
    bool RunningAsService,
    bool Simulated,
    DateTimeOffset StartedAt,
    long UptimeSeconds,
    string DataDirectory,
    string StatePath,
    string LogDirectory,
    int PlanCount,
    int SceneCount,
    int LedgerEntryCount,
    string? ActiveSceneId,
    IReadOnlyList<CapabilityDto> Capabilities,
    IReadOnlyList<LogEntryDto> RecentErrors);

/// <summary>一个物理核的 CO 偏移。Ccd 为 null 表示当前平台没有拓扑映射。</summary>
public sealed record CoreOffsetDto(int Core, int Offset, int? Ccd);

public sealed record IntelTuningSnapshotDto(
    string Availability,
    string? Detail,
    string? Vendor,
    string? Platform,
    bool PersistsAcrossReboot,
    bool Simulated,
    int? VoltageOffsetMillivolts,
    int? TurboRatio1Core,
    int? TurboRatio8Cores);

public sealed record TuningSnapshotDto(
    string Availability,
    string? Detail,
    string? Vendor,
    string? Platform,
    bool PersistsAcrossReboot,
    bool Simulated,
    IReadOnlyList<CoreOffsetDto> Cores,
    int? FMaxMhz = null);

/// <summary>
/// 界面直接写硬件的 CO 请求（路径 A）。只列要写的核，服务端自己读基线。
/// 全核同值且平台支持 0x07 时走全核快速路径，否则逐核 0x06。
/// </summary>
public sealed record CoWriteRequest(IReadOnlyList<CoreOffsetDto> Cores);

/// <summary>直写结果：Cores 是写后 0xD5 回读的实际值，调用方据此更新界面而不是回显请求值。</summary>
public sealed record CoWriteResultDto(bool Success, string? Error, IReadOnlyList<CoreOffsetDto> Cores);

public sealed record FMaxWriteRequest(int Mhz);

/// <summary>ActualMhz 是 0x6E 回读值；被固件钳回时 Success=false 但 ActualMhz 有值。</summary>
public sealed record FMaxWriteResultDto(bool Success, string? Error, int? ActualMhz);

/// <summary>Intel 直写：null 表示该项不改。TurboRatios 按 1..8 档顺序，长度不足只改前面几档。</summary>
public sealed record IntelWriteRequest(
    int? CoreMillivolts,
    int? GraphicsMillivolts,
    int? CacheMillivolts,
    int[]? TurboRatios);

/// <summary>写后回读的当前值；本机是 AMD 时整条请求会失败并给出原因。</summary>
public sealed record IntelWriteResultDto(
    bool Success,
    string? Error,
    int? CoreMillivolts,
    int? GraphicsMillivolts,
    int? CacheMillivolts,
    int[]? TurboRatios);

/// <summary>进程枚举请求。SelectedPid 是界面上选中的行，只对它单查路径与 CPU%，不给就只查账本内的 PID。</summary>
public sealed record ProcessListRequest(int? SelectedPid);

/// <summary>
/// 一行进程。Path 与 CpuPercent 为 null 表示这一行不在单查范围内，不是读取失败。
/// Affinity 与 CpuSets 同理，只对单查范围内的 PID 填充。
/// </summary>
public sealed record ProcessEntryDto(
    int Pid,
    string Name,
    string? Path,
    string Priority,
    string? Affinity,
    string? CpuSets,
    double? CpuPercent,
    string? Rule,
    long? StartTicks);

/// <summary>
/// 单次下发请求。StartTicks 必须回传列表里的值：PID 会在进程退出后被复用，
/// 只按 PID 写等于把设置打到另一个进程上。
/// </summary>
public sealed record ProcessApplyRequest(
    int Pid,
    long StartTicks,
    string? CpuMask,
    string? Priority,
    string? CpuSets,
    bool Clear);

/// <summary>单次下发结果。Success=false 时 Error 带原始原因（含 Win32 错误码）。</summary>
public sealed record ProcessApplyResultDto(
    int Pid,
    string? CpuMask,
    string? Priority,
    string? CpuSets,
    bool Success,
    string? Error);

/// <summary>
/// AMD 运行时 OC 探测结果。<see cref="RawCaps"/> 是 RSMU 0x6F 原始返回，
/// 位定义见 <c>OcCapability</c>（ZenStates `Cpu.cs:1735-1743`）。
/// </summary>
public sealed record OcProbeDto(bool Supported, uint RawCaps, string? Detail);

/// <summary>
/// 运行时 OC 写入请求。字段为 null 表示这一次不动该项。
/// CPU 电压用毫伏，提供者内部按 SVI2 换算成 VID（<c>vid = (1550 - mV) / 6.25</c>）。
/// </summary>
public sealed record OcWriteRequest(
    bool? OcMode,
    int? AllCoreMhz,
    uint? PerCoreMask,
    int? PerCoreMhz,
    int? CpuMillivolts,
    int? PboScalar);

/// <summary>写入结果。除 PBO Scalar 外都没有回读，Items 只说明「SMU 已接受命令」。</summary>
public sealed record OcWriteResultDto(
    bool Success,
    IReadOnlyList<string> Accepted,
    IReadOnlyList<string> Failed,
    string? Error);

/// <summary>一条自定义核心掩码。CoreCount 由服务端按位图算好，客户端不必自己实现 popcount。</summary>
public sealed record CpuMaskDto(
    string Id,
    string Name,
    string Mask,
    string Type,
    int CoreCount,
    bool Preset);

/// <summary>新建或覆盖一条掩码。Id 为空表示新建。</summary>
public sealed record CpuMaskSaveRequest(
    string? Id,
    string Name,
    string Mask,
    string? Type = null);

/// <summary>启动护栏状态。<c>Maximum</c> 是连续失败上限，界面据此显示「n/3」。</summary>
public sealed record BootGuardStatusDto(
    int Failures,
    int Maximum,
    bool Blocked,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? BlockedAt,
    bool AutoApplyTuning,
    bool SmartAntiBrick,
    bool LastRunExecuted,
    string? LastRunReason,
    IReadOnlyList<string> LastRunPlans);

/// <summary>导入旧版配置。Directory 为用户目录下的 Zentwik 文件夹；DryRun 只统计不落盘。</summary>
public sealed record LegacyImportRequest(string? Directory, bool DryRun = false);

public sealed record LegacyImportResultDto(
    bool DryRun,
    string Directory,
    int Plans,
    int Scenes,
    int Masks,
    bool SettingsUpdated,
    IReadOnlyList<string> PlanNames,
    int SceneRules,
    IReadOnlyList<string> Skipped,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 一项 AC/DC 电源策略。<c>AcSupported</c> / <c>DcSupported</c> 为假时该侧的值与错误必须一起读：
/// 台式机没有电池，DC 侧通常整列为「读不到」，这不是故障。
/// </summary>
public sealed record PowerPolicyItemDto(
    string Item,
    bool AcSupported,
    int? Ac,
    string? AcError,
    bool DcSupported,
    int? Dc,
    string? DcError);

/// <summary>电源策略快照。取不到活动方案时 <c>ActiveScheme</c> 为 <see cref="Guid.Empty"/>，各项全部带错误。</summary>
public sealed record PowerPolicyDto(
    Guid ActiveScheme,
    string ActiveSchemeName,
    IReadOnlyList<PowerPolicyItemDto> Items);

/// <summary>
/// 一项策略的写入。Ac / Dc 分别表示要改哪一侧，两者都为真即两份都写。
/// <c>IdleDisable</c> 沿用系统语义：1 = 禁用空闲（关 C-State），0 = 允许空闲。
/// </summary>
public sealed record PowerPolicyChange(string Item, int Value, bool Ac = true, bool Dc = false);

/// <summary>批量写入：一次请求写多项，写完只重新激活一次方案。</summary>
public sealed record PowerPolicyApplyRequest(IReadOnlyList<PowerPolicyChange> Changes);

/// <summary>单次写入结果。Side 为 <c>ac</c> 或 <c>dc</c>。</summary>
public sealed record PowerPolicyWriteDto(string Item, string Side, bool Success, int? Value, string? Error);

/// <summary>
/// 写入汇总。<c>Reactivated</c> 为假表示值已写进方案、但没生效 ——
/// PowerWriteValueIndex 只改存储值，必须重新激活方案才会被电源管理器加载。
/// </summary>
public sealed record PowerPolicyApplyDto(
    IReadOnlyList<PowerPolicyWriteDto> Writes,
    bool Reactivated,
    string? ReactivateError);

/// <summary>场景全局总开关。关闭时自动评估停止，已生效的场景当场回退。</summary>
public sealed record ScenesEnabledRequest(bool Enabled);

/// <summary>硬件清零结果。Details 只列失败项与平台限制，成功时不编造过程说明。</summary>
public sealed record ResetTuningResultDto(bool Success, IReadOnlyList<string> Details);
