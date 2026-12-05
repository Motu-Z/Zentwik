using Zentwik.Contracts.Model;

namespace Zentwik.Platform.Windows;

/// <summary>
/// RSMU Curve Shaper 边距的线上编码。一手来源：
/// ZenStates-Core `Hardware/Smu/Commands/SetCurveShaperMargin.cs:15-35` —— 整条命令只有 **一个** args[0]，
/// 三个温段与频段号全部位打包，不是四个独立参数。
/// 位布局：[31:24] 高温段、[23:16] 中温段、[15:8] 低温段、bit7 使能位、[6:0] 频段号。
/// 与 0x84 读回的解包顺序（`AmdSmuTuningProvider` 同段位）互为逆运算。
/// </summary>
public static class CurveShaperMargin
{
    /// <summary>单个温段的编码：先钳到 [-50,+30]（同上游），再取 sbyte 补码的低 8 位（-5 → 0xFB）。</summary>
    public static uint EncodeBand(int margin)
    {
        if (margin < CurveOptimizerBounds.L2MinOffset)
        {
            margin = CurveOptimizerBounds.L2MinOffset;
        }
        else if (margin > CurveOptimizerBounds.L2MaxOffset)
        {
            margin = CurveOptimizerBounds.L2MaxOffset;
        }

        return unchecked((byte)(sbyte)margin);
    }

    /// <summary>频段 <paramref name="tier"/> 的完整 args[0]。tier 超范围属调用方错误，由 provider 先校验。</summary>
    public static uint Encode(int tier, int low, int medium, int high) =>
        (EncodeBand(high) << 24)
        | (EncodeBand(medium) << 16)
        | (EncodeBand(low) << 8)
        | (1u << 7)
        | ((uint)tier & 0x7Fu);
}
