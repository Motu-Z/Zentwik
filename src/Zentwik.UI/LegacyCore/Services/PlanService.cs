using System;
using System.Collections.Generic;
using System.Linq;
using Zentwik.Core.Helpers;
using Zentwik.Core.Ipc;
using Zentwik.Core.Serialization;

namespace Zentwik.Core.Services
{
    /// <summary>
    /// 方案的三块。三者各有各的列表、各有各的「当前」，互不影响。
    /// </summary>
    /// <remarks>
    /// 用户的抱怨是「改一个方案，三页全跟着变」。合并式快照听起来整齐，
    /// 实际语义是「切调校方案也顺手把调度覆盖了」——用户只想换负压，
    /// 结果进程页的绑核全被换掉。三块拆开之后，每一块的「应用」只写自己那一份 store，
    /// 谁都不会顺手改别人。
    /// </remarks>
    public enum PlanKind
    {
        /// <summary>调校方案：逐核 CO + FMax。</summary>
        Tuning = 0,

        /// <summary>调度方案：一组进程绑核规则。</summary>
        Scheduling = 1,

        /// <summary>电源方案：五项电源策略的参数快照 + 可选的 Windows 电源方案引用。</summary>
        Power = 2
    }

    /// <summary>
    /// 一份方案。三种内容共用这一个形状，靠 <see cref="Kind"/> 区分用哪几块。
    /// </summary>
    /// <remarks>
    /// 三种方案在存储、列表、改名、删除上的行为完全一致，唯一的差别是内容字段。
    /// 拆成三个类会让存储与 IPC 各写三遍，且以后加第四种又要复制一遍。
    /// 反序列化上是平铺的 —— 一份电源方案里 <c>CurveOptimizer</c> 是空数组，不占什么空间。
    /// </remarks>
    public sealed class PlanEntry
    {
        /// <summary>32 位无横线 GUID。改名不改 Id。</summary>
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        public string Name { get; set; } = string.Empty;

        public PlanKind Kind { get; set; }

        public string UpdatedAt { get; set; } = DateTime.Now.ToString("o");

        /// <summary>逐核 CO。仅 <see cref="PlanKind.Tuning"/> 使用。</summary>
        public int[] CurveOptimizer { get; set; } = Array.Empty<int>();

        /// <summary>FMax（MHz），0 = 不碰。仅 <see cref="PlanKind.Tuning"/> 使用。</summary>
        public uint FMaxMHz { get; set; }

        /// <summary>绑核规则快照。仅 <see cref="PlanKind.Scheduling"/> 使用。</summary>
        public List<ScheduleRule> ScheduleRules { get; set; } = new();

        /// <summary>
        /// 可选的 Windows 电源方案 GUID。仅 <see cref="PlanKind.Power"/> 使用。
        /// 空 = 不切换系统方案，只把参数快照写到当前活动方案上。
        /// </summary>
        /// <remarks>
        /// 曾经「新建一份软件方案」等价于「派生一份 Windows 电源计划」，
        /// 用户每建一份，控制面板里就多一个永远删不掉的计划。现在方案自带参数快照，
        /// 系统计划只是「应用时要不要顺手切过去」的附加选项，不再是方案的载体。
        /// </remarks>
        public string PowerSchemeGuid { get; set; } = string.Empty;

        /// <summary>
        /// 该电源方案存入时的系统名。只用于界面上显示「已失效」（方案被系统删了）。
        /// 应用时以 GUID 为准，名字变了不算失效。
        /// </summary>
        public string PowerSchemeName { get; set; } = string.Empty;

        /// <summary>
        /// 五项电源策略的参数快照（AC / DC 各一套，可空项 = 不改）。
        /// 仅 <see cref="PlanKind.Power"/> 使用；null 表示这份方案只引用系统计划。
        /// </summary>
        /// <remarks>
        /// 复用 <c>apply-power-policy</c> 的载荷类型：应用时直接把它交给同一条写入路径，
        /// 不需要在方案与协议之间再做一层字段映射。
        /// </remarks>
        public ApplyPowerPolicyPayload? PowerPolicy { get; set; }

        /// <summary>当前生效标记。由服务统一刷新，不落盘。</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsActive { get; set; }
    }

    /// <summary><c>plans.json</c> 的根对象。</summary>
    public sealed class PlanFile
    {
        /// <summary>三类方案平铺在这里，按 <see cref="PlanEntry.Kind"/> 分拣。</summary>
        public List<PlanEntry> Plans { get; set; } = new();

        /// <summary>三类各自的生效方案 Id。各自独立，互不覆盖。</summary>
        public string? ActiveTuningId { get; set; }

        public string? ActiveSchedulingId { get; set; }

        public string? ActivePowerId { get; set; }
    }

    /// <summary>
    /// 三类方案的保存、切换、删除。
    /// </summary>
    /// <remarks>
    /// 合并式方案切换时会把调校与调度一起写回，导致「换个负压，绑核被清空」。
    /// 这里按 <see cref="PlanKind"/> 分流，调校只碰 TuningStore、调度只碰 SchedulingStore、
    /// 电源只按需切一次系统方案（参数快照由分派层写）。谁都不会顺手改别人。
    ///
    /// 调校交给 <see cref="TuningApplyService"/>（已封装「写 SMU + 回读校验」），
    /// 调度交给后台的 ProcessWatcher 重扫，电源由分派层写入参数快照并按需切系统方案。

    // PlanService execution moved to Zentwik.Agent via AgentConnection.

    public readonly record struct PlanApplyResult(bool Success, string Message, string Status = "applied");

    // ==================== 旧格式（只用于迁移） ====================

    /// <summary>老 <c>profiles.json</c> 的根对象。只读，用于拆分成三类方案。</summary>
    public sealed class LegacyProfileFile
    {
        public List<LegacyProfileSnapshot>? Profiles { get; set; }

        public string? ActiveId { get; set; }
    }

    /// <summary>老的合并式方案：调校 + 调度塞在一份里。</summary>
    public sealed class LegacyProfileSnapshot
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        public string Name { get; set; } = string.Empty;

        public string Note { get; set; } = string.Empty;

        public string CreatedAt { get; set; } = string.Empty;

        public string UpdatedAt { get; set; } = string.Empty;

        public int[]? CurveOptimizer { get; set; }

        public uint FMaxMHz { get; set; }

        public List<ScheduleRule>? ScheduleRules { get; set; }
    }
}