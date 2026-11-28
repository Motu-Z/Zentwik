using Xunit;
using Zentwik.Platform.Windows;

namespace Zentwik.Platform.Tests;

/// <summary>
/// 0xA6 的 args[0] 是**单个** uint 位打包，不是四个独立参数。
/// 一手来源：ZenStates-Core `Hardware/Smu/Commands/SetCurveShaperMargin.cs:15-35`。
/// 位布局：[31:24] 高温段、[23:16] 中温段、[15:8] 低温段、bit7 使能位、[6:0] 频段号。
/// </summary>
public sealed class CurveShaperMarginTests
{
    [Fact]
    public void Encodes_Bands_Enable_Bit_And_Tier_Into_Single_Uint()
    {
        // tier=2 / low=-5 / medium=0 / high=10
        //   high 10 → 0x0A << 24 = 0x0A000000
        //   med   0 → 0x00 << 16 = 0x00000000
        //   low  -5 → 0xFB << 8  = 0x0000FB00
        //   使能位  → 1 << 7      = 0x00000080
        //   tier 2 → 0x02        = 0x00000002
        Assert.Equal(0x0A00FB82u, CurveShaperMargin.Encode(2, -5, 0, 10));
    }

    [Fact]
    public void Encodes_Negative_Margins_As_Two_Complement_Byte()
    {
        Assert.Equal(0xFFu, CurveShaperMargin.EncodeBand(-1));
        Assert.Equal(0xCEu, CurveShaperMargin.EncodeBand(-50));
        Assert.Equal(0xFBu, CurveShaperMargin.EncodeBand(-5));
        Assert.Equal(0x1Eu, CurveShaperMargin.EncodeBand(30));
    }

    [Fact]
    public void Clamps_Bands_To_Signed_Range()
    {
        Assert.Equal(CurveShaperMargin.EncodeBand(-50), CurveShaperMargin.EncodeBand(-120));
        Assert.Equal(CurveShaperMargin.EncodeBand(30), CurveShaperMargin.EncodeBand(99));
    }

    [Fact]
    public void Enable_Bit_Is_Always_Set_And_Tier_Is_Masked_To_Seven_Bits()
    {
        // 全 0 边距：只剩使能位与频段号。
        Assert.Equal(0x80u, CurveShaperMargin.Encode(0, 0, 0, 0));
        Assert.Equal(0x84u, CurveShaperMargin.Encode(4, 0, 0, 0));

        // 越过 7 位的高位不能漏进使能位/边距字段。
        Assert.Equal(0x85u, CurveShaperMargin.Encode(0x85, 0, 0, 0));
    }

    [Fact]
    public void Encoding_Is_Inverse_Of_0x84_Decoding()
    {
        // 与 provider 的 0x84 解包同一段位：低 [15:8]、中 [23:16]、高 [31:24]。
        const int tier = 3;
        const int low = -30;
        const int medium = -7;
        const int high = 25;

        var packed = CurveShaperMargin.Encode(tier, low, medium, high);

        Assert.Equal(low, (int)unchecked((sbyte)((packed >> 8) & 0xFF)));
        Assert.Equal(medium, (int)unchecked((sbyte)((packed >> 16) & 0xFF)));
        Assert.Equal(high, (int)unchecked((sbyte)((packed >> 24) & 0xFF)));
        Assert.Equal(tier, (int)(packed & 0x7Fu));
        Assert.Equal(1u, (packed >> 7) & 1u);
    }
}
