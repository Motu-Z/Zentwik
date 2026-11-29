using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Zentwik.Core.Helpers;
using Zentwik.Core.Serialization;

namespace Zentwik.Core.Services
{
    /// <summary>
    /// 场景触发源。
    ///
    /// 只列「能靠一个事件判定、且判定成本≈0」的源。
    /// CPU 占用率、温度这类需要采样的量刻意不在这里：它们要常驻轮询才有意义，
    /// 而本工程对后台的硬约束是「没人看的时候占用必须归零」——
    /// 为一个「负载高就换方案」的功能赔上常驻采样，不划算。
    /// </summary>
    public enum ScenarioTrigger
    {
        /// <summary>指定进程正在运行（参数 = 进程名，如 game.exe）。进程退出即视为不再命中。</summary>
        ProcessRunning = 0,

        /// <summary>电池供电（笔记本拔掉电源）。</summary>
        OnBattery = 1,

        /// <summary>交流供电（插上电源）。</summary>
        OnAcPower = 2,

        /// <summary>
        /// 指定进程刚刚退出（参数 = 进程名）。
        ///
        /// 其余三个触发都是「此刻成立不成立」，进程退出只在退出的那一拍成立。
        /// <see cref="ScenarioMonitor"/> 比对相邻两次进程名单得出「这一拍谁没了」，
        /// 交给 <see cref="Notify"/> 评估一次；下一拍它就不在触发集合里了。
        /// 因此这条规则只会生效一次 —— 恰好是「退出时切回平衡」要的语义，
        /// 也符合本服务「不负责切回去」的既有约定。
        /// </summary>
        ProcessExited = 3
    }

    /// <summary>
    /// 一条场景规则：什么情况 → 切到哪套方案。
    /// </summary>
    public sealed class ScenarioRule
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        public ScenarioTrigger Trigger { get; set; } = ScenarioTrigger.ProcessRunning;

        /// <summary>
        /// 触发参数。进程类触发填进程名；电源类触发留空。
        /// 用一个字符串而不是给每种触发各开一个字段：新增触发源时不必改数据结构，
        /// 代价只是约定写在注释里。
        /// </summary>
        public string Argument { get; set; } = string.Empty;

        /// <summary>
        /// 调校动作：命中后切换到的调校方案 Id（指向 <see cref="PlanService"/> 中的调校方案）。
        /// 空串表示这条规则不动调校。
        /// </summary>
        public string ProfileId { get; set; } = string.Empty;

        /// <summary>
        /// 调度动作：命中后套用到触发进程上的自定义掩码 Id（指向 <see cref="Helpers.IMaskStore"/>）。
        /// 空串表示这条规则不动调度。
        /// </summary>
        public string MaskId { get; set; } = string.Empty;

        /// <summary>
        /// 电源动作：命中后切换到的电源方案 Guid。空串表示这条规则不动电源方案。
        /// </summary>
        public string PowerSchemeId { get; set; } = string.Empty;

        /// <summary>
        /// 仲裁优先级：同时命中多条规则时，数字小的赢。
        ///
        /// 为什么需要：插着电打游戏时「插电」和「游戏在跑」两条都命中，
        /// 没有仲裁就会看规则在列表里的先后，而那个顺序取决于用户哪条先建 ——
        /// 不可预测的规则等于没有规则。
        /// </summary>
        public int Priority { get; set; }

        public bool Enabled { get; set; } = true;

        /// <summary>触发源文案（列表行左侧）。写法与 ScheduleRule.Label 一致：显示名归模型管。</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string TriggerText => Trigger switch
        {
            ScenarioTrigger.ProcessRunning => string.IsNullOrEmpty(Argument) ? "进程运行" : $"运行 {Argument}",
            ScenarioTrigger.ProcessExited => string.IsNullOrEmpty(Argument) ? "进程退出" : $"退出 {Argument}",
            ScenarioTrigger.OnBattery => "电池供电",
            _ => "交流供电"
        };

        /// <summary>
        /// 目标方案名。方案被删后显示「（已删除）」而不是空白 ——
        /// 空白会被读成「这条规则没配方案」，而实际是配过的那个没了。
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string ProfileName { get; set; } = "（已删除）";
    }

    /// <summary>scenarios.json 的根对象。</summary>
    public sealed class ScenarioFile
    {
        public bool Enabled { get; set; }

        public List<ScenarioRule> Rules { get; set; } = new();
    }

    /// <summary>
    /// 一条命中规则要执行的全部动作。三个字段各自可为空串（空 = 不动那一块），
    /// 由界面按「有值才点亮」展示。
    /// </summary>
    public sealed record ScenarioOutcome(
        string RuleId,
        string TriggerArgument,
        string ProfileId,
        string MaskId,
        string PowerSchemeId);

    /// <summary>
    /// 场景自动切换（v1.1.x）。
    ///
    /// 数据结构、落盘、仲裁逻辑、以及唯一的外部入口 <see cref="Notify"/> 都已可用；
    /// 事件源在 <see cref="ScenarioMonitor"/> 里按规则内容按需挂载。
    ///
    /// 一条规则可以只改调校、只改调度、只改电源，也可以三者都改。
    /// 任一字段为空表示「这一块保持原样」，不是「清空它」。
    ///
    /// 本类不持有任何定时器、不启动任何线程。所有状态变化都来自外部调用 Notify。
}