namespace Zentwik.Platform.Windows;

/// <summary>
/// 功耗墙命令的线上单位。RSMU 0x56/0xCB（功率）吃毫瓦，0x57/0x58（电流）吃毫安：
/// 四个命令都是「用户单位 × 1000」。这条换算是硬约束——按安培直送会把上限写成千分之一，
/// 固件钳到地板后整机只剩几瓦（2026-11-28 真机踩过）。
/// </summary>
public static class PowerLimitWire
{
    public const int Scale = 1000;

    public static int FromUserValue(int value) => checked(value * Scale);
}
