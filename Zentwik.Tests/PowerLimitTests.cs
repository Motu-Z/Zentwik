using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using Xunit;
using Zentwik.Core.Helpers;
using Zentwik.Core.Ipc;
using Zentwik.Core.Serialization;
using Zentwik.Core.Services;
using Zentwik.Tests.Fakes;
using Zentwik.Worker;

namespace Zentwik.Tests
{
    /// <summary>功耗墙的取值规则与管道语义。真机写入不可测，钉的是不碰硬件就能定死的部分。</summary>
    public sealed class PowerLimitTests
    {
        // ==================== 单位与范围 ====================

        [Theory]
        [InlineData(1, 1000)]
        [InlineData(55, 55000)]
        [InlineData(1000, 1000000)]
        public void ToWire_ScalesToMilli(int value, int expected)
            => Assert.Equal(expected, PowerLimits.ToWire(value));

        [Theory]
        [InlineData(0, null, null, null, "短时功耗")]
        [InlineData(1001, null, null, null, "短时功耗")]
        [InlineData(null, 0, null, null, "长时功耗")]
        [InlineData(null, null, 0, null, "持续电流")]
        [InlineData(null, null, 501, null, "持续电流")]
        [InlineData(null, null, null, 0, "峰值电流")]
        [InlineData(null, null, null, 501, "峰值电流")]
        public void Validate_RejectsOutOfRange(int? fast, int? slow, int? tdc, int? edc, string label)
        {
            PowerLimitRequest request = new()
            {
                FastWatts = fast,
                SlowWatts = slow,
                TdcAmps = tdc,
                EdcAmps = edc,
            };

            string? error = PowerLimits.Validate(request);

            Assert.NotNull(error);
            Assert.Contains(label, error);
        }

        [Fact]
        public void Validate_RejectsSlowAboveFast()
        {
            string? error = PowerLimits.Validate(new PowerLimitRequest { FastWatts = 60, SlowWatts = 80 });

            Assert.NotNull(error);
            Assert.Contains("60", error);
            Assert.Contains("80", error);
        }

        [Fact]
        public void Validate_AllowsSlowEqualToFast()
            => Assert.Null(PowerLimits.Validate(new PowerLimitRequest { FastWatts = 60, SlowWatts = 60 }));

        [Fact]
        public void Validate_EmptyRequest_IsRejected()
            => Assert.NotNull(PowerLimits.Validate(new PowerLimitRequest()));

        // ==================== 回读判档 ====================

        [Theory]
        [InlineData(55, 55, 50)]
        [InlineData(55, 56, 50)]
        [InlineData(55, 53, 50)]
        public void Classify_WithinTolerance_IsApplied(int requested, int actual, int previous)
            => Assert.Equal(
                PowerLimitState.Applied,
                PowerLimits.Classify(requested, actual, previous));

        [Fact]
        public void Classify_ChangedButNotEqual_IsDiverged()
        {
            // 固件折算过：值确实落进去了，不能报失败。
            Assert.Equal(
                PowerLimitState.Diverged,
                PowerLimits.Classify(requested: 100, actual: 65, previous: 55));
        }

        [Fact]
        public void Classify_Unchanged_IsRejected()
        {
            // 命令收下了、回读与写前逐字相同 = 值没落地。
            Assert.Equal(
                PowerLimitState.Rejected,
                PowerLimits.Classify(requested: 100, actual: 55, previous: 55));
        }

        [Fact]
        public void Classify_NoReadBackChannel_IsAccepted()
        {
            // EDC 没有回读通道：只能说命令收下了，不能谎报「已生效」。
            Assert.Equal(
                PowerLimitState.Accepted,
                PowerLimits.Classify(requested: 100, actual: null, previous: null));
        }

        [Fact]
        public void UnitOf_FollowsItemKind()
        {
            Assert.Equal("W", PowerLimits.UnitOf("fast"));
            Assert.Equal("W", PowerLimits.UnitOf("slow"));
            Assert.Equal("A", PowerLimits.UnitOf("tdc"));
            Assert.Equal("A", PowerLimits.UnitOf("edc"));
        }

        [Fact]
        public void Snapshot_SerializesCurrentAmps()
        {
            string json = JsonSerializer.Serialize(
                new PowerLimitSnapshot { Supported = true, TdcAmps = 108, EdcAmps = 200 },
                IpcJsonContext.Default.PowerLimitSnapshot);

            Assert.Contains("\"tdcAmps\":108", json);
            Assert.Contains("\"edcAmps\":200", json);
        }

        // ==================== 管道语义 ====================

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("{}")]
        public void ApplyPowerLimit_EmptyPayload_DoesNotReachChannel(string? payload)
        {
            StubAmdChannel amd = new();

            PipeResponse response = PipeServerService.RunApplyPowerLimit(amd, payload);

            Assert.False(response.Success);
            Assert.Null(response.Payload);
            Assert.Null(amd.LastRequest);
        }

