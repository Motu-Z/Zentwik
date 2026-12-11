using System;
using System.Collections.Generic;
using System.Threading;
using Xunit;
using Zentwik.Core.Helpers;
using Zentwik.Core.Services;
using Zentwik.Tests.Fakes;

namespace Zentwik.Tests
{
    /// <summary>Intel 方案：落盘往返、只含 Intel 时仍然应用、与 AMD 字段互斥。</summary>
    public sealed class IntelPlanTests
    {
        [Fact]
        public void Plan_IntelBlock_SurvivesSaveAndReload()
        {
            FakeAppPaths paths = new();
            FakeTuningStore tuning = new();
            FakeIntelChannel intel = new();

            CreatePlans(paths, tuning, intel).Save(new PlanEntry
            {
                Id = "i1",
                Kind = PlanKind.Tuning,
                Name = "降压",
                Vendor = CpuVendorNames.Intel,
                Intel = new IntelTuningBlock
                {
                    CoreMilliVolts = -80,
                    CacheMilliVolts = -40,
                    Ratios = new[] { 52, 50, 48, 46, 44, 42, 40, 38 }
                }
            });

            PlanEntry? entry = CreatePlans(paths, tuning, intel).Find(PlanKind.Tuning, "i1");

            Assert.NotNull(entry?.Intel);
            Assert.Equal("intel", entry!.Vendor);
            Assert.Equal(-80, entry.Intel!.CoreMilliVolts);
            Assert.Equal(-40, entry.Intel.CacheMilliVolts);
            Assert.Null(entry.Intel.GpuMilliVolts);
            Assert.Equal(8, entry.Intel.Ratios.Length);
            Assert.Equal(38, entry.Intel.Ratios[7]);
        }

        [Fact]
        public void ApplyFromStore_OnlyIntel_IsNotTreatedAsNothingToDo()
        {
            FakeTuningStore tuning = new();
            tuning.Save(new TuningProfile
            {
                Intel = new IntelTuningBlock { CoreMilliVolts = -70 }
            });

            FakeIntelChannel intel = new();

            TuningApplyOutcome outcome = BuildApply(tuning, intel).ApplyFromStore();

            Assert.False(outcome.Skipped);
            Assert.True(outcome.IntelApplied);
            Assert.True(outcome.Success);
            Assert.Equal(-70, intel.LastRequest!.CoreMilliVolts);
        }

        [Fact]
        public void ApplyFromStore_IntelReadBackMismatch_ReportsFailure()
        {
            FakeTuningStore tuning = new();
            tuning.Save(new TuningProfile
            {
                Intel = new IntelTuningBlock { CoreMilliVolts = -70 }
            });

            FakeIntelChannel intel = new() { Failures = { "核心电压：回读 -20 mV，与写入 -70 mV 不一致" } };

            TuningApplyOutcome outcome = BuildApply(tuning, intel).ApplyFromStore();

            Assert.False(outcome.Success);
            Assert.False(outcome.IntelApplied);
            Assert.Contains("核心电压", string.Join("；", outcome.Errors));
        }

        [Fact]
        public void ApplyFromStore_AmdPlanOnIntelMachine_SkipsInsteadOfFailing()
        {
            FakeTuningStore tuning = new();
            tuning.Save(new TuningProfile { CurveOptimizer = new[] { -20, -20 } });

            TuningApplyOutcome outcome = BuildApply(tuning, new FakeIntelChannel()).ApplyFromStore();

            Assert.True(outcome.Skipped);
            Assert.Empty(outcome.Errors);
        }

        [Theory]
        [InlineData(0x3u, 0.125)]
        [InlineData(0x1u, 0.5)]
        [InlineData(0x2u, 0.25)]
        public void WattsPerUnit_FollowsPowerInfoExponent(uint info, double expected)
        {
            Assert.Equal(expected, IntelTuningCodec.WattsPerUnit(info), 4);
        }

