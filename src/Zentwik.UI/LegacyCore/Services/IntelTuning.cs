using System;
using System.Collections.Generic;

namespace Zentwik.Core.Services
{
    /// <summary>Intel 电压平面：核心、核显、缓存。位值对应 OC Mailbox 的 bit8..bit10。</summary>
    public enum IntelVoltagePlane
    {
        Core = 0,
        Gpu = 1,
        Cache = 2
    }

    /// <summary>
    /// Intel 调校编解码：电压偏移走 MSR 0x150（OC Mailbox），睿频上限走 MSR 0x1AD。
    /// </summary>
    public static class IntelTuningCodec
    {
        public const uint MsrOcMailbox = 0x150;
        public const uint MsrTurboRatioLimit = 0x1AD;

        /// <summary>bit21..31 为有符号 11 位偏移量，负值为降压。</summary>
        public const int VoltageMask = 0x7FF;
        public const int VoltageSignBit = 0x400;
        public const int VoltageShift = 21;

        /// <summary>毫伏换算系数：寄存器步进为 1/1024 V。</summary>
        public const double MilliVoltScale = 1.024;

        /// <summary>睿频档位数，对应 1 到 8 个活跃核心。</summary>
        public const int RatioSlots = 8;

        public static uint PlaneBits(IntelVoltagePlane plane) => plane switch
        {
            IntelVoltagePlane.Gpu => 1u << 8,
            IntelVoltagePlane.Cache => 1u << 9,
            _ => 0u
        };

        /// <summary>写命令：高位 0x80000011，低 32 位为电压数据。</summary>
        public static ulong EncodeVoltageWrite(IntelVoltagePlane plane, int milliVolts)
        {
            int scaled = (int)Math.Round(milliVolts * MilliVoltScale, MidpointRounding.AwayFromZero);
            uint data = (uint)((scaled & VoltageMask) << VoltageShift);
            return ((ulong)(0x80000011u | PlaneBits(plane)) << 32) | data;
        }

        /// <summary>读命令：高位 0x80000010，低 32 位留空。</summary>
        public static ulong EncodeVoltageRead(IntelVoltagePlane plane)
            => (ulong)(0x80000010u | PlaneBits(plane)) << 32;

        /// <summary>从邮箱读数还原偏移。负值为降压。</summary>
        public static int DecodeVoltage(ulong mailbox)
        {
            int raw = (int)((mailbox >> VoltageShift) & VoltageMask);
            if ((raw & VoltageSignBit) != 0)
                raw -= VoltageMask + 1;

            return (int)Math.Round(raw / MilliVoltScale, MidpointRounding.AwayFromZero);
        }

        /// <summary>八档倍频，下标 0 为「1 个活跃核心」，落在 bits 7:0（SDM 定义 TURBO_RATIO_LIMIT）。</summary>
        public static int[] DecodeRatios(ulong value)
        {
            int[] ratios = new int[RatioSlots];
            for (int i = 0; i < RatioSlots; i++)
                ratios[i] = (int)((value >> (i * 8)) & 0xFF);
            return ratios;
        }

        public static ulong EncodeRatios(IReadOnlyList<int> ratios)
        {
            ulong value = 0;
            for (int i = 0; i < RatioSlots && i < ratios.Count; i++)
                value |= (ulong)(uint)Math.Clamp(ratios[i], 0, 255) << (i * 8);
            return value;
        }

    }

    /// <summary>一次 Intel 调校读数。<c>null</c> 表示该平面读不到。</summary>
    public sealed class IntelTuningSnapshot
    {
        public bool Success { get; set; }
        public string? Error { get; set; }

        public int? CoreMilliVolts { get; set; }
        public int? GpuMilliVolts { get; set; }
        public int? CacheMilliVolts { get; set; }

        /// <summary>八档倍频；空表示读不到。</summary>
        public int[] Ratios { get; set; } = Array.Empty<int>();

    }

    /// <summary>写入结果。失败项按名称记录，供日志与界面提示。</summary>
    public sealed class IntelTuningResult
    {
        public bool AllSucceeded { get; set; }
        public string? Fatal { get; set; }
        public List<string> Failures { get; } = new();
        public Dictionary<string, int> Applied { get; } = new();
    }

    /// <summary>
    /// 一次写入请求。为 null 的平面不动；<c>Ratios</c> 为空不动倍频。
    /// </summary>
    public sealed class IntelTuningRequest
    {
        public int? CoreMilliVolts { get; set; }
        public int? GpuMilliVolts { get; set; }
        public int? CacheMilliVolts { get; set; }
        public int[]? Ratios { get; set; }

        /// <summary>回到首次读到的值，忽略上面的字段。</summary>
        public bool RestoreBaseline { get; set; }
    }
}
