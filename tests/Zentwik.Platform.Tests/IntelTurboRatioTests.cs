using Xunit;
using Zentwik.Platform.Windows;

namespace Zentwik.Platform.Tests;

/// <summary>
/// Intel 0x1AD 8 档倍频编码。按 Intel SDM 的 MSR_TURBO_RATIO_LIMIT 布局：1 核档在 [7:0]、
/// 8 核档在 [63:56]，与本地 <c>DecodeTurboRatio</c> 互逆。
/// 注：参考实现 UXTU（`Intel_Management.cs:172-205`）的数组顺序是「8 核→1 核」，
/// 与 SDM 相反；本实现以 SDM 为准。
/// 本机是 AMD，这里只有位域单测，没有任何真机验证。
/// </summary>
public sealed class IntelTurboRatioTests
{
    [Fact]
    public void First_Ratio_Occupies_Lowest_Byte()
    {
        var packed = IntelMsrBits.BuildTurboRatios([0x2A, 0x29, 0x28, 0x27, 0x26, 0x25, 0x24, 0x23]);

        Assert.Equal(0x232425262728292AL, packed);
        Assert.Equal(0x2A, IntelMsrBits.DecodeTurboRatio(packed, 1));
        Assert.Equal(0x23, IntelMsrBits.DecodeTurboRatio(packed, 8));
    }

    [Fact]
    public void Short_Lists_Only_Touch_The_Low_Bytes()
    {
        var packed = IntelMsrBits.BuildTurboRatios([0x30, 0x2F]);

        Assert.Equal(0x0000000000002F30L, packed);
        Assert.Equal(0x30, IntelMsrBits.DecodeTurboRatio(packed, 1));
        Assert.Equal(0x2F, IntelMsrBits.DecodeTurboRatio(packed, 2));
        Assert.Equal(0, IntelMsrBits.DecodeTurboRatio(packed, 8));
    }

    [Fact]
    public void Encoding_Round_Trips_Through_Decode()
    {
        int[] ratios = [42, 41, 40, 40, 38, 38, 37, 36];

        var decoded = IntelMsrBits.DecodeTurboRatios(IntelMsrBits.BuildTurboRatios(ratios));

        Assert.Equal(ratios, decoded);
    }

    [Fact]
    public void Ratios_Are_Clamped_To_A_Byte()
    {
        var packed = IntelMsrBits.BuildTurboRatios([300, -5]);

        Assert.Equal(0xFF, IntelMsrBits.DecodeTurboRatio(packed, 1));
        Assert.Equal(0x00, IntelMsrBits.DecodeTurboRatio(packed, 2));
    }

    [Fact]
    public void More_Than_Eight_Ratios_Is_Rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => IntelMsrBits.BuildTurboRatios([1, 2, 3, 4, 5, 6, 7, 8, 9]));
    }
}
