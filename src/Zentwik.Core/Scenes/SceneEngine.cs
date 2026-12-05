using Zentwik.Core.Diagnostics;
using Zentwik.Contracts.Model;
using Zentwik.Platform;
using Zentwik.Platform.Windows;

using Zentwik.Core.State;

using Zentwik.Core.Plans;

namespace Zentwik.Core.Scenes;

public sealed record SceneActivation(
    string SceneId,
    bool Active,
    string Outcome,
    IReadOnlyList<string> PlanIds);

/// <summary>
/// 场景协调：同一对象同一时刻只允许一个场景持有写权；切换时只回退仍归本方所有的对象。
/// 自动评估不会覆盖用户接管；场景始终应用方案的最新内容。
/// </summary>
public sealed class SceneEngine
{
    private static readonly TimeSpan BootTolerance = TimeSpan.FromMinutes(2);

    /// <summary>
    /// 漂移核对的独立周期。核对 CPU 偏移要逐核读固件，一笔 CO 账本就会触发全部核心读取；
    /// 硬件值不会在两秒内自己变化，跟场景评估同频只是白白占用 CPU。
    /// </summary>
    private static readonly TimeSpan DriftInterval = TimeSpan.FromSeconds(30);

    private readonly StateStore _store;
    private readonly PlanService _plans;
    private readonly IProcessScheduler _scheduler;
    private readonly IPowerStatus _powerStatus;
    private readonly DiagnosticLog _log;
    private readonly IBootInfo _boot;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _firstMatch = new(StringComparer.Ordinal);

    // 上一拍各进程是否在跑。用来把「此刻在不在」变成「刚刚退出」，首拍只记录不触发。
    private readonly Dictionary<string, bool> _lastProcessSeen = new(StringComparer.OrdinalIgnoreCase);

    // 本拍刚退出的进程名，每拍重算一次，供 triggers 复用。
    private readonly HashSet<string> _exitFired = new(StringComparer.OrdinalIgnoreCase);

    // 退出类场景命中后保持生效，直到被接管、手动停用或场景失效。
    private readonly HashSet<string> _latched = new(StringComparer.Ordinal);

    private string? _activeSceneId;

    public SceneEngine(
        StateStore store,
        PlanService plans,
        IProcessScheduler scheduler,
        IPowerStatus powerStatus,
        DiagnosticLog log,
        IBootInfo? boot = null)
    {
        _store = store;
        _plans = plans;
        _scheduler = scheduler;
        _powerStatus = powerStatus;
        _log = log;
        _boot = boot ?? new SystemBootInfo();
    }

    public string? ActiveSceneId => Volatile.Read(ref _activeSceneId);

