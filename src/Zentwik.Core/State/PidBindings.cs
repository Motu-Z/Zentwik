using Zentwik.Contracts.Model;

namespace Zentwik.Core.State;

public enum BindingField
{
    Affinity,
    Priority,
    CpuSets,
}

/// <summary>某个进程某一项的接管记录。只存在内存里：进程退出即失去意义，不跨重启保存。</summary>
public sealed record BindingClaim
{
    public required string Source { get; init; }

    public string? PlanId { get; init; }

    /// <summary>这条绑定来自用户在进程页的单次下发，而不是场景/方案规则。</summary>
    public bool UserOwned { get; init; }

    public string? Desired { get; init; }

    public string? Actual { get; init; }

    public string? Previous { get; init; }

    public LedgerStatus Status { get; init; }

    public string? Failure { get; init; }
}

/// <summary>一个 PID 上当前被接管的项。三项各自独立记录，互不影响。</summary>
public sealed record PidBinding
{
    public required int Pid { get; init; }

    public required long StartTicks { get; init; }

    public BindingClaim? Affinity { get; init; }

    public BindingClaim? Priority { get; init; }

    public BindingClaim? CpuSets { get; init; }

    public IEnumerable<BindingClaim> Claims
    {
        get
        {
            if (Affinity is not null)
            {
                yield return Affinity;
            }

            if (Priority is not null)
            {
                yield return Priority;
            }

            if (CpuSets is not null)
            {
                yield return CpuSets;
            }
        }
    }
}

/// <summary>
/// 进程级调度的接管表。语义照旧版两态：进程活着就维持、退出就丢弃、规则删除或禁用才解绑。
/// 因此它只在内存里——写回死进程没有意义，跨重启也没有可恢复的对象。
/// </summary>
public sealed class PidBindingStore
{
    private readonly Dictionary<int, long> _startTicks = [];
    private readonly Dictionary<(int Pid, BindingField Field), BindingClaim> _claims = [];

    public IReadOnlyList<PidBinding> Entries =>
        [.. _startTicks.Keys
            .Order()
            .Select(Get)
            .Where(static binding => binding is not null)
            .Select(static binding => binding!)];

    public PidBinding? Get(int pid) =>
        _startTicks.TryGetValue(pid, out var ticks)
            ? new PidBinding
            {
                Pid = pid,
                StartTicks = ticks,
                Affinity = Get(pid, BindingField.Affinity),
                Priority = Get(pid, BindingField.Priority),
                CpuSets = Get(pid, BindingField.CpuSets),
            }
            : null;

    public BindingClaim? Get(int pid, BindingField field) =>
        _claims.GetValueOrDefault((pid, field));

    /// <summary>登记 PID 实例。创建时间变化说明 PID 已被复用：旧绑定直接丢弃，绝不迁移到新进程。</summary>
    public void Touch(int pid, long startTicks)
    {
        if (startTicks == 0)
        {
            _startTicks.TryAdd(pid, 0);
            return;
        }

        if (_startTicks.TryGetValue(pid, out var known) && known != 0 && known != startTicks)
        {
            Remove(pid);
        }

        _startTicks[pid] = startTicks;
    }

    public void Set(int pid, BindingField field, BindingClaim claim)
    {
        _startTicks.TryAdd(pid, 0);
        _claims[(pid, field)] = claim;
    }

    public bool Remove(int pid, BindingField field) => _claims.Remove((pid, field));

    public bool Remove(int pid)
    {
        _startTicks.Remove(pid);
        return _claims.Remove((pid, BindingField.Affinity))
               | _claims.Remove((pid, BindingField.Priority))
               | _claims.Remove((pid, BindingField.CpuSets));
    }

    /// <summary>
    /// 两态剪枝：只保留本轮枚举到的存活进程。用户接管的项不参与剪枝（它不由规则产生，
    /// 只能由 PID 复用或用户自己清除），其余一律丢弃——进程已不存在，回退没有对象。
    /// </summary>
    public void Retain(IReadOnlySet<int> livePids)
    {
        foreach (var pid in _startTicks.Keys.ToArray())
        {
            if (livePids.Contains(pid))
            {
                continue;
            }

            if (Get(pid, BindingField.Affinity)?.UserOwned == true
                || Get(pid, BindingField.Priority)?.UserOwned == true
                || Get(pid, BindingField.CpuSets)?.UserOwned == true)
            {
                continue;
            }

            Remove(pid);
        }
    }

    public IEnumerable<(int Pid, BindingField Field, BindingClaim Claim)> ClaimsOf(string source) =>
        _claims
            .Where(pair => string.Equals(pair.Value.Source, source, StringComparison.Ordinal))
            .Select(static pair => (pair.Key.Pid, pair.Key.Field, pair.Value));

    public IEnumerable<(int Pid, BindingField Field, BindingClaim Claim)> ClaimsOfPlan(string planId) =>
        _claims
            .Where(pair => string.Equals(pair.Value.PlanId, planId, StringComparison.Ordinal))
            .Select(static pair => (pair.Key.Pid, pair.Key.Field, pair.Value));

    public IEnumerable<(int Pid, BindingField Field, BindingClaim Claim)> AllClaims =>
        _claims.Select(static pair => (pair.Key.Pid, pair.Key.Field, pair.Value));
}
