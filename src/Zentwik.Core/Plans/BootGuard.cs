using System.Text.Json;
using Zentwik.Contracts.Json;
using Zentwik.Core.Diagnostics;
using Zentwik.Domain.Persistence;

namespace Zentwik.Core.Plans;

/// <param name="Blocked">本次是否禁止自动写入调校。</param>
/// <param name="Failures">当前连续失败次数。</param>
/// <param name="RecoveredFromCrash">上次启动是否在写入后没走完。</param>
public readonly record struct BootGuardSnapshot(bool Blocked, int Failures, bool RecoveredFromCrash);

/// <summary>护栏的只读视图，供 <c>boot.guard.status</c> 回显。</summary>
public readonly record struct BootGuardStatus(int Failures, int MaxFailures, bool Blocked, DateTimeOffset? LastAttemptAt, DateTimeOffset? BlockedAt);

/// <summary>
/// 防砖护栏。开机静默应用调校是唯一在用户看不见的时候写硬件的动作；
/// 一组让机器起不来的参数会变成「每次开机都更砖」的循环。
/// </summary>
/// <remarks>
/// 蓝屏、硬断电、卡在 SMU 写入里这三种情况，进程都没机会写「我失败了」。
/// 所以反着记：进危险窗口前先落标记，活着出来才擦掉；下次启动看到标记还在就说明上次没能活着出来。
/// 拦下来只是本次不写，调校数据一条都不删。
/// </remarks>
public sealed class BootGuard(string dataDirectory, DiagnosticLog log)
{
    /// <summary>连续多少次「写入后未正常完成」判定为不稳定。</summary>
    public const int MaxConsecutiveFailures = 3;

    private readonly Lock _gate = new();

    private string FilePath { get; } = Path.Combine(dataDirectory, "boot-guard.json");

    public BootGuardSnapshot Enter()
    {
        lock (_gate)
        {
            var state = Load();
            var recovered = state.Pending;

            if (recovered)
            {
                state = state with { Failures = state.Failures + 1 };
            }

            // 进来就清：本次要么写完并 MarkHealthy，要么被拦下来，两种都不该继续挂着。
            state = state with { Pending = false };
            var blocked = state.Failures >= MaxConsecutiveFailures;

            if (blocked)
            {
                state = state with { BlockedAt = DateTimeOffset.Now };
                log.Error(
                    $"启动护栏触发：连续 {state.Failures} 次启动在写入调校后未能正常完成，本次跳过自动调校。"
                    + "调校数据未删除，确认无问题后可在调校页手动重新应用。");
            }
            else if (recovered)
            {
                log.Warn(
                    $"上次启动在应用调校后未正常完成（连续 {state.Failures}/{MaxConsecutiveFailures} 次），"
                    + "再累计到上限将跳过开机调校。");
            }

            Save(state);
            return new BootGuardSnapshot(blocked, state.Failures, recovered);
        }
    }

    /// <summary>即将写 SMU：落危险标记。必须在第一次写入之前落盘。</summary>
    public void BeginWrite()
    {
        lock (_gate)
        {
            Save(Load() with { Pending = true, LastAttemptAt = DateTimeOffset.Now });
        }
    }

    /// <summary>已安全走完：清标记与计数。写入被硬件拒绝也算走完——砖的定义是起不来，不是参数被拒。</summary>
    public void MarkHealthy()
    {
        lock (_gate)
        {
            var state = Load();
            if (!state.Pending && state.Failures == 0 && state.BlockedAt is null)
            {
                return;
            }

            Save(state with { Pending = false, Failures = 0, BlockedAt = null });
        }
    }

    /// <summary>读当前状态，不产生副作用。</summary>
    public BootGuardStatus Read()
    {
        lock (_gate)
        {
            var state = Load();
            return new BootGuardStatus(
                state.Failures,
                MaxConsecutiveFailures,
                state.Failures >= MaxConsecutiveFailures,
                state.LastAttemptAt,
                state.BlockedAt);
        }
    }

    private BootGuardState Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new BootGuardState();
            }

            return JsonSerializer.Deserialize(File.ReadAllBytes(FilePath), ZentwikJson.Default.BootGuardState)
                   ?? new BootGuardState();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 读不出来就当作全新状态：宁可放过一次，也不要在启动阶段抛异常。
            return new BootGuardState();
        }
    }

    private void Save(BootGuardState state)
    {
        var temp = FilePath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(state, ZentwikJson.Default.BootGuardState));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 护栏自己写不进盘时不能拖垮启动。没有标记就没保护，这是已知的降级。
            log.Warn($"写入启动护栏状态失败：{ex.Message}");
        }
    }
}