        [Fact]
        public void ApplyPowerLimit_MalformedJson_IsRejected()
        {
            StubAmdChannel amd = new();

            PipeResponse response = PipeServerService.RunApplyPowerLimit(amd, "{\"fastWatts\":");

            Assert.False(response.Success);
            Assert.StartsWith("请求格式错误：", response.Message);
            Assert.Null(amd.LastRequest);
        }

        [Fact]
        public void ApplyPowerLimit_PassesOnlyGivenFields()
        {
            StubAmdChannel amd = new();

            PipeServerService.RunApplyPowerLimit(amd, "{\"slowWatts\":65}");

            Assert.NotNull(amd.LastRequest);
            Assert.Equal(65, amd.LastRequest!.SlowWatts);
            Assert.Null(amd.LastRequest.FastWatts);
            Assert.Null(amd.LastRequest.TdcAmps);
            Assert.Null(amd.LastRequest.EdcAmps);
        }

        [Fact]
        public void ApplyPowerLimit_RejectedItem_ReportsFailure()
        {
            StubAmdChannel amd = new();
            amd.Result.Items.Add(new PowerLimitItem
            {
                Item = "fast",
                Requested = 120,
                Actual = 55,
                State = PowerLimitState.Rejected,
                Detail = "回读仍是 55 W，值没有落地",
            });

            PipeResponse response = PipeServerService.RunApplyPowerLimit(amd, "{\"fastWatts\":120}");

            Assert.False(response.Success);
            Assert.Equal("短时功耗：回读仍是 55 W，值没有落地", response.Message);

            // 失败也要回逐项结果：界面要能显示哪项没落地，而不是只弹一句话。
            Assert.NotNull(response.Payload);
            PowerLimitResult? payload = JsonSerializer.Deserialize(
                response.Payload!, IpcJsonContext.Default.PowerLimitResult);

            Assert.NotNull(payload);
            Assert.Single(payload!.Items);
            Assert.Equal(PowerLimitState.Rejected, payload.Items[0].State);
        }

        [Fact]
        public void ApplyPowerLimit_SameReasonOnSeveralItems_MentionsItOnce()
        {
            StubAmdChannel amd = new();

            foreach (string key in new[] { "fast", "slow" })
            {
                amd.Result.Items.Add(new PowerLimitItem
                {
                    Item = key,
                    Requested = 120,
                    Actual = 82,
                    State = PowerLimitState.Rejected,
                    Detail = "回读仍是 82 W，值没有落地",
                });
            }

            PipeResponse response = PipeServerService.RunApplyPowerLimit(
                amd, "{\"fastWatts\":120,\"slowWatts\":120}");

            Assert.False(response.Success);
            Assert.Equal("短时功耗、长时功耗：回读仍是 82 W，值没有落地", response.Message);
        }

        [Fact]
        public void ApplyPowerLimit_DivergedItem_SucceedsButSaysScaling()
        {
            StubAmdChannel amd = new();
            amd.Result.Items.Add(new PowerLimitItem
            {
                Item = "fast",
                Requested = 100,
                Actual = 65,
                State = PowerLimitState.Diverged,
            });

            PipeResponse response = PipeServerService.RunApplyPowerLimit(amd, "{\"fastWatts\":100}");

            // 值确实变了 → 不算失败；但也不能说「已按你的值生效」。
            Assert.True(response.Success);
            Assert.Contains("折算", response.Message);
        }

        [Fact]
        public void ApplyPowerLimit_ChannelUnavailable_ReportsFatal()
        {
            StubAmdChannel amd = new() { Result = new PowerLimitResult { Fatal = "SMU 未初始化" } };

            PipeResponse response = PipeServerService.RunApplyPowerLimit(amd, "{\"fastWatts\":100}");

            Assert.False(response.Success);
            Assert.Equal("SMU 未初始化", response.Message);
            Assert.Null(response.Payload);
        }

        // ==================== 开机重新下发 ====================

        [Fact]
        public void ApplyFromStore_WritesStoredPowerLimits()
        {
            // DPTC 是会话级：值存在 tuning.json 里，开机必须重新写一遍才「还在」。
            StubAmdChannel amd = new();
            amd.Result.Items.Add(new PowerLimitItem
            {
                Item = "fast",
                Requested = 100,
                Actual = 100,
                State = PowerLimitState.Applied,
            });

            TuningApplyOutcome outcome = BuildService(amd, new PowerLimitRequest { FastWatts = 100 }).ApplyFromStore();

            Assert.False(outcome.Skipped);
            Assert.True(outcome.PowerLimitApplied);
            Assert.True(outcome.Success);

            Assert.NotNull(amd.LastRequest);
            Assert.Equal(100, amd.LastRequest!.FastWatts);
        }

