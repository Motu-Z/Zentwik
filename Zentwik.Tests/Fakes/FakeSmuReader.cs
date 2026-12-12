using System.Threading;
using Zentwik.Core.Services;

namespace Zentwik.Tests.Fakes
{
    /// <summary>空壳 AMD 通道：默认不可用，写入返回全成功的空结果，不碰硬件。</summary>
    public sealed class FakeSmuReader : IAmdTuningChannel
    {
        /// <summary>是否声称 SMU 可写。默认 false（模拟没装驱动）。</summary>
        public bool Available { get; set; }

        public bool IsAvailable => Available;

        public TuningChannelStatus Status =>
            Available ? TuningChannelStatus.Ready : TuningChannelStatus.DriverUnavailable;

        public CpuVendor Vendor => CpuVendor.Amd;

        public string? LastError => Available ? null : "FakeSmuReader：测试不访问 SMU";

        public int CoreCount => 0;

        public SmuSnapshot ReadSnapshot() => new() { Success = true };

        public SmuWriteResult WriteCurveOptimizer(IReadOnlyList<int> margins) => new() { AllSucceeded = true };

        public SmuFMaxResult WriteFMax(uint mhz) => new() { AllSucceeded = true };

        public PowerLimitSnapshot ReadPowerLimits() => new() { Supported = Available };

        public PowerLimitResult ApplyPowerLimits(PowerLimitRequest request) => new();

        public bool WaitForAvailability(int maxSeconds = 60, CancellationToken token = default) => Available;

        public void Dispose()
        {
        }
    }
}
