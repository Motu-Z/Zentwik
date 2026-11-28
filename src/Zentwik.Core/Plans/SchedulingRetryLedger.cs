namespace Zentwik.Core.Plans;

/// <summary>
/// 调度失败的重试退避。按 <c>(target, startTicks)</c> 记账：PID 被复用后 startTicks 变化，
/// 旧记录自然失效，不会把上一个进程的失败史带到新进程上。
/// </summary>
/// <remarks>
/// 序列严格对齐 <c>AI_WORK_RULES.md:74</c>：2s 起翻倍、5 次为限、封顶 60s。
/// 时间通过 <see cref="TimeProvider"/> 取，单测可以推进时钟而不用真的等。
/// </remarks>
public sealed class SchedulingRetryLedger(TimeProvider clock)
{
    /// <summary>最多自动重试次数；到顶后不再自动重试，直到规则变更或进程实例更换。</summary>
    public const int MaxAttempts = 5;

    private static readonly TimeSpan BaseDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(60);

    private readonly Dictionary<string, Attempt> _attempts = [];

    private sealed record Attempt(int Count, DateTimeOffset NextDueUtc);

    /// <summary>本轮是否应当跳过该目标：未到下次到期时间，或已经用尽重试次数。</summary>
    public bool ShouldSkip(string target, long startTicks)
    {
        if (!_attempts.TryGetValue(Key(target, startTicks), out var attempt))
        {
            return false;
        }

        return attempt.Count >= MaxAttempts || clock.GetUtcNow() < attempt.NextDueUtc;
    }

    /// <summary>记一次失败并推算下次到期时间。第 5 次之后不再排期（<see cref="ShouldSkip"/> 恒为 true）。</summary>
    public void RecordFailure(string target, long startTicks)
    {
        var key = Key(target, startTicks);
        var count = _attempts.TryGetValue(key, out var existing) ? existing.Count + 1 : 1;
        _attempts[key] = new Attempt(count, clock.GetUtcNow() + DelayOf(count));
    }

    /// <summary>写入成功后清账：下一次失败重新从 2 秒起算。</summary>
    public void Clear(string target, long startTicks) => _attempts.Remove(Key(target, startTicks));

    /// <summary>第 N 次失败后的等待时长：2/4/8/16/32 秒，封顶 60 秒。</summary>
    public static TimeSpan DelayOf(int attempt)
    {
        var seconds = BaseDelay.TotalSeconds * Math.Pow(2, Math.Clamp(attempt - 1, 0, 5));
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxDelay.TotalSeconds));
    }

    private static string Key(string target, long startTicks) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{target}@{startTicks}");
}