    /// <summary>
    /// 是否存在需要持续评估的自动场景。只有手动场景时评估循环无事可做，
    /// 轮询方据此降频；配置变更仍会立即唤醒。
    /// </summary>
    public bool HasAutoScenes
    {
        get
        {
            if (!_store.Current.Settings.ScenesEnabled)
            {
                return false;
            }

            foreach (var scene in _store.Current.Scenes)
            {
                if (scene.Enabled && !scene.IsManualOnly)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public event Action<SceneActivation>? Changed;

    public async Task EvaluateAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 总开关关闭：不再评估触发器，但已生效的场景必须当场回退 ——
            // 否则「关掉场景」之后机器仍停在场景压上去的那套值上，用户找不到原因。
            if (!_store.Current.Settings.ScenesEnabled)
            {
                _latched.Clear();
                _firstMatch.Clear();
                _lastProcessSeen.Clear();

                if (ActiveSceneId is not null)
                {
                    await DeactivateCoreAsync("场景总开关已关闭", ct).ConfigureAwait(false);
                }

                return;
            }

            RefreshExitFired();

            var now = DateTimeOffset.UtcNow;
            var candidates = new List<SceneCandidate>();
            var liveIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var scene in _store.Current.Scenes)
            {
                liveIds.Add(scene.Id);

                if (!scene.Enabled)
                {
                    _latched.Remove(scene.Id);
                    _firstMatch.Remove(scene.Id);
                    continue;
                }

                if (scene.IsManualOnly)
                {
                    _firstMatch.Remove(scene.Id);
                    continue;
                }

                // 退出类场景命中后保持生效：下一拍「刚退出」必然不成立，
                // 若按持续条件处理会当场回退，等于白切一次。
                if (!_latched.Contains(scene.Id) && !TriggersMatch(scene))
                {
                    _firstMatch.Remove(scene.Id);
                    continue;
                }

                if (!_firstMatch.TryGetValue(scene.Id, out var since))
                {
                    since = now;
                    _firstMatch[scene.Id] = since;
                }

                candidates.Add(new SceneCandidate(scene.Id, scene.Priority, since));
            }

            if (_latched.Count > 0)
            {
                _latched.RemoveWhere(id => !liveIds.Contains(id));
            }

            var winner = SceneArbitration.Winner(candidates);
            if (winner is null)
            {
                // 手动场景永远不会成为候选，但它是用户明确点的：不能因为「这一拍没有自动命中」
                // 就被当场退掉。否则只要配了任意一个自动场景，手动激活就活不过两秒。
                if (ActiveSceneId is { } activeId && IsManualOnly(activeId))
                {
                    return;
                }

                if (ActiveSceneId is not null)
                {
                    await DeactivateCoreAsync("无匹配场景", ct).ConfigureAwait(false);
                }

                return;
            }

            foreach (var scene in _store.Current.Scenes)
            {
                if (string.Equals(scene.Id, winner.SceneId, StringComparison.Ordinal) && HasExitTrigger(scene))
                {
                    _latched.Add(scene.Id);
                    break;
                }
            }

            if (string.Equals(winner.SceneId, ActiveSceneId, StringComparison.Ordinal))
            {
                await _plans.DetectDriftAsync(ct, DriftInterval).ConfigureAwait(false);
                return;
            }

            await ActivateCoreAsync(winner.SceneId, "自动触发", ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 重算「本拍刚退出」的进程名。只查配置里出现过的进程名：全量枚举系统进程没必要，
    /// 而 <see cref="IProcessScheduler.Find"/> 自带短周期快照，同轮重复查询不会重复枚举。
    /// </summary>
    private void RefreshExitFired()
    {
        _exitFired.Clear();

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var scene in _store.Current.Scenes)
        {
            if (!scene.Enabled)
            {
                continue;
            }

            foreach (var trigger in scene.Triggers)
            {
                if (string.Equals(trigger.Kind, SceneTriggerKinds.ProcessExited, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(trigger.Argument))
                {
                    // 原样保存参数：进程名归一化由调度器负责，这里不做二次加工。
                    names.Add(trigger.Argument);
                }
            }
        }

        if (names.Count == 0)
        {
            if (_lastProcessSeen.Count > 0)
            {
                _lastProcessSeen.Clear();
            }

            return;
        }

        foreach (var name in names)
        {
            var running = _scheduler.Find(name).Count > 0;

            // 首拍没有上一拍：服务启动前就退出的进程不该补一次动作，只记录状态。
            if (_lastProcessSeen.TryGetValue(name, out var wasRunning) && wasRunning && !running)
            {
                _exitFired.Add(name);
            }

            _lastProcessSeen[name] = running;
        }

        if (_lastProcessSeen.Count > names.Count)
        {
            foreach (var stale in _lastProcessSeen.Keys.Where(key => !names.Contains(key)).ToArray())
            {
                _lastProcessSeen.Remove(stale);
            }
        }
    }

    private static bool HasExitTrigger(Scene scene) =>
        scene.Triggers.Any(static trigger =>
            string.Equals(trigger.Kind, SceneTriggerKinds.ProcessExited, StringComparison.Ordinal));

    public async Task<SceneActivation> ActivateAsync(string sceneId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var scene = FindScene(sceneId);
            if (!_store.Current.Settings.ScenesEnabled)
            {
                return new SceneActivation(sceneId, false, "场景总开关已关闭。", []);
            }

            if (!scene.Enabled)
            {
                return new SceneActivation(sceneId, false, "场景已停用。", []);
            }

            return await ActivateCoreAsync(sceneId, "手动激活", ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 方案被改写后立即生效：若当前活动场景正在使用该方案，按场景优先级重新应用，
    /// 不等下一次触发评估。用户接管与更高优先级仍由账本拦截。
    /// </summary>
    public async Task<PlanApplyOutcome?> ReapplyIfActiveAsync(string planId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ActiveSceneId is not { } sceneId)
            {
                return null;
            }

            var scene = _store.Current.Scenes.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, sceneId, StringComparison.Ordinal));
            if (scene is null || !scene.Actions.Any(action => string.Equals(action.PlanId, planId, StringComparison.Ordinal)))
            {
                return null;
            }

            if (!_store.Current.Plans.Any(plan => string.Equals(plan.Id, planId, StringComparison.Ordinal)))
            {
                return null;
            }

            var outcome = await _plans.ApplyAsync(planId, $"scene:{sceneId}", ct).ConfigureAwait(false);
            _log.Info($"场景 {sceneId} 的方案 {planId} 内容已更新，按最新内容重新应用：{outcome.State}。");
            return outcome;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SceneActivation?> DeactivateAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 手动停用是对「保持生效」的明确否定：退出类场景的闩锁一并解除，
            // 否则下一拍它仍会凭旧闩锁重新胜出，用户的停用等于没做。
            _latched.Clear();

            return ActiveSceneId is null
                ? null
                : await DeactivateCoreAsync("手动停用", ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 上次退出没有走到停用流程时，账本里会留着属于场景的写入。只在同一启动周期内回退：
    /// 整机重启后固件里的值可能是用户有意保留的，此时按"未知"处理，不擅自改写。
    /// </summary>
    public async Task<IReadOnlyList<TargetOutcome>> RecoverAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var boot = _boot.BootTimeUtc;
            var previous = _store.Current.LastBootTimeUtc;

            // 容差内视为同一次开机：同一次开机内反复起停服务很常见（升级、调试），
            // 值没变就别把整份状态文件（含账本）重写一遍。
            if (previous is not { } last || (boot - last).Duration() > BootTolerance)
            {
                await _store.UpdateAsync(document => document with { LastBootTimeUtc = boot }, ct).ConfigureAwait(false);
            }

            var orphans = _plans.Entries
                .Where(static entry => entry.Source.StartsWith("scene:", StringComparison.Ordinal)
                                       && entry.Restorable
                                       && entry.Status is LedgerStatus.Applied or LedgerStatus.Unknown)
                .ToArray();

            if (orphans.Length == 0)
            {
                return [];
            }

            if (previous is null || (boot - previous.Value).Duration() > BootTolerance)
            {
                _log.Warn($"检测到整机重启，{orphans.Length} 项遗留写入保持原样，等待场景重新评估。");
                return [];
            }

            var outcomes = new List<TargetOutcome>();
            foreach (var source in orphans.Select(static entry => entry.Source).Distinct(StringComparer.Ordinal))
            {
                var sceneId = source.StartsWith("scene:", StringComparison.Ordinal) ? source["scene:".Length..] : null;
                var scene = sceneId is null
                    ? null
                    : _store.Current.Scenes.FirstOrDefault(candidate =>
                        string.Equals(candidate.Id, sceneId, StringComparison.Ordinal));

                if (scene is { RestoreOnExit: false })
                {
                    _log.Info($"场景 {sceneId} 要求保留写入，跳过启动回退。");
                    continue;
                }

                outcomes.AddRange(await _plans.RevertSourceAsync(source, ct).ConfigureAwait(false));
                _log.Info($"启动补回退：{source}（{(scene is null ? "场景已删除" : "上次退出未回退")}）。");
            }

            return outcomes;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SceneActivation?> ShutdownAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return ActiveSceneId is null
                ? null
                : await DeactivateCoreAsync("代理退出", ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SceneActivation> ActivateCoreAsync(string sceneId, string reason, CancellationToken ct)
    {
        var scene = FindScene(sceneId);

        if (ActiveSceneId is { } previous && !string.Equals(previous, sceneId, StringComparison.Ordinal))
        {
            await DeactivateCoreAsync($"切换到 {sceneId}", ct).ConfigureAwait(false);
        }

        var planIds = new List<string>();
        var applied = 0;
        var failed = 0;
        var skipped = 0;

        foreach (var action in scene.Actions)
        {
            var plan = _store.Current.Plans.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, action.PlanId, StringComparison.Ordinal));

            if (plan is null)
            {
                failed++;
                _log.Warn($"场景 {sceneId} 引用的方案 {action.PlanId} 不存在。");
                continue;
            }

            var outcome = await _plans.ApplyAsync(plan.Id, $"scene:{sceneId}", ct).ConfigureAwait(false);
            planIds.Add(plan.Id);

            switch (outcome.State)
            {
                case PlanApplyState.Applied:
                // 结果未知是「写下去了但确认不了」，不是失败；细节留在方案的 LastApply.Outcome 里。
                case PlanApplyState.Unknown:
                    applied++;
                    break;
                case PlanApplyState.NotApplied:
                    skipped++;
                    break;
                default:
                    failed++;
                    break;
            }
        }

        var decision = failed > 0
            ? $"部分生效：成功 {applied}，失败 {failed}，跳过 {skipped}。"
            : applied > 0
                ? $"已激活：{applied} 个方案生效。"
                : "已激活：没有可应用的方案。";

        Volatile.Write(ref _activeSceneId, sceneId);
        await UpdateSceneAsync(scene, decision, DateTimeOffset.Now, ct).ConfigureAwait(false);
        _log.Info($"场景 {sceneId} {reason}：{decision}");

        var result = new SceneActivation(sceneId, true, decision, planIds);
        Changed?.Invoke(result);
        return result;
    }

    private async Task<SceneActivation> DeactivateCoreAsync(string reason, CancellationToken ct)
    {
        var sceneId = ActiveSceneId;
        if (sceneId is null)
        {
            return new SceneActivation(string.Empty, false, "没有活动场景。", []);
        }

        var scene = _store.Current.Scenes.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, sceneId, StringComparison.Ordinal));

        var outcomes = scene is { RestoreOnExit: true }
            ? await _plans.RevertSourceAsync($"scene:{sceneId}", ct).ConfigureAwait(false)
            : Array.Empty<TargetOutcome>();

        // 退出方案必须排在回退之后：反过来的话退出方案写下的值会被紧接着的回退覆盖，
        // 用户看到的是「退出方案没生效」。它用独立来源 scene-exit:，与进入态的 scene: 互不干扰。
        var exitOutcome = scene is { ExitActions.Count: > 0 }
            ? await ApplyExitActionsAsync(scene, ct).ConfigureAwait(false)
            : null;

        Volatile.Write(ref _activeSceneId, null);

        var reverted = outcomes.Count(static outcome => outcome.Status == LedgerStatus.Reverted);
        var failed = outcomes.Count - reverted;
        var decision = scene is { RestoreOnExit: false }
            ? $"已停用（保留写入）：{reason}。"
            : failed > 0
                ? $"已停用：回退 {reverted} 项，失败 {failed} 项。"
                : $"已停用：回退 {reverted} 项。";

        if (exitOutcome is not null)
        {
            decision += $"退出方案：{exitOutcome}";
        }

        if (scene is not null)
        {
            await UpdateSceneAsync(scene, decision, scene.LastActivatedAt, ct).ConfigureAwait(false);
        }

        _log.Info($"场景 {sceneId} 停用：{decision}");

        var result = new SceneActivation(sceneId, false, decision, []);
        Changed?.Invoke(result);
        return result;
    }

    /// <summary>
    /// 应用退出方案。返回一句可读结论，写进场景的 LastOutcome 与日志。
    /// </summary>
    /// <remarks>
    /// 引用不存在的方案只记一条 WARN 并继续：退出方案是「顺手回落」，
    /// 不能因为它配错就把已经完成的回退一起算成失败。
    /// </remarks>
    private async Task<string> ApplyExitActionsAsync(Scene scene, CancellationToken ct)
    {
        var source = $"scene-exit:{scene.Id}";
        var applied = 0;
        var failed = 0;

        foreach (var action in scene.ExitActions)
        {
            var plan = _store.Current.Plans.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, action.PlanId, StringComparison.Ordinal));

            if (plan is null)
            {
                failed++;
                _log.Warn($"场景 {scene.Id} 的退出方案 {action.PlanId} 不存在。");
                continue;
            }

            var outcome = await _plans.ApplyAsync(plan.Id, source, ct).ConfigureAwait(false);
            if (outcome.State is PlanApplyState.Applied or PlanApplyState.Unknown)
            {
                applied++;
            }
            else
            {
                failed++;
            }
        }

