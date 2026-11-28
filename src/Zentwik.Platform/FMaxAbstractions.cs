namespace Zentwik.Platform;

/// <summary>
/// AMD Boost 频率上限（FMax）读写接口。参数单位是 MHz 的**绝对频率**，由用户直接指定。
/// 它不是 Boost Clock Override / PBO 的 -1000…+200 MHz 有符号偏移参数（后者尚未实现），
/// 也不是 OC 定频（0x5F）或 CO（0x06/0x0A）。
/// </summary>
public interface IFMaxTuningProvider
{
    /// <summary>回读容差：固件按自身步进取整，差值超过该值视为写入未被接受。</summary>
    const int ToleranceMhz = 10;

    bool TryReadFMax(out int limitMhz, out string? error);

    /// <summary>
    /// 探测固件允许的绝对频率窗口：写一个极低值和一个极高值，回读得到上下限，最后还原原值。
    /// 读不到「默认 Boost」，所以只能靠钳制行为反推；平台若对越界值直接拒绝（回读不变），返回 false。
    /// </summary>
    bool TryProbeRange(out FMaxRangeInfo range, out string? error);

    FMaxWriteResult TryWriteFMax(int limitMhz, out string? error);
}

/// <summary>
/// FMax 写入结果。Unsupported 表示没有配置对应 SMU 写入命令（能力缺失），协调器按 Skipped 降级。
/// Failed 表示写入被拒、回读不符，或基线读为 0（基线未知，拒绝写入；0 不是"平台不支持"的证据）。
/// </summary>
/// <summary>固件允许的绝对频率窗口与当前值（MHz）。</summary>
public readonly record struct FMaxRangeInfo(int FloorMhz, int CeilingMhz, int CurrentMhz);

public enum FMaxWriteResult
{
    Applied,
    Unsupported,
    Failed,
}

/// <summary>应用时把用户指定的绝对频率钳到工具支持范围；不因越界拒绝输入，也不宣称固件上下限。</summary>
public static class FMaxTolerance
{
    public static bool Within(string? actual, string? desired) =>
        int.TryParse(actual, out var left)
        && int.TryParse(desired, out var right)
        && Math.Abs(left - right) <= IFMaxTuningProvider.ToleranceMhz;
}
