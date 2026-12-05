using System.Text.Json.Serialization;

namespace Zentwik.Contracts.Model;

/// <summary>
/// TDC/EDC 的影子基线：没有回读通道，只能记住「我们请求过的值」。
/// BootTimeUtc 用于跨整机重启失效——重启后固件已复位，旧基线不再代表当前状态。
/// </summary>
/// <remarks>
/// 记的是请求值，不是观测值：固件是否折算、是否静默钳制都无从确认。
/// 因此对外表述只能是「声明的基线」，不能写成「当前生效值」。
/// </remarks>
public sealed record PowerLimitBaseline(int? TdcAmps, int? EdcAmps, DateTimeOffset BootTimeUtc)
{
    // 计算属性不进 state.json：它不是状态，写进去只会让读文件的人以为它是权威值。
    [JsonIgnore]
    public bool IsEmpty => TdcAmps is null && EdcAmps is null;
}