        [Fact]
        public void EncodeTimeWindow_NeverUsesRawZeroForRealWindow()
        {
            // raw 0 表示「不限」，用它表达 1 秒等于把限制关掉。
            Assert.Equal(0u, IntelTuningCodec.EncodeTimeWindow(0));
            Assert.NotEqual(0u, IntelTuningCodec.EncodeTimeWindow(1));

            uint raw = IntelTuningCodec.EncodeTimeWindow(28);
            Assert.Equal(28, IntelTuningCodec.DecodeTimeWindow((ulong)raw << 49, 49));
        }

        [Fact]
        public void ComposePowerLimit_KeepsUnrelatedBits()
        {
            // bit 63 是 clamp 位，写功耗上限不能碰它。
            ulong current = 1UL << 63;
            ulong composed = IntelTuningCodec.ComposePowerLimit(current, 1000, 1500, 1);

            Assert.NotEqual(0UL, composed & (1UL << 63));
            Assert.Equal(1000, IntelTuningCodec.DecodePowerLimit(composed, 0));
            Assert.Equal(1500, IntelTuningCodec.DecodePowerLimit(composed, IntelTuningCodec.PowerLimit2Shift));
        }

        [Fact]
        public void Plan_IntelBlock_KeepsPowerLimits()
        {
            FakeAppPaths paths = new();
            FakeTuningStore tuning = new();
            FakeIntelChannel intel = new();

            CreatePlans(paths, tuning, intel).Save(new PlanEntry
            {
                Id = "i2",
                Kind = PlanKind.Tuning,
                Name = "限功耗",
                Vendor = CpuVendorNames.Intel,
                Intel = new IntelTuningBlock { Pl1Watts = 65, Pl2Watts = 90, TauSeconds = 28 }
            });

            PlanEntry? entry = CreatePlans(paths, tuning, intel).Find(PlanKind.Tuning, "i2");

            Assert.Equal(65, entry?.Intel?.Pl1Watts);
            Assert.Equal(90, entry!.Intel!.Pl2Watts);
            Assert.Equal(28, entry.Intel.TauSeconds);
        }

        private static TuningApplyService BuildApply(FakeTuningStore tuning, FakeIntelChannel intel)
        {
            FakeUiSettingsStore settings = new();
            settings.Settings.ApplyTuningOnStartup = true;

            return new TuningApplyService(
                new FakeLogService(),
                settings,
                tuning,
                new UnsupportedAmdTuningChannel(),
                bootGuard: null,
                intel: intel);
        }

        private static PlanService CreatePlans(FakeAppPaths paths, FakeTuningStore tuning, FakeIntelChannel intel)
        {
            FakeLogService log = new();
            FakeUiSettingsStore settings = new();
            settings.Settings.ApplyTuningOnStartup = true;

            TuningApplyService apply = new(
                log, settings, tuning, new UnsupportedAmdTuningChannel(), bootGuard: null, intel: intel);

            PlanService plans = new(
                log,
                tuning,
                new FakeSchedulingStore(),
                apply,
                new FakeProcessWatcher(),
                paths,
                new FakePowerPolicyApi());

            plans.Load();
            return plans;
        }

        /// <summary>记录请求的 Intel 通道桩。</summary>
        private sealed class FakeIntelChannel : IIntelTuningChannel
        {
            public IntelTuningRequest? LastRequest { get; private set; }

            public List<string> Failures { get; } = new();

            public CpuVendor Vendor => CpuVendor.Intel;

            public TuningChannelStatus Status => TuningChannelStatus.Ready;

            public bool IsAvailable => true;

            public string? LastError => null;

            public bool WaitForAvailability(int maxSeconds = 60, CancellationToken token = default) => true;

            public IntelTuningSnapshot ReadIntelTuning() => new()
            {
                Success = true,
                CoreMilliVolts = -70,
                Ratios = new[] { 50, 50, 48, 46, 44, 42, 40, 38 }
            };

            public IntelTuningResult ApplyIntelTuning(IntelTuningRequest request)
            {
                LastRequest = request;
                IntelTuningResult result = new();

                foreach (string failure in Failures)
                    result.Failures.Add(failure);

                result.AllSucceeded = result.Failures.Count == 0;
                return result;
            }

            public void Dispose()
            {
            }
        }
    }
}