        return failed > 0
            ? $"成功 {applied}，失败 {failed}。"
            : $"已应用 {applied} 个方案。";
    }

    private bool TriggersMatch(Scene scene)    {
        var nonManual = 0;

        foreach (var trigger in scene.Triggers)
        {
            switch (trigger.Kind)
            {
                case SceneTriggerKinds.Manual:
                    continue;
                case SceneTriggerKinds.Process:
                {
                    nonManual++;
                    var name = trigger.Argument;
                    if (string.IsNullOrWhiteSpace(name) || _scheduler.Find(name).Count == 0)
                    {
                        return false;
                    }

                    break;
                }

                case SceneTriggerKinds.ProcessExited:
                {
                    nonManual++;
                    var name = trigger.Argument;
                    if (string.IsNullOrWhiteSpace(name) || !_exitFired.Contains(name))
                    {
                        return false;
                    }

                    break;
                }

                case SceneTriggerKinds.PowerSource:
                {
                    nonManual++;
                    var expected = string.Equals(trigger.Argument, "ac", StringComparison.OrdinalIgnoreCase);
                    if (_powerStatus.OnAcPower != expected)
                    {
                        return false;
                    }

                    break;
                }

                default:
                    return false;
            }
        }

        return nonManual > 0;
    }

    private bool IsManualOnly(string sceneId) =>
        _store.Current.Scenes.FirstOrDefault(scene => string.Equals(scene.Id, sceneId, StringComparison.Ordinal))
            is { IsManualOnly: true };

    private Scene FindScene(string sceneId) =>
        _store.Current.Scenes.FirstOrDefault(scene => string.Equals(scene.Id, sceneId, StringComparison.Ordinal))
        ?? throw new CoreException(Zentwik.Contracts.Protocol.ErrorCodes.SceneNotFound, $"场景 {sceneId} 不存在。");

    private Task UpdateSceneAsync(Scene scene, string outcome, DateTimeOffset? activatedAt, CancellationToken ct) =>
        _store.UpdateAsync(
            document => document with
            {
                Scenes = document.Scenes
                    .Select(candidate => candidate.Id == scene.Id
                        ? candidate with { LastOutcome = outcome, LastActivatedAt = activatedAt }
                        : candidate)
                    .ToArray(),
            },
            ct);
}