        [Fact]
        public void ApplyFromStore_OnlyPowerLimit_IsNotTreatedAsNothingToDo()
        {
            // 只调了功耗墙的方案也得下发：判据不能只看 CO / FMax 有没有值。
            StubAmdChannel amd = new();
            amd.Result.Items.Add(new PowerLimitItem
            {
                Item = "slow",
                Requested = 80,
                Actual = 80,
                State = PowerLimitState.Applied,
            });

            TuningApplyOutcome outcome = BuildService(amd, new PowerLimitRequest { SlowWatts = 80 }).ApplyFromStore();

            Assert.False(outcome.Skipped);
            Assert.True(outcome.PowerLimitApplied);
        }

        [Fact]
        public void ApplyFromStore_RejectedPowerLimit_ReportsFailure()
        {
            StubAmdChannel amd = new();
            amd.Result.Items.Add(new PowerLimitItem
            {
                Item = "fast",
                Requested = 120,
                Actual = 55,
                State = PowerLimitState.Rejected,
                Detail = "回读仍是 55 W，值没有落地",
            });

            TuningApplyOutcome outcome = BuildService(amd, new PowerLimitRequest { FastWatts = 120 }).ApplyFromStore();

            Assert.False(outcome.Success);
            Assert.Contains("功耗墙", string.Join("；", outcome.Errors));
        }

        private static TuningApplyService BuildService(StubAmdChannel amd, PowerLimitRequest powerLimit)
        {
            FakeUiSettingsStore settings = new();
            settings.Settings.ApplyTuningOnStartup = true;

            FakeTuningStore tuning = new();
            tuning.Save(new TuningProfile { PowerLimit = powerLimit });

            return new TuningApplyService(new FakeLogService(), settings, tuning, amd);
        }

        [Fact]
        public void Plan_PowerLimit_SurvivesSaveAndReload()
        {
            // 源生成上下文漏登记就会静默丢字段，必须换实例重读才测得到。
            FakeAppPaths paths = new();
            FakeTuningStore tuning = new();

            CreatePlans(paths, tuning).Save(new PlanEntry
            {
                Id = "t1",
                Kind = PlanKind.Tuning,
                Name = "省电",
                PowerLimit = new PowerLimitRequest { FastWatts = 90, SlowWatts = 70, TdcAmps = 100 },
            });

            PlanService reloaded = CreatePlans(paths, tuning);
            PlanEntry? entry = reloaded.Find(PlanKind.Tuning, "t1");

            Assert.NotNull(entry?.PowerLimit);
            Assert.Equal(90, entry!.PowerLimit!.FastWatts);
            Assert.Equal(70, entry.PowerLimit.SlowWatts);
            Assert.Equal(100, entry.PowerLimit.TdcAmps);
            Assert.Null(entry.PowerLimit.EdcAmps);
        }

        [Fact]
        public void PlanApply_HandsPowerLimitToTheStore()
        {
            // 应用方案 = 把方案写进 tuning.json 再下发；这一步丢了，开机就没得重发。
            FakeAppPaths paths = new();
            FakeTuningStore tuning = new();
            PlanService plans = CreatePlans(paths, tuning);

            plans.Save(new PlanEntry
            {
                Id = "t2",
                Kind = PlanKind.Tuning,
                Name = "安静",
                PowerLimit = new PowerLimitRequest { SlowWatts = 65 },
            });

            PlanApplyResult result = plans.Apply(PlanKind.Tuning, "t2");

            Assert.True(result.Success);
            Assert.Equal(65, tuning.Profile.PowerLimit!.SlowWatts);
        }

        private static PlanService CreatePlans(FakeAppPaths paths, FakeTuningStore tuning)
        {
            FakeLogService log = new();
            FakeUiSettingsStore settings = new();
            settings.Settings.ApplyTuningOnStartup = true;

            TuningApplyService apply = new(log, settings, tuning, new FakeSmuReader { Available = true });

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

        /// <summary>只回预设结果的 AMD 通道；不碰硬件，也不校验请求（校验另有测试）。</summary>
        private sealed class StubAmdChannel : IAmdTuningChannel
        {
            public PowerLimitResult Result { get; set; } = new();

            public PowerLimitRequest? LastRequest { get; private set; }

            public CpuVendor Vendor => CpuVendor.Amd;

            public TuningChannelStatus Status => TuningChannelStatus.Ready;

            public bool IsAvailable => true;

            public string? LastError => null;

            public int CoreCount => 0;

            public SmuSnapshot ReadSnapshot() => new() { Success = true };

            public SmuWriteResult WriteCurveOptimizer(IReadOnlyList<int> margins) => new() { AllSucceeded = true };

            public SmuFMaxResult WriteFMax(uint mhz) => new() { AllSucceeded = true };

            public PowerLimitSnapshot ReadPowerLimits() => new() { Supported = true };

            public PowerLimitResult ApplyPowerLimits(PowerLimitRequest request)
            {
                LastRequest = request;
                return Result;
            }

            public bool WaitForAvailability(int maxSeconds = 60, CancellationToken token = default) => true;

            public void Dispose()
            {
            }
        }
    }
}
