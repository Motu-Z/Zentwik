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
    /// <summary>场景触发源。只列「能靠一个事件判定、且判定成本≈0」的源。CPU 占用率、温度这类需要采样的量刻意不在这里：它们要常驻轮询才有意义， 而本工程对后台的硬约束是「没人看的时候占用必须归零」—— 为一个「负载高就换方案」的功能赔上常驻采样，不划算。</summary>
    public enum ScenarioTrigger
    {
        /// <summary>指定进程正在运行（参数 = 进程名，如 game.exe）。进程退出即视为不再命中。</summary>
        ProcessRunning = 0,

        /// <summary>电池供电（笔记本拔掉电源）。</summary>
        OnBattery = 1,

        /// <summary>交流供电（插上电源）。</summary>
        OnAcPower = 2,

        /// <summary>指定进程刚刚退出（参数 = 进程名）。其余三个触发都是「此刻成立不成立」，进程退出只在退出的那一拍成立。</summary>
        ProcessExited = 3
    }

    /// <summary>
    /// 一条场景规则：什么情况 → 切到哪套方案。
    /// </summary>
    public sealed class ScenarioRule
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        public ScenarioTrigger Trigger { get; set; } = ScenarioTrigger.ProcessRunning;

        /// <summary>触发参数。进程类触发填进程名；</summary>
        public string Argument { get; set; } = string.Empty;

        /// <summary>调校动作：命中后切换到的调校方案 Id（指向 PlanService 中的调校方案）。</summary>
        public string ProfileId { get; set; } = string.Empty;

        /// <summary>调度动作：命中后套用到触发进程上的自定义掩码 Id（指向 Helpers.IMaskStore）。</summary>
        public string MaskId { get; set; } = string.Empty;

        /// <summary>
        /// 电源动作：命中后切换到的电源方案 Guid。空串表示这条规则不动电源方案。
        /// </summary>
        public string PowerSchemeId { get; set; } = string.Empty;

        /// <summary>仲裁优先级：同时命中多条规则时，数字小的赢。</summary>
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

        /// <summary>目标方案名。方案被删后显示「（已删除）」而不是空白 —— 空白会被读成「这条规则没配方案」，而实际是配过的那个没了。</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string ProfileName { get; set; } = "（已删除）";
    }

    /// <summary>scenarios.json 的根对象。</summary>
    public sealed class ScenarioFile
    {
        public bool Enabled { get; set; }

        public List<ScenarioRule> Rules { get; set; } = new();
    }

    /// <summary>一条命中规则要执行的全部动作。</summary>
    public sealed record ScenarioOutcome(
        string RuleId,
        string TriggerArgument,
        string ProfileId,
        string MaskId,
        string PowerSchemeId);

    /// <summary>场景自动切换（v1.1.x）。</summary>
    public class ScenarioService
    {
        private readonly ILogService _log;
        private readonly PlanService _plans;
        private readonly IAppPaths _paths;
        private readonly IMaskStore? _masks;
        private readonly ICpuSetScheduler? _scheduler;
        private readonly PowerPolicyService? _power;
        private readonly IProcessWatcher? _watcher;

        public ScenarioService(
            ILogService log,
            PlanService plans,
            IAppPaths paths,
            IMaskStore? masks = null,
            ICpuSetScheduler? scheduler = null,
            PowerPolicyService? power = null,
            IProcessWatcher? watcher = null)
        {
            ArgumentNullException.ThrowIfNull(log);
            _log = log;
            ArgumentNullException.ThrowIfNull(plans);
            _plans = plans;
            ArgumentNullException.ThrowIfNull(paths);
            _paths = paths;
            _masks = masks;
            _scheduler = scheduler;
            _power = power;
            _watcher = watcher;
        }

        /// <summary>
        /// 上一次已下发的「掩码 | 进程」组合。评估是周期性的（事件合并窗口 800ms），
        /// 同一个组合重复下发结果一样，只会把日志刷满。
        /// </summary>
        private string? _lastMaskKey;

        private string FilePath => _paths.File("scenarios.json");

        private readonly object Sync = new();

        /// <summary>规则主副本。所有读写都在 Sync 保护下进行， 对外只通过 Rules 返回的副本暴露。</summary>
        private readonly List<ScenarioRule> _rules = new();

        /// <summary>规则集合的只读快照。</summary>
        public IReadOnlyList<ScenarioRule> Rules
        {
            get
            {
                lock (Sync)
                    return _rules.ToArray();
            }
        }

        /// <summary>规则或总闸变化时触发，在触发变化的那条线程上同步调用。</summary>
        public event Action? Changed;

        /// <summary>
        /// 总闸。关掉时 <see cref="Notify"/> 直接返回，一条规则都不评估。
        /// </summary>
        public bool Enabled { get; private set; }

        /// <summary>最近一次实际切换到的方案 Id（供界面显示当前场景出自哪条规则）。</summary>
        public string? LastAppliedProfileId { get; private set; }

        /// <summary>是否存在启用中的「进程运行」类规则。</summary>
        public bool HasProcessRules
        {
            get
            {
                lock (Sync)
                    return _rules.Any(r => r.Enabled &&
                        (r.Trigger == ScenarioTrigger.ProcessRunning || r.Trigger == ScenarioTrigger.ProcessExited));
            }
        }

        /// <summary>需要盯「还在不在」的进程名（启用中的退出规则所指向的那些）。全机器几百个进程 都留一份是纯浪费 —— 只有规则里写到的名字才有人关心。</summary>
        public IReadOnlyList<string> ProcessExitArguments
        {
            get
            {
                lock (Sync)
                {
                    // 这份名单每次进程集合变化都会被重新取一次。直接一次遍历去重，
                    // 省掉 Where / Select / Distinct 三层迭代器与中间数组。
                    HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
                    List<string> result = new();

                    foreach (ScenarioRule r in _rules)
                    {
                        if (r.Enabled
                            && r.Trigger == ScenarioTrigger.ProcessExited
                            && !string.IsNullOrEmpty(r.Argument)
                            && seen.Add(r.Argument))
                        {
                            result.Add(r.Argument);
                        }
                    }

                    return result.Count == 0 ? Array.Empty<string>() : result.ToArray();
                }
            }
        }

        /// <summary>是否存在启用中的电源类规则（电池 / 交流）。同上，决定要不要挂电源监听。</summary>
        public bool HasPowerRules
        {
            get
            {
                lock (Sync)
                    return _rules.Any(r => r.Enabled &&
                        (r.Trigger == ScenarioTrigger.OnBattery || r.Trigger == ScenarioTrigger.OnAcPower));
            }
        }

        public void Load()
        {
            lock (Sync)
            {
                ScenarioFile? file = null;
                try
                {
                    file = JsonFile.Read(FilePath, AppJsonContext.Default.ScenarioFile);
                }
                catch (Exception ex)
                {
                    _log.Error($"读取场景规则失败：{ex.Message}");
                }

                Enabled = file?.Enabled ?? false;

                // 整批替换而不是增量对齐：集合通知成本已经不存在，
                // 「谁在哪个下标」也不再对外可见，替换是唯一不会留下中间态的做法。
                _rules.Clear();
                if (file?.Rules != null)
                    _rules.AddRange(file.Rules);
            }

            Changed?.Invoke();
        }

        /// <summary>切换总闸。返回 false 表示落盘失败，内存已改。</summary>
        public bool SetEnabled(bool enabled)
        {
            bool persisted = true;

            lock (Sync)
            {
                if (Enabled == enabled)
                    return true;

                Enabled = enabled;
                persisted = Persist();
            }

            // 关掉总闸就不再有人替这些绑定时段负责，留着等于规则没了还占着核。
            if (!enabled && _watcher is not null)
            {
                int released = _watcher.ReleaseScenarioBindings(owner: null);

                if (released > 0)
                    _log.Info($"场景自动切换：已解绑 {released} 个进程");
            }

            _log.Info(enabled ? "场景自动切换：已开启" : "场景自动切换：已关闭");
            Changed?.Invoke();
            return persisted;
        }

        /// <summary>新增或按 Id 覆盖一条规则。返回 false 表示落盘失败，内存已改。</summary>
        public bool Save(ScenarioRule rule)
        {
            bool persisted;

            lock (Sync)
            {
                int index = IndexOfId(rule.Id);
                if (index >= 0)
                    _rules[index] = rule;
                else
                    _rules.Add(rule);

                persisted = Persist();
            }

            Changed?.Invoke();
            return persisted;
        }

        public bool Delete(string id)
        {
            lock (Sync)
            {
                int index = IndexOfId(id);
                if (index < 0)
                    return false;

                _rules.RemoveAt(index);
                Persist();
            }

            // 规则没了，它绑过的进程要放掉；不归这条规则的绑定不动。
            if (_watcher is not null && _watcher.ReleaseScenarioBindings(id) > 0)
                _log.Info("场景规则已删除，相关进程已解绑");

            Changed?.Invoke();
            return true;
        }

        /// <summary>方案被删除后，解除规则里对它的引用。</summary>
        public int DetachPlan(PlanKind kind, string planId)
        {
            if (string.IsNullOrEmpty(planId))
                return 0;

            int affected = 0;

            lock (Sync)
            {
                foreach (ScenarioRule rule in _rules)
                {
                    bool hit = kind switch
                    {
                        PlanKind.Tuning => string.Equals(rule.ProfileId, planId, StringComparison.Ordinal),
                        PlanKind.Scheduling => string.Equals(rule.MaskId, planId, StringComparison.Ordinal),
                        PlanKind.Power => string.Equals(rule.PowerSchemeId, planId, StringComparison.Ordinal),
                        _ => false
                    };

                    if (!hit)
                        continue;

                    switch (kind)
                    {
                        case PlanKind.Tuning:
                            rule.ProfileId = string.Empty;
                            break;
                        case PlanKind.Scheduling:
                            rule.MaskId = string.Empty;
                            break;
                        case PlanKind.Power:
                            rule.PowerSchemeId = string.Empty;
                            break;
                    }

                    affected++;
                }

                if (affected > 0)
                    Persist();
            }

            if (affected > 0)
            {
                _log.Info($"方案已删除：{affected} 条场景规则解除了对它的引用，对应动作改为「保持原样」");
                Changed?.Invoke();
            }

            return affected;
        }

        /// <summary>外部事件源的唯一入口：告诉服务「此刻有哪些场景成立」。</summary>
        public void Notify(IEnumerable<(ScenarioTrigger Trigger, string Argument)> active)
        {
            if (!Enabled)
                return;

            List<(ScenarioTrigger Trigger, string Argument)> snapshot = active.ToList();
            ScenarioOutcome? outcome = ResolveOutcomeCore(snapshot);

            // 没有规则命中时**刻意什么都不做**。
            // 场景只负责「切到某套」，不负责「切回去」——
            // 用户手动选的那套不该被一条没命中的规则覆盖掉。
            if (outcome is null)
                return;

            ApplyProfile(outcome, snapshot);
            ApplyScheduling(outcome);
            ApplyPowerScheme(outcome);
        }

        /// <summary>调校动作。沿用原有语义：比的是「当前实际生效的是哪套」，不是自己记的上次目标 —— 中间用户可能手动切过，比自己那份会让手动选择被无声保留。</summary>
        private void ApplyProfile(
            ScenarioOutcome outcome,
            List<(ScenarioTrigger Trigger, string Argument)> active)
        {
            if (string.IsNullOrEmpty(outcome.ProfileId))
                return;

            bool alreadyActive = string.Equals(outcome.ProfileId, _plans.ActiveId(PlanKind.Tuning), StringComparison.Ordinal);
            LastAppliedProfileId = outcome.ProfileId;

            if (alreadyActive)
                return;

            if (_plans.Apply(PlanKind.Tuning, outcome.ProfileId).Success)
            {
                _lastMissingProfileId = null;
                _log.Info($"场景切换：{Describe(outcome.ProfileId)} ← {DescribeHit(active)}");
            }
            else if (!string.Equals(_lastMissingProfileId, outcome.ProfileId, StringComparison.Ordinal))
            {
                // 评估每 2 秒来一次，同一条失效规则会一直命中。不去重的话日志里
                // 每两秒一行「目标方案不存在」，真正有用的上下文全被冲掉。
                _lastMissingProfileId = outcome.ProfileId;
                _log.Warn("场景切换：目标方案不存在，已跳过（方案可能已被删除）");
            }
        }

        /// <summary>上一条因方案被删而跳过的规则 Id，用来抑制重复告警。</summary>
        private string? _lastMissingProfileId;

        /// <summary>上一条因目标方案或掩码被删而跳过的引用 Id，用来抑制重复告警。</summary>
        private string? _lastMissingSchedulingId;

        /// <summary>调度动作：把掩码套到触发进程上。</summary>
        private void ApplyScheduling(ScenarioOutcome outcome)
        {
            if (_scheduler is null || string.IsNullOrEmpty(outcome.MaskId))
                return;

            // 新规则引用调度方案：整套用户规则一次下发。
            PlanEntry? plan = _plans.Find(PlanKind.Scheduling, outcome.MaskId);

            if (plan is not null)
            {
                string planKey = plan.Id + "|" + outcome.TriggerArgument;

                if (string.Equals(Volatile.Read(ref _lastMaskKey), planKey, StringComparison.Ordinal))
                    return;

                Volatile.Write(ref _lastMaskKey, planKey);

                PlanApplyResult result = _plans.Apply(PlanKind.Scheduling, plan.Id);

                if (result.Success)
                    _log.Info($"场景调度：已应用「{plan.Name}」");
                else
                    _log.Warn($"场景调度：应用「{plan.Name}」失败：{result.Message}");

                return;
            }

            // 旧规则里存的是掩码 Id，继续按绑核处理。
            if (_masks is null || string.IsNullOrEmpty(outcome.TriggerArgument))
                return;

            CustomMask? mask = _masks.FindById(outcome.MaskId);

            if (mask is null)
            {
                // 每次进程变化都会重新评估，这里不去重的话同一失效引用会一直刷日志。
                // 文案不写「掩码」：这条规则的引用可能指向被删掉的调度方案。
                if (!string.Equals(_lastMissingSchedulingId, outcome.MaskId, StringComparison.Ordinal))
                {
                    _lastMissingSchedulingId = outcome.MaskId;
                    _log.Warn("场景调度：目标方案或掩码不存在，已跳过（可能已被删除）");
                }

                return;
            }

            _lastMissingSchedulingId = null;

            List<int> pids = FindProcessIds(outcome.TriggerArgument);

            // 没有目标进程就不记键：记了会让进程真正启动时被这个空集合的口径挡住。
            if (pids.Count == 0)
                return;

            string key = SchedulingKey(outcome.MaskId, outcome.TriggerArgument, pids, InstanceTicks);

            if (string.Equals(Volatile.Read(ref _lastMaskKey), key, StringComparison.Ordinal))
                return;

            Volatile.Write(ref _lastMaskKey, key);

            int applied = 0;

            if (!MaskBinding.TryToGroupMask(mask.Mask, out ulong groupMask))
            {
                _log.Warn($"场景调度：{outcome.TriggerArgument} → {mask.Name} 跳过：{MaskBinding.HighBitsMessage}");
                return;
            }

            foreach (int pid in pids)
            {
                bool byAffinityMask = mask.Type == MaskType.AffinityMask;

                // 换成 CPU Sets 前清掉本工具用关联掩码留下的那条限制，否则两者求交集。
                if (!byAffinityMask)
                    _watcher?.ClearOwnAffinity(pid);

                CpuSetScheduleResult result = byAffinityMask
                    ? ScheduleWithAffinity(pid, groupMask)
                    : _scheduler.ScheduleToMask(pid, groupMask);

                if (result.Success)
                {
                    applied++;
                    _watcher?.NoteBinding(pid, outcome.TriggerArgument, groupMask, byAffinityMask, outcome.RuleId);
                }
                else
                {
                    _log.Warn($"场景调度：{outcome.TriggerArgument}（PID {pid}）→ {mask.Name} 失败：{result.Error}");
                }
            }

            if (applied > 0)
                _log.Info($"场景调度：{outcome.TriggerArgument} → {mask.Name}（{applied} 个进程）");
        }

        /// <summary>场景调度的去重键：掩码 + 触发参数 + 当前进程集合（PID 与创建时间）。</summary>
        internal static string SchedulingKey(
            string maskId, string argument, IReadOnlyList<int> pids, Func<int, long> instanceTicks)
        {
            if (pids.Count == 0)
                return $"{maskId}|{argument}";

            int[] sorted = pids.OrderBy(p => p).ToArray();
            IEnumerable<string> parts = sorted.Select(
                p => p.ToString(CultureInfo.InvariantCulture) + "@" +
                     instanceTicks(p).ToString(CultureInfo.InvariantCulture));

            return $"{maskId}|{argument}|{string.Join(',', parts)}";
        }

        /// <summary>进程创建时间，读不到返回 0（此时退化成只比 PID）。</summary>
        private long InstanceTicks(int pid) => _scheduler?.GetInstanceTicks(pid) ?? 0;

        /// <summary>按关联掩码下发。</summary>
        private CpuSetScheduleResult ScheduleWithAffinity(int pid, ulong groupMask)
        {
            if (!_scheduler!.IsAffinityMaskSupported)
            {
                return new CpuSetScheduleResult
                {
                    Success = false,
                    ErrorCode = -1,
                    CcdIndex = -1,
                    Error = "本机有多个处理器组，Affinity Mask 只能覆盖处理器组 0，请改用 CPU Sets"
                };
            }

            if (!_scheduler.ClearDefaultCpuSets(pid, out string? error) && !string.IsNullOrEmpty(error))
                _log.Info($"场景调度：按 Affinity Mask 绑定前清除默认 CPU Sets 失败（PID {pid}）：{error}");

            return _scheduler.ScheduleToAffinityMask(pid, groupMask);
        }

        /// <summary>电源动作：切到规则指定的电源方案。已经是那一套就不重复下发。</summary>
        private void ApplyPowerScheme(ScenarioOutcome outcome)
        {
            if (_power is null || string.IsNullOrEmpty(outcome.PowerSchemeId))
                return;

            PlanEntry? plan = _plans.Find(PlanKind.Power, outcome.PowerSchemeId);
            string guidText = plan?.PowerSchemeGuid ?? outcome.PowerSchemeId;

            if (!Guid.TryParse(guidText, out Guid guid) || guid == Guid.Empty)
                return;

            if (_power.GetActiveScheme() == guid)
                return;

            (bool Success, string? Error) result = _power.SetActiveScheme(guid);

            if (result.Success)
            {
                // 系统计划换人了，「生效中」标记要跟着走，否则界面还写上一份。
                _plans.MarkActive(PlanKind.Power, plan?.Id ?? _plans.FindPowerByScheme(guid)?.Id);

                _log.Info($"场景电源：已切换到电源方案 {guid}");
            }
            else
            {
                _log.Warn($"场景电源：切换失败：{result.Error}");
            }
        }

        /// <summary>把触发进程名展开成 PID。</summary>
        private static List<int> FindProcessIds(string processName)
        {
            List<int> ids = new();

            string bare = Path.GetFileNameWithoutExtension(processName);

            if (string.IsNullOrEmpty(bare))
                return ids;

            System.Diagnostics.Process[] processes;

            try
            {
                processes = System.Diagnostics.Process.GetProcessesByName(bare);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return ids;
            }

            foreach (System.Diagnostics.Process process in processes)
            {
                ids.Add(process.Id);
                process.Dispose();
            }

            return ids;
        }

        /// <summary>仲裁：从命中的规则里挑出该生效的那条。</summary>
        public ScenarioOutcome? ResolveOutcome(IEnumerable<(ScenarioTrigger Trigger, string Argument)> active)
        {
            // 外部调用方可能在枚举过程中改动集合，这里仍复制一份；
            // Notify 传进来的已是不可变快照，走 ResolveOutcomeCore 省掉第二次复制。
            return ResolveOutcomeCore(active.ToList());
        }

        private ScenarioOutcome? ResolveOutcomeCore(
            List<(ScenarioTrigger Trigger, string Argument)> snapshot)
        {
            if (snapshot.Count == 0)
                return null;

            // 每条规则原来都要把全部触发线性扫一遍（进程名常有几百条）。
            // 一次建集合，之后每条规则只查一次表。
            HashSet<(ScenarioTrigger Trigger, string Argument)> activeSet =
                new(ActiveTriggerComparer.Instance);

            foreach ((ScenarioTrigger trigger, string argument) in snapshot)
                activeSet.Add((trigger, argument));

            lock (Sync)
            {
                foreach (ScenarioRule rule in _rules
                             .Where(rule => rule.Enabled && Matches(rule, activeSet))
                             .OrderBy(rule => rule.Priority))
                {
                    bool hasAction = !string.IsNullOrEmpty(rule.ProfileId)
                                  || !string.IsNullOrEmpty(rule.MaskId)
                                  || !string.IsNullOrEmpty(rule.PowerSchemeId);

                    if (!hasAction)
                        continue;

                    return new ScenarioOutcome(
                        rule.Id,
                        rule.Argument,
                        rule.ProfileId,
                        rule.MaskId,
                        rule.PowerSchemeId);
                }
            }

            return null;
        }

        /// <summary>方案名；查不到就退回 Id —— 日志里写「（已删除）」会被读成别的问题。</summary>
        private string Describe(string profileId)
            => _plans.Find(PlanKind.Tuning, profileId)?.Name ?? profileId;

        /// <summary>把「此刻成立的触发」写成一句人话，只服务于日志。「它为什么自己把方案切了」是这个功能最难自查的问题：日志里只有一句 「已应用方案 X」，用户对着它没法判断是哪条规则命中的。</summary>
        private string DescribeHit(IEnumerable<(ScenarioTrigger Trigger, string Argument)> active)
        {
            List<string> parts = new();
            foreach ((ScenarioTrigger trigger, string argument) in active)
            {
                parts.Add(trigger switch
                {
                    ScenarioTrigger.ProcessRunning =>
                        string.IsNullOrEmpty(argument) ? "进程" : $"进程 {argument}",
                    ScenarioTrigger.ProcessExited =>
                        string.IsNullOrEmpty(argument) ? "进程退出" : $"进程 {argument} 退出",
                    ScenarioTrigger.OnBattery => "电池供电",
                    _ => "交流供电"
                });

                // 进程能有几百个，全列出来会把一行日志撑成几 KB —— 而它只是背景信息。
                if (parts.Count >= 4)
                {
                    parts.Add("…");
                    break;
                }
            }

            return parts.Count == 0 ? "无任何触发" : string.Join("、", parts);
        }

        private static bool Matches(ScenarioRule rule,
                                    HashSet<(ScenarioTrigger Trigger, string Argument)> active)
            => active.Contains((rule.Trigger, rule.Argument));

        /// <summary>与原来的 <c>string.Equals(..., OrdinalIgnoreCase)</c> 完全同口径， 包括 null 与空串不相等 —— 所以这里不做 null 规整。</summary>
        private sealed class ActiveTriggerComparer : IEqualityComparer<(ScenarioTrigger Trigger, string Argument)>
        {
            public static readonly ActiveTriggerComparer Instance = new();

            public bool Equals((ScenarioTrigger Trigger, string Argument) x,
                               (ScenarioTrigger Trigger, string Argument) y)
                => x.Trigger == y.Trigger &&
                   string.Equals(x.Argument, y.Argument, StringComparison.OrdinalIgnoreCase);

            public int GetHashCode((ScenarioTrigger Trigger, string Argument) obj)
                => HashCode.Combine(
                    (int)obj.Trigger,
                    obj.Argument is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Argument));
        }

        private int IndexOfId(string id)
        {
            for (int i = 0; i < _rules.Count; i++)
                if (_rules[i].Id == id)
                    return i;
            return -1;
        }

        private bool Persist()
        {
            try
            {
                JsonFile.Write(FilePath, new ScenarioFile
                {
                    Enabled = Enabled,
                    Rules = _rules.ToList()
                }, AppJsonContext.Default.ScenarioFile);
                return true;
            }
            catch (Exception ex)
            {
                _log.Error($"保存场景规则失败：{ex.Message}");
                return false;
            }
        }
    }
}
