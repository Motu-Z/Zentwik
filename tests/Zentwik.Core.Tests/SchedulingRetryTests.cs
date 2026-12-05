using Zentwik.Core;
using Zentwik.Core.Plans;
using Zentwik.Core.State;
using Zentwik.Core.Scenes;
using Zentwik.Core.Power;
using Zentwik.Core.Processes;
using Zentwik.Core.Diagnostics;
using Xunit;
using Zentwik.Contracts.Model;

namespace Zentwik.Core.Tests;

/// <summary>
/// 调度失败退避。序列与上限直接对齐 <c>AI_WORK_RULES.md:74</c>：
/// 2 秒起翻倍、5 次为限、封顶 60 秒。用可推进的时钟验证，不真的等。
/// </summary>
public sealed class SchedulingRetryTests
{
    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(4, 16)]
    [InlineData(5, 32)]
    [InlineData(6, 60)]
    [InlineData(10, 60)]
    public void Delay_Doubles_From_Two_Seconds_And_Caps_At_Sixty(int attempt, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), SchedulingRetryLedger.DelayOf(attempt));
    }

    [Fact]
    public void Failure_Blocks_Until_Due_Then_Allows_Again()
    {
        var clock = new ManualClock();
        var ledger = new SchedulingRetryLedger(clock);

        ledger.RecordFailure("sched.1.affinity", 100);

        Assert.True(ledger.ShouldSkip("sched.1.affinity", 100));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(ledger.ShouldSkip("sched.1.affinity", 100));
    }

    [Fact]
    public void Five_Failures_Stop_Retrying()
    {
        var clock = new ManualClock();
        var ledger = new SchedulingRetryLedger(clock);

        for (var i = 0; i < SchedulingRetryLedger.MaxAttempts; i++)
        {
            ledger.RecordFailure("sched.1.affinity", 100);
            clock.Advance(TimeSpan.FromMinutes(5));
        }

        // 时间再怎么推进也不再重试：到上限就停，直到 Clear（规则变更/写入成功）。
        Assert.True(ledger.ShouldSkip("sched.1.affinity", 100));

        ledger.Clear("sched.1.affinity", 100);
        Assert.False(ledger.ShouldSkip("sched.1.affinity", 100));
    }

    [Fact]
    public void Different_Process_Instance_Does_Not_Inherit_History()
    {
        var clock = new ManualClock();
        var ledger = new SchedulingRetryLedger(clock);

        for (var i = 0; i < SchedulingRetryLedger.MaxAttempts; i++)
        {
            ledger.RecordFailure("sched.1.affinity", 100);
        }

        // PID 复用后 startTicks 变了，就是另一个进程，历史不该带过去。
        Assert.False(ledger.ShouldSkip("sched.1.affinity", 200));
    }
}
