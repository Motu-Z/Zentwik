using Zentwik.Contracts.Model;

using Zentwik.Core.State;

namespace Zentwik.Core.State;

/// <summary>
/// 已下发写入的记录表。全部语义只有一条：<b>最后一次写入生效</b>。
///
/// 旧版这里是一套跨来源所有权仲裁（用户 &gt; 场景 &gt; 方案 &gt; 系统 + 优先级比较 + 四种拒绝原因），
/// 场景一多就没人能说清「为什么我改了没反应」。现在按旧版的直觉来：
/// 谁最后写，硬件就是谁的；账本只负责记住「写前是什么」以便回退，
/// 以及「方案要什么 / 实际是什么」以便提示不一致。
/// </summary>
public sealed class AppliedState
{
    private readonly Dictionary<string, LedgerEntry> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;

    public AppliedState(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    public IReadOnlyCollection<LedgerEntry> Entries => _entries.Values;

    public static AppliedState Restore(IEnumerable<LedgerEntry> entries, TimeProvider? clock = null)
    {
        var state = new AppliedState(clock);
        foreach (var entry in entries)
        {
            state._entries[entry.Target] = entry;
        }

        return state;
    }

    public LedgerEntry? Get(string target) => _entries.GetValueOrDefault(target);

    /// <summary>仍然生效（含结果未知）的条目：可以回退，也可以参与「实际值与方案值不一致」的对比。</summary>
    public static bool IsHeld(LedgerEntry entry) =>
        entry.Status is LedgerStatus.Applied or LedgerStatus.Unknown;

    public bool Remove(string target) => _entries.Remove(target);

    /// <summary>
    /// 记下一笔即将发生的写入。总是覆盖同目标的旧记录——这就是「最后写入生效」。
    /// 旧记录若仍在生效，沿用它的前值，避免链式写入把最初基线丢掉；
    /// 旧记录已结束（回退/失败）则以本次读到的值为新基线，不能用陈旧快照覆盖用户此后的改动。
    /// </summary>
    public void Begin(
        string target,
        string source,
        string? currentValue,
        string desiredValue,
        string? planId = null)
    {
        var now = _clock.GetUtcNow();

        if (_entries.TryGetValue(target, out var existing))
        {
            var stillHeld = IsHeld(existing);

            _entries[target] = existing with
            {
                PreviousValue = stillHeld || currentValue is null ? existing.PreviousValue : currentValue,
                ActualValue = stillHeld ? existing.ActualValue : null,
                DesiredValue = desiredValue,
                PlanId = planId ?? existing.PlanId,
                Source = source,
                Status = LedgerStatus.Skipped,
                Restorable = true,
                Failure = null,
                UpdatedAt = now,
            };
            return;
        }

        _entries[target] = new LedgerEntry
        {
            Target = target,
            PlanId = planId,
            PreviousValue = currentValue,
            DesiredValue = desiredValue,
            Source = source,
            Status = LedgerStatus.Skipped,
            Restorable = true,
            UpdatedAt = now,
        };
    }

    public void Commit(string target, string actualValue, Func<string, string, bool>? equivalent = null)
    {
        if (!_entries.TryGetValue(target, out var entry))
        {
            return;
        }

        var matched = entry.DesiredValue is { } desired
                      && (equivalent is null
                          ? string.Equals(actualValue, desired, StringComparison.Ordinal)
                          : equivalent(actualValue, desired));

        _entries[target] = entry with
        {
            ActualValue = actualValue,
            Status = matched ? LedgerStatus.Applied : LedgerStatus.Failed,
            Failure = matched ? null : $"回读 {actualValue} 与方案值 {entry.DesiredValue} 不一致。",
            UpdatedAt = _clock.GetUtcNow(),
        };
    }

    /// <summary>回读值写回记录但不改判定：用于「写进去了，固件按自己策略折算」这类既非成功也非失败的项。</summary>
    public void NoteActual(string target, string actualValue)
    {
        if (!_entries.TryGetValue(target, out var entry))
        {
            return;
        }

        _entries[target] = entry with { ActualValue = actualValue, UpdatedAt = _clock.GetUtcNow() };
    }

    public void Fail(string target, string reason)
    {
        if (!_entries.TryGetValue(target, out var entry))
        {
            return;
        }

        _entries[target] = entry with
        {
            Status = LedgerStatus.Failed,
            Failure = reason,
            UpdatedAt = _clock.GetUtcNow(),
        };
    }

    public void Skip(string target, string reason)
    {
        if (!_entries.TryGetValue(target, out var entry))
        {
            return;
        }

        _entries[target] = entry with
        {
            Status = LedgerStatus.Skipped,
            Failure = reason,
            UpdatedAt = _clock.GetUtcNow(),
        };
    }

    /// <summary>
    /// 没有可回退基线时标记为不可回退：仍由账本持有写入，但 revert 不再尝试它。
    /// 典型场景是功耗墙的 TDC/EDC——PM 表没有这两项的当前生效值。
    /// </summary>
    public void MarkNotRestorable(string target, string reason)
    {
        if (!_entries.TryGetValue(target, out var entry))
        {
            return;
        }

        _entries[target] = entry with
        {
            Restorable = false,
            Failure = reason,
            UpdatedAt = _clock.GetUtcNow(),
        };
    }

    public void MarkUnknown(string target, string reason)
    {
        if (!_entries.TryGetValue(target, out var entry))
        {
            return;
        }

        _entries[target] = entry with
        {
            Status = LedgerStatus.Unknown,
            Failure = reason,
            UpdatedAt = _clock.GetUtcNow(),
        };
    }

    /// <summary>
    /// 界面直写硬件的落账：记住写前实际值供界面展示「改前/改后」，但 Restorable=false，
    /// 场景退出与 plans.revert 不会去动它。
    /// </summary>
    public void MarkUserDirectWrite(string target, string? previousValue, string actualValue, string source = "ui:direct")
    {
        var now = _clock.GetUtcNow();
        _entries[target] = _entries.TryGetValue(target, out var existing)
            ? existing with
            {
                Source = source,
                PreviousValue = previousValue ?? existing.PreviousValue,
                DesiredValue = null,
                ActualValue = actualValue,
                Status = LedgerStatus.Applied,
                Restorable = false,
                Failure = null,
                UpdatedAt = now,
            }
            : new LedgerEntry
            {
                Target = target,
                Source = source,
                PreviousValue = previousValue,
                ActualValue = actualValue,
                Status = LedgerStatus.Applied,
                Restorable = false,
                UpdatedAt = now,
            };
    }

    /// <summary>外部改动：只更新实际值并留下说明，判定仍是 Applied——硬件没坏，只是与方案不同了。</summary>
    public void MarkDrifted(string target, string actualValue)
    {
        if (!_entries.TryGetValue(target, out var entry))
        {
            return;
        }

        _entries[target] = entry with
        {
            ActualValue = actualValue,
            Failure = $"实际值 {actualValue} 与方案值 {entry.DesiredValue} 不一致（外部改动或固件折算）。",
            UpdatedAt = _clock.GetUtcNow(),
        };
    }

    /// <summary>回退候选：属于该来源、仍在生效且可回退的条目。</summary>
    public IReadOnlyList<LedgerEntry> RevertCandidates(string source) =>
        Entries
            .Where(entry => string.Equals(entry.Source, source, StringComparison.Ordinal))
            .Where(static entry => IsHeld(entry) && entry.Restorable)
            .OrderBy(static entry => entry.Target, StringComparer.Ordinal)
            .ToList();

    public void MarkReverted(string target, string restoredValue, bool success, string? failure = null)
    {
        if (!_entries.TryGetValue(target, out var entry))
        {
            return;
        }

        // 回退失败仍算 Applied 且保持可回退：对象还在被改写后的状态，必须允许重试。
        _entries[target] = success
            ? entry with
            {
                Status = LedgerStatus.Reverted,
                ActualValue = restoredValue,
                Failure = null,
                Restorable = false,
                UpdatedAt = _clock.GetUtcNow(),
            }
            : entry with
            {
                Status = LedgerStatus.Applied,
                Failure = failure,
                Restorable = true,
                UpdatedAt = _clock.GetUtcNow(),
            };
    }

    /// <summary>
    /// 回退了但无法确认（无回读通道）：标记已回退并留痕。不谎称已核实，
    /// 但必须释放，否则条目永久被持有、方案删不掉、巡检也降不了频。
    /// </summary>
    public void MarkRevertedUnverified(string target, string restoredValue, string note)
    {
        if (!_entries.TryGetValue(target, out var entry))
        {
            return;
        }

        _entries[target] = entry with
        {
            Status = LedgerStatus.Reverted,
            ActualValue = restoredValue,
            Failure = note,
            Restorable = false,
            UpdatedAt = _clock.GetUtcNow(),
        };
    }
}
