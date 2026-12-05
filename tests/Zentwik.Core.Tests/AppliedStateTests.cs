using Xunit;
using Zentwik.Contracts.Model;
using Zentwik.Core;
using Zentwik.Core.Plans;
using Zentwik.Core.State;
using Zentwik.Core.Scenes;
using Zentwik.Core.Power;
using Zentwik.Core.Processes;
using Zentwik.Core.Diagnostics;

namespace Zentwik.Core.Tests;

/// <summary>
/// 账本语义只有一条：最后一次写入生效。这里钉住的是「回退基线怎么来的」与
/// 「哪些条目可以回退」，不再有所有权与优先级仲裁。
/// </summary>
public sealed class AppliedStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Begin_Records_Previous_And_Desired()
    {
        var ledger = new AppliedState();

        ledger.Begin("cpu.co.0", "scene:game", "0", "-20", "plan-1");

        var entry = Assert.Single(ledger.Entries);
        Assert.Equal("0", entry.PreviousValue);
        Assert.Equal("-20", entry.DesiredValue);
        Assert.Equal("scene:game", entry.Source);
        Assert.Equal("plan-1", entry.PlanId);
        Assert.Equal(LedgerStatus.Skipped, entry.Status);
        Assert.True(entry.Restorable);
    }

    [Fact]
    public void Second_Begin_Keeps_First_Baseline_While_Still_Held()
    {
        var ledger = new AppliedState();

        ledger.Begin("cpu.co.0", "scene:a", "0", "-10", "p1");
        ledger.Commit("cpu.co.0", "-10");
        ledger.Begin("cpu.co.0", "scene:b", "-10", "-25", "p2");
        ledger.Commit("cpu.co.0", "-25");

        var entry = Assert.Single(ledger.Entries);
        Assert.Equal("0", entry.PreviousValue);
        Assert.Equal("-25", entry.ActualValue);
        Assert.Equal("scene:b", entry.Source);
    }

    [Fact]
    public void Begin_After_Release_Takes_Current_Value_As_New_Baseline()
    {
        var ledger = new AppliedState();

        ledger.Begin("cpu.co.0", "scene:a", "0", "-10", "p1");
        ledger.Commit("cpu.co.0", "-10");
        ledger.MarkReverted("cpu.co.0", "0", success: true);

        ledger.Begin("cpu.co.0", "scene:b", "5", "-20", "p2");

        var entry = Assert.Single(ledger.Entries);
        Assert.Equal("5", entry.PreviousValue);
        Assert.Null(entry.ActualValue);
    }

    [Fact]
    public void Last_Writer_Wins_Regardless_Of_Source()
    {
        var ledger = new AppliedState();

        ledger.Begin("cpu.fmax", "user", "5000", "4000");
        ledger.Commit("cpu.fmax", "4000");
        ledger.Begin("cpu.fmax", "scene:game", "4000", "4200", "p1");
        ledger.Commit("cpu.fmax", "4200");

        var entry = Assert.Single(ledger.Entries);
        Assert.Equal("scene:game", entry.Source);
        Assert.Equal("4200", entry.ActualValue);
        Assert.Equal("5000", entry.PreviousValue);
    }

    [Fact]
    public void RevertCandidates_Only_Returns_Held_Restorable_Entries_Of_That_Source()
    {
        var ledger = new AppliedState();

        ledger.Begin("cpu.co.0", "scene:a", "0", "-10", "p1");
        ledger.Commit("cpu.co.0", "-10");
        ledger.Begin("cpu.co.1", "scene:b", "0", "-10", "p2");
        ledger.Commit("cpu.co.1", "-10");
        ledger.Begin("cpu.co.2", "scene:a", "0", "-10", "p1");
        ledger.MarkUserDirectWrite("cpu.co.2", "0", "-10");

        var candidates = ledger.RevertCandidates("scene:a");

        Assert.Equal(["cpu.co.0"], candidates.Select(static entry => entry.Target));
    }

    [Fact]
    public void Drifted_Compares_Desired_With_Actual()
    {
        var ledger = new AppliedState();

        ledger.Begin("cpu.fmax", "plan:p1", "5000", "4200", "p1");
        ledger.Commit("cpu.fmax", "4200");
        Assert.False(ledger.Get("cpu.fmax")!.Drifted);

        ledger.MarkDrifted("cpu.fmax", "4400");

        var entry = ledger.Get("cpu.fmax")!;
        Assert.True(entry.Drifted);
        Assert.Equal(LedgerStatus.Applied, entry.Status);
        Assert.Contains("4400", entry.Failure);
    }

    [Fact]
    public void User_Direct_Write_Is_Not_Restorable()
    {
        var ledger = new AppliedState();

        ledger.MarkUserDirectWrite("cpu.co.3", "0", "-30");

        var entry = Assert.Single(ledger.Entries);
        Assert.Equal("ui:direct", entry.Source);
        Assert.False(entry.Restorable);
        Assert.Null(entry.DesiredValue);
        Assert.Empty(ledger.RevertCandidates("ui:direct"));
    }

    [Fact]
    public void Reverted_Entry_Is_No_Longer_Held()
    {
        var ledger = new AppliedState();

        ledger.Begin("cpu.co.0", "scene:a", "0", "-10", "p1");
        ledger.Commit("cpu.co.0", "-10");
        ledger.MarkReverted("cpu.co.0", "0", success: true);

        var entry = ledger.Get("cpu.co.0")!;
        Assert.False(AppliedState.IsHeld(entry));
        Assert.Equal(LedgerStatus.Reverted, entry.Status);
        Assert.False(entry.Restorable);
    }

    [Fact]
    public void Failed_Revert_Stays_Held_So_It_Can_Be_Retried()
    {
        var ledger = new AppliedState();

        ledger.Begin("cpu.co.0", "scene:a", "0", "-10", "p1");
        ledger.Commit("cpu.co.0", "-10");
        ledger.MarkReverted("cpu.co.0", "-10", success: false, "回读失败。");

        var entry = ledger.Get("cpu.co.0")!;
        Assert.True(AppliedState.IsHeld(entry));
        Assert.True(entry.Restorable);
        Assert.Equal("回读失败。", entry.Failure);
    }

    [Fact]
    public void Unverified_Revert_Releases_Ownership_But_Keeps_A_Note()
    {
        var ledger = new AppliedState();

        ledger.Begin("cpu.power.limit.tdc", "plan:p1", "108", "120", "p1");
        ledger.MarkUnknown("cpu.power.limit.tdc", "无回读。");
        ledger.MarkRevertedUnverified("cpu.power.limit.tdc", "108", "已写回基线值，但无法确认。");

        var entry = ledger.Get("cpu.power.limit.tdc")!;
        Assert.False(AppliedState.IsHeld(entry));
        Assert.Equal(LedgerStatus.Reverted, entry.Status);
        Assert.NotNull(entry.Failure);
    }

    [Fact]
    public void Restore_Round_Trips_Entries()
    {
        var ledger = new AppliedState();
        ledger.Begin("cpu.co.0", "scene:a", "0", "-10", "p1");
        ledger.Commit("cpu.co.0", "-10");

        var restored = AppliedState.Restore(ledger.Entries);

        var entry = Assert.Single(restored.Entries);
        Assert.Equal("cpu.co.0", entry.Target);
        Assert.Equal("-10", entry.ActualValue);
    }
}
