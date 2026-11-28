using Xunit;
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
