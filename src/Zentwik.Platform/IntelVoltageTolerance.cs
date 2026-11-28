namespace Zentwik.Platform;

/// <summary>
/// Intel 电压偏移的回读容差。OC Mailbox 把 mV 编码成 1/1024 V 定点，反解回来会差 1 mV 左右，
/// 所以「写后校验」与「重启核对 / 漂移检测」都不能用严格相等，否则把量化误差当成外部改动。
/// 容差与 <c>IntelMsrTuningProvider</c> 写后校验用的是同一个值，避免两处口径漂移。
/// </summary>
public static class IntelVoltageTolerance
{
    public const int ToleranceMillivolts = 2;

    public static bool Within(int actual, int desired) =>
        Math.Abs(actual - desired) <= ToleranceMillivolts;

    public static bool Within(string? actual, string? desired) =>
        int.TryParse(actual, out var left)
        && int.TryParse(desired, out var right)
        && Within(left, right);
}
