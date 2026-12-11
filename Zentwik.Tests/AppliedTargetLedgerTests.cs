using System.Collections.Generic;
using Zentwik.Core.Services;
using Xunit;

namespace Zentwik.Tests
{
    /// <summary>重复下发抑制：只有目标、方式、优先级都没变才跳过。</summary>
    public sealed class AppliedTargetLedgerTests
    {
        private static AppliedTargetLedger.Target Sample(ulong mask = 0xF0, bool byAffinityMask = false, string priority = "High")
            => new(mask, byAffinityMask, priority);

        [Fact]
        public void Same_target_matches()
        {
            AppliedTargetLedger ledger = new();
            ledger.Note(100, Sample());

            Assert.True(ledger.Matches(100, Sample()));
        }

        [Fact]
        public void Any_difference_does_not_match()
        {
            AppliedTargetLedger ledger = new();
            ledger.Note(100, Sample());

            Assert.False(ledger.Matches(100, Sample(mask: 0xF)));
            Assert.False(ledger.Matches(100, Sample(byAffinityMask: true)));
            Assert.False(ledger.Matches(100, Sample(priority: "Normal")));
            Assert.False(ledger.Matches(200, Sample()));
        }

        [Fact]
        public void Forget_makes_target_apply_again()
        {
            AppliedTargetLedger ledger = new();
            ledger.Note(100, Sample());
            ledger.NoteOrigin(100, "Normal");
            ledger.Forget(100);

            Assert.False(ledger.Matches(100, Sample()));
            Assert.Null(ledger.OriginOf(100));
            Assert.Equal(0, ledger.Count);
        }

        [Fact]
        public void Prune_drops_pid_that_is_gone()
        {
            AppliedTargetLedger ledger = new();
            ledger.Note(100, Sample());
            ledger.Note(200, Sample());
            ledger.NoteOrigin(100, "Below Normal");
            ledger.NoteOrigin(200, "Normal");

            ledger.PruneTo(new HashSet<int> { 200 });

            Assert.False(ledger.Matches(100, Sample()));
            Assert.True(ledger.Matches(200, Sample()));

            // PID 会被回收：留着旧的原值，下一个复用该 PID 的进程会被写回别人的档位
            Assert.Null(ledger.OriginOf(100));
            Assert.Equal("Normal", ledger.OriginOf(200));
        }

        [Fact]
        public void Clear_resets_everything()
        {
            AppliedTargetLedger ledger = new();
            ledger.Note(100, Sample());
            ledger.NoteOrigin(100, "Normal");
            ledger.Clear();

            Assert.False(ledger.Matches(100, Sample()));
            Assert.Null(ledger.OriginOf(100));
        }

        /// <summary>第一次读到的才是原值：后续下发不能把已被改过的档位当成原值记下来。</summary>
        [Fact]
        public void Origin_keeps_first_value()
        {
            AppliedTargetLedger ledger = new();
            ledger.NoteOrigin(100, "Below Normal");
            ledger.NoteOrigin(100, "High");

            Assert.Equal("Below Normal", ledger.OriginOf(100));
        }
    }
}
