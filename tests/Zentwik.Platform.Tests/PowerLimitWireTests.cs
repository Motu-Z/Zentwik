using Xunit;
using Zentwik.Platform.Fakes;
using Zentwik.Platform.Windows;

namespace Zentwik.Platform.Tests;

/// <summary>
/// 功耗墙命令的线上单位。2026-11-28 真机事故：TDC/EDC 按安培直送，固件当成毫安，
/// 上限被写成 1/1000 后钳到地板，整机只剩几瓦。这条测试锁死「用户单位 × 1000」。
/// </summary>
public sealed class PowerLimitWireTests
{
    [Theory]
    [InlineData(60, 60000)]
    [InlineData(108, 108000)]
    [InlineData(500, 500000)]
    public void Current_Is_Sent_In_Milliamps(int amps, int expected)
    {
        Assert.Equal(expected, PowerLimitWire.FromUserValue(amps));
    }

    [Theory]
    [InlineData(100, 100000)]
    [InlineData(160, 160000)]
    public void Power_Uses_The_Same_Scale(int watts, int expected)
    {
        Assert.Equal(expected, PowerLimitWire.FromUserValue(watts));
    }
}

/// <summary>
/// FMax 允许窗口的探测契约。真机行为是「越界钳制」而不是「拒绝」，
/// fake 必须同构，否则 Core 里的钳制相关断言会失真。
/// </summary>
public sealed class FMaxProbeTests
{
    [Fact]
    public void Probe_Returns_Configured_Window()
    {
        var fake = new FakeCpuTuningProvider(4) { FMaxFloorMhz = 4450, FMaxCeilingMhz = 5650, FMaxMhz = 4450 };

        Assert.True(fake.TryProbeRange(out var range, out var error), error);
        Assert.Equal(4450, range.FloorMhz);
        Assert.Equal(5650, range.CeilingMhz);
        Assert.Equal(4450, range.CurrentMhz);
    }

    [Fact]
    public void Write_Beyond_Ceiling_Is_Clamped_Not_Rejected()
    {
        var fake = new FakeCpuTuningProvider(4) { FMaxFloorMhz = 4450, FMaxCeilingMhz = 5650, FMaxMhz = 4450 };

        fake.TryWriteFMax(9000, out _);

        Assert.True(fake.TryReadFMax(out var actual, out _));
        Assert.Equal(5650, actual);
    }
}
