using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Zentwik.Core.Ipc
{
    /// <summary>
    /// 方案类别在 IPC 上的字符串写法。
    /// </summary>
    /// <remarks>
    /// 序号一旦调整（比如以后在中间插一类），老 UI 与新 Worker 之间的 1 会指向另一种方案，
    /// 用户看到的是「我明明切的是电源方案，进程绑核被改了」。字符串写错就直接失败，不会错位。
    /// </remarks>
    public static class PlanKinds
    {
        public const string Tuning = "tuning";

        public const string Scheduling = "scheduling";

        public const string Power = "power";

        /// <summary>把线上的字符串折成枚举。无法识别时返回 false。</summary>
        public static bool TryParse(string? value, out Services.PlanKind kind)
        {
            switch ((value ?? string.Empty).Trim().ToLowerInvariant())
            {
                case Tuning:
                    kind = Services.PlanKind.Tuning;
                    return true;

                case Scheduling:
                    kind = Services.PlanKind.Scheduling;
                    return true;

                case Power:
                    kind = Services.PlanKind.Power;
                    return true;

                default:
                    kind = Services.PlanKind.Tuning;
                    return false;
            }
        }

        public static string ToWire(Services.PlanKind kind) => kind switch
        {
            Services.PlanKind.Tuning => Tuning,
            Services.PlanKind.Scheduling => Scheduling,
            _ => Power
        };
    }

    /// <summary>列表里的一份方案摘要。</summary>
    public sealed class PlanEntryPayload
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("kind")]
        public string Kind { get; set; } = PlanKinds.Tuning;

        /// <summary>是否当前生效的方案（本类中唯一的一个）。</summary>
        [JsonPropertyName("isActive")]
        public bool IsActive { get; set; }

        /// <summary>逐核 CO。仅调校方案有值；空数组 = 不碰 CO。</summary>
        [JsonPropertyName("coreMargins")]
        public int[] CoreMargins { get; set; } = Array.Empty<int>();

        /// <summary>FMax（MHz）。0 = 不碰。仅调校方案有值。</summary>
        [JsonPropertyName("fmaxMhz")]
        public uint FMaxMHz { get; set; }

        /// <summary>Curve Shaper 的 15 个点（行优先：频段 0→4 各自 低/中/高）。null = 不碰 CS。</summary>
        [JsonPropertyName("curveShaper")]
        public int[]? CurveShaper { get; set; }

        /// <summary>Intel 核心电压偏移（mV）。仅 Intel 调校方案使用。</summary>
        [JsonPropertyName("intelCoreMv")]
        public int? IntelCoreMilliVolts { get; set; }

        /// <summary>Intel 核显电压偏移（mV）。</summary>
        [JsonPropertyName("intelGpuMv")]
        public int? IntelGraphicsMilliVolts { get; set; }

        /// <summary>Intel 缓存电压偏移（mV）。</summary>
        [JsonPropertyName("intelCacheMv")]
        public int? IntelCacheMilliVolts { get; set; }

        /// <summary>Intel 八档睿频上限（倍频）。null / 空 = 不碰。</summary>
        [JsonPropertyName("intelRatios")]
        public int[]? IntelRatios { get; set; }

        /// <summary>AMD 运行时 OC：全核频率（MHz）。null = 不碰。</summary>
        [JsonPropertyName("ocAllCoreMhz")]
        public int? OcAllCoreMhz { get; set; }

        /// <summary>AMD 运行时 OC：CPU 电压（mV）。null = 不碰。</summary>
        [JsonPropertyName("ocCpuMv")]
        public int? OcCpuMilliVolts { get; set; }

        /// <summary>AMD 运行时 OC：PBO Scalar（×100）。null = 不碰。</summary>
        [JsonPropertyName("ocPboScalar")]
        public int? OcPboScalar { get; set; }

        /// <summary>规则条数。仅调度方案使用，界面靠它显示「N 条规则」。</summary>
        [JsonPropertyName("ruleCount")]
        public int RuleCount { get; set; }

        /// <summary>
        /// 规则集的指纹（见 <see cref="ScheduleRuleDigest"/>）。界面拿当前规则算同一个值，
        /// 相等就是「这份方案已经跟眼前一致」，不必靠条数猜。
        /// </summary>
        [JsonPropertyName("ruleDigest")]
        public string RuleDigest { get; set; } = string.Empty;

        /// <summary>绑定的 Windows 电源方案 GUID。仅电源方案使用。</summary>
        [JsonPropertyName("powerSchemeGuid")]
        public string PowerSchemeGuid { get; set; } = string.Empty;

        /// <summary>存入时的系统名，仅用于显示。</summary>
        [JsonPropertyName("powerSchemeName")]
        public string PowerSchemeName { get; set; } = string.Empty;

        /// <summary>
        /// 五项电源策略的参数快照。仅电源方案使用；null = 这份方案只引用系统计划。
        /// </summary>
        [JsonPropertyName("powerPolicy")]
        public ApplyPowerPolicyPayload? PowerPolicy { get; set; }
    }

    /// <summary><c>query-plans</c> 的请求体：只取某一类方案。</summary>
    public sealed class PlanQueryPayload
    {
        [JsonPropertyName("kind")]
        public string Kind { get; set; } = PlanKinds.Tuning;
    }

    /// <summary><c>query-plans</c> 的返回体。</summary>
    public sealed class PlanListPayload
    {
        /// <summary>这一类里当前生效的方案 Id；没有时为 null。</summary>
        [JsonPropertyName("activeId")]
        public string? ActiveId { get; set; }

        [JsonPropertyName("plans")]
        public List<PlanEntryPayload> Plans { get; set; } = new();
    }

    /// <summary>
    /// 三类方案各自当前生效的 Id。字段为 null 表示这一类没有生效项。
    /// </summary>
    public sealed class ActivePlansPayload
    {
        [JsonPropertyName("tuning")]
        public string? Tuning { get; set; }

        [JsonPropertyName("scheduling")]
        public string? Scheduling { get; set; }

        [JsonPropertyName("power")]
        public string? Power { get; set; }

        /// <summary>按类别取对应字段。</summary>
        public string? For(Services.PlanKind kind) => kind switch
        {
            Services.PlanKind.Tuning => Tuning,
            Services.PlanKind.Scheduling => Scheduling,
            _ => Power
        };
    }

    /// <summary>
    /// <c>save-plan</c> 的请求体：新建或按 Id 覆盖一份方案。
    /// </summary>
    /// <remarks>
    /// 调校页上的值是用户正在编辑的（可能还没应用），必须由界面送上来；
    /// 调度页编辑的就是全局规则集本身，Worker 直接抓当前那份即可 ——
    /// 让 UI 把几十条规则序列化一遍再送回来，只会多一个不同步的机会。
    /// </remarks>
    public sealed class SavePlanPayload
    {
        [JsonPropertyName("kind")]
        public string Kind { get; set; } = PlanKinds.Tuning;

        /// <summary>null / 空 = 新建，由 Worker 生成 Id。</summary>
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>逐核 CO。仅调校方案使用。</summary>
        [JsonPropertyName("coreMargins")]
        public int[]? CoreMargins { get; set; }

        /// <summary>FMax（MHz）。仅调校方案使用。</summary>
        [JsonPropertyName("fmaxMhz")]
        public uint? FMaxMHz { get; set; }

        /// <summary>Curve Shaper 的 15 个点。null = 本次不改 CS（保存时保留原有 CS 字段的语义由界面负责）。</summary>
        [JsonPropertyName("curveShaper")]
        public int[]? CurveShaper { get; set; }

        [JsonPropertyName("intelCoreMv")]
        public int? IntelCoreMilliVolts { get; set; }

        [JsonPropertyName("intelGpuMv")]
        public int? IntelGraphicsMilliVolts { get; set; }

        [JsonPropertyName("intelCacheMv")]
        public int? IntelCacheMilliVolts { get; set; }

        [JsonPropertyName("intelRatios")]
        public int[]? IntelRatios { get; set; }

        [JsonPropertyName("ocAllCoreMhz")]
        public int? OcAllCoreMhz { get; set; }

        [JsonPropertyName("ocCpuMv")]
        public int? OcCpuMilliVolts { get; set; }

        [JsonPropertyName("ocPboScalar")]
        public int? OcPboScalar { get; set; }

        /// <summary>
        /// 可选的 Windows 电源方案 GUID。仅电源方案使用；
        /// 不传表示「不动这一块」，新建时留空即「应用时不切换系统方案」。
        /// </summary>
        [JsonPropertyName("powerSchemeGuid")]
        public string? PowerSchemeGuid { get; set; }

        /// <summary>
        /// 五项电源策略的参数快照。仅电源方案使用；
        /// 不传表示沿用原有快照，传了就整份覆盖。
        /// </summary>
        [JsonPropertyName("powerPolicy")]
        public ApplyPowerPolicyPayload? PowerPolicy { get; set; }
    }

    /// <summary><c>delete-plan</c> / <c>apply-plan</c> 的请求体。</summary>
    public sealed class PlanRefPayload
    {
        [JsonPropertyName("kind")]
        public string Kind { get; set; } = PlanKinds.Tuning;

        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;
    }

    /// <summary><c>rename-plan</c> 的请求体。</summary>
    public sealed class RenamePlanPayload
    {
        [JsonPropertyName("kind")]
        public string Kind { get; set; } = PlanKinds.Tuning;

        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("newName")]
        public string NewName { get; set; } = string.Empty;
    }
}
