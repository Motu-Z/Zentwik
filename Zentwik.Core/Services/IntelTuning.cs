using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Zentwik.Core.Smu;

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
        public const uint MsrPkgPowerLimit = 0x610;
        public const uint MsrPkgPowerInfo = 0x614;

        /// <summary>PL1/PL2 各 15 位，enable 位在 15 / 47。</summary>
        public const int PowerLimitMask = 0x7FFF;
        public const int PowerLimit2Shift = 32;
        public const int PowerEnable1Bit = 15;
        public const int PowerEnable2Bit = 47;

        /// <summary>时间窗 7 位（高 2 位尾数、低 5 位指数）：秒 = 2^Z × (1 + Y/4)，0 = 不限。</summary>
        public const int TimeWindow1Shift = 17;
        public const int TimeWindow2Shift = 49;
        public const int TimeWindowMask = 0x7F;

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

        /// <summary>每格瓦数 = 2^-unit，unit 取 MSR 0x614 bits 3:0；读不到按 1/8 W。</summary>
        public static double WattsPerUnit(ulong powerInfo)
        {
            int unit = (int)(powerInfo & 0xF);
            return unit is > 0 and <= 7 ? 1.0 / (1 << unit) : 0.125;
        }

        public static int DecodePowerLimit(ulong value, int shift)
            => (int)((value >> shift) & PowerLimitMask);

        public static uint EncodePowerLimit(int watts, double wattsPerUnit)
            => (uint)Math.Clamp(
                (int)Math.Round(watts / wattsPerUnit, MidpointRounding.AwayFromZero),
                0,
                PowerLimitMask);

        /// <summary>时间窗解码为秒；0 表示不限。</summary>
        public static int DecodeTimeWindow(ulong value, int shift)
        {
            int raw = (int)((value >> shift) & TimeWindowMask);
            if (raw == 0)
                return 0;

            int mantissa = (raw >> 5) & 0x3;
            int exponent = raw & 0x1F;
            return (int)Math.Round((1 + (mantissa / 4.0)) * (1 << exponent));
        }

        /// <summary>取最接近的合法档位；seconds 小于等于 0 写 0（不限）。</summary>
        public static uint EncodeTimeWindow(int seconds)
        {
            if (seconds <= 0)
                return 0;

            uint best = 0;
            double bestGap = double.MaxValue;

            for (int exponent = 0; exponent < 32; exponent++)
            {
                for (int mantissa = 0; mantissa < 4; mantissa++)
                {
                    // raw 0 表示不限，不能用来表达 1 秒。
                    if (exponent == 0 && mantissa == 0)
                        continue;

                    double candidate = (1 + (mantissa / 4.0)) * (1u << exponent);
                    double gap = Math.Abs(candidate - seconds);
                    if (gap >= bestGap)
                        continue;

                    bestGap = gap;
                    best = (uint)((mantissa << 5) | exponent);
                }
            }

            return best;
        }

        /// <summary>把 PL1/PL2 与短时窗口写进既有值，其余位（含 clamp）保持原样。</summary>
        public static ulong ComposePowerLimit(ulong current, uint pl1, uint pl2, uint timeWindow)
        {
            ulong value = current;

            value &= ~((ulong)PowerLimitMask);
            value |= (ulong)pl1;
            value |= 1UL << PowerEnable1Bit;

            value &= ~((ulong)PowerLimitMask << PowerLimit2Shift);
            value |= (ulong)pl2 << PowerLimit2Shift;
            value |= 1UL << PowerEnable2Bit;

            value &= ~((ulong)TimeWindowMask << TimeWindow2Shift);
            value |= (ulong)(timeWindow & TimeWindowMask) << TimeWindow2Shift;

            return value;
        }

    }

    /// <summary>
    /// 进方案与 tuning.json 的 Intel 调校块。字段为 null = 不碰；<c>Ratios</c> 为空 = 不碰倍频。
    /// </summary>
    public sealed class IntelTuningBlock
    {
        [JsonPropertyName("coreMilliVolts")]
        public int? CoreMilliVolts { get; set; }

        [JsonPropertyName("gpuMilliVolts")]
        public int? GpuMilliVolts { get; set; }

        [JsonPropertyName("cacheMilliVolts")]
        public int? CacheMilliVolts { get; set; }

        /// <summary>八档倍频，下标 0 = 1 个活跃核心。</summary>
        [JsonPropertyName("ratios")]
        public int[] Ratios { get; set; } = Array.Empty<int>();

        /// <summary>持续功耗上限（W）；null = 不碰。</summary>
        [JsonPropertyName("pl1Watts")]
        public int? Pl1Watts { get; set; }

        /// <summary>短时功耗上限（W）；null = 不碰。</summary>
        [JsonPropertyName("pl2Watts")]
        public int? Pl2Watts { get; set; }

        /// <summary>短时窗口（秒）；null = 不碰，0 = 不限。</summary>
        [JsonPropertyName("tauSeconds")]
        public int? TauSeconds { get; set; }

        [JsonIgnore]
        public bool IsEmpty =>
            CoreMilliVolts is null
            && GpuMilliVolts is null
            && CacheMilliVolts is null
            && Ratios.Length == 0
            && Pl1Watts is null
            && Pl2Watts is null
            && TauSeconds is null;

        public IntelTuningBlock Clone() => new()
        {
            CoreMilliVolts = CoreMilliVolts,
            GpuMilliVolts = GpuMilliVolts,
            CacheMilliVolts = CacheMilliVolts,
            Ratios = Ratios.Length == 0 ? Array.Empty<int>() : (int[])Ratios.Clone(),
            Pl1Watts = Pl1Watts,
            Pl2Watts = Pl2Watts,
            TauSeconds = TauSeconds
        };

        public IntelTuningRequest ToRequest() => new()
        {
            CoreMilliVolts = CoreMilliVolts,
            GpuMilliVolts = GpuMilliVolts,
            CacheMilliVolts = CacheMilliVolts,
            Ratios = Ratios.Length == 0 ? null : Ratios,
            Pl1Watts = Pl1Watts,
            Pl2Watts = Pl2Watts,
            TauSeconds = TauSeconds
        };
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

        public int? Pl1Watts { get; set; }
        public int? Pl2Watts { get; set; }
        public int? TauSeconds { get; set; }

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

        public int? Pl1Watts { get; set; }
        public int? Pl2Watts { get; set; }
        public int? TauSeconds { get; set; }

        /// <summary>回到首次读到的值，忽略上面的字段。</summary>
        public bool RestoreBaseline { get; set; }
    }

    /// <summary>
    /// Intel 调校通道。写入后立即回读，不一致即判失败。
    /// </summary>
    public sealed class IntelTuningSession : IDisposable
    {
        /// <summary>回读容差（mV）：寄存器按 1/1024 V 量化，取整会有 1 mV 误差。</summary>
        public const int VoltageTolerance = 2;

        private readonly IntelMsrDevice _device;
        private readonly object _gate = new();

        private IntelTuningSession(IntelMsrDevice device) => _device = device;

        public static IntelTuningSession? TryOpen(string modulePath)
        {
            IntelMsrDevice? device = IntelMsrDevice.TryOpen(modulePath);
            return device is null ? null : new IntelTuningSession(device);
        }

        public bool IsOpen => _device.IsOpen;

        public IntelTuningSnapshot Read()
        {
            lock (_gate)
            {
                IntelTuningSnapshot snapshot = new()
                {
                    CoreMilliVolts = ReadVoltage(IntelVoltagePlane.Core),
                    GpuMilliVolts = ReadVoltage(IntelVoltagePlane.Gpu),
                    CacheMilliVolts = ReadVoltage(IntelVoltagePlane.Cache),
                };

                if (_device.TryRead(IntelTuningCodec.MsrTurboRatioLimit, out ulong ratios))
                    snapshot.Ratios = IntelTuningCodec.DecodeRatios(ratios);

                ReadPowerLimits(snapshot);

                snapshot.Success = snapshot.CoreMilliVolts.HasValue
                    || snapshot.Ratios.Length > 0;
                if (!snapshot.Success)
                    snapshot.Error = "无法读取 MSR 0x150 与 0x1AD";

                return snapshot;
            }
        }

        public IntelTuningResult ApplyVoltage(IReadOnlyDictionary<IntelVoltagePlane, int> planes)
        {
            IntelTuningResult result = new();
            lock (_gate)
            {
                foreach ((IntelVoltagePlane plane, int milliVolts) in planes)
                {
                    string label = PlaneLabel(plane);

                    if (!_device.TryWrite(
                            IntelTuningCodec.MsrOcMailbox,
                            IntelTuningCodec.EncodeVoltageWrite(plane, milliVolts)))
                    {
                        result.Failures.Add($"{label}：写入被拒绝");
                        continue;
                    }

                    int? readBack = ReadVoltage(plane);
                    if (!readBack.HasValue)
                    {
                        result.Failures.Add($"{label}：无法回读");
                        continue;
                    }

                    if (Math.Abs(readBack.Value - milliVolts) > VoltageTolerance)
                    {
                        result.Failures.Add($"{label}：回读 {readBack.Value} mV，与写入 {milliVolts} mV 不一致");
                        continue;
                    }

                    result.Applied[label] = readBack.Value;
                }
            }

            result.AllSucceeded = result.Failures.Count == 0;
            return result;
        }

        public IntelTuningResult ApplyRatios(IReadOnlyList<int> ratios)
        {
            IntelTuningResult result = new();
            if (ratios.Count != IntelTuningCodec.RatioSlots)
            {
                result.Fatal = $"倍频档位应为 {IntelTuningCodec.RatioSlots} 项";
                return result;
            }

            lock (_gate)
            {
                ulong target = IntelTuningCodec.EncodeRatios(ratios);

                if (!_device.TryWrite(IntelTuningCodec.MsrTurboRatioLimit, target))
                {
                    result.Failures.Add("倍频上限：写入被拒绝");
                    result.AllSucceeded = false;
                    return result;
                }

                if (!_device.TryRead(IntelTuningCodec.MsrTurboRatioLimit, out ulong readBack))
                {
                    result.Failures.Add("倍频上限：无法回读");
                    result.AllSucceeded = false;
                    return result;
                }

                int[] actual = IntelTuningCodec.DecodeRatios(readBack);
                for (int i = 0; i < IntelTuningCodec.RatioSlots; i++)
                {
                    int expected = (int)((target >> (i * 8)) & 0xFF);
                    if (actual[i] != expected)
                        result.Failures.Add($"{i + 1} 核：回读 {actual[i]}，与写入 {expected} 不一致");
                }

                result.AllSucceeded = result.Failures.Count == 0;
            }

            return result;
        }

        private void ReadPowerLimits(IntelTuningSnapshot snapshot)
        {
            if (!_device.TryRead(IntelTuningCodec.MsrPkgPowerLimit, out ulong limit)
                || !_device.TryRead(IntelTuningCodec.MsrPkgPowerInfo, out ulong info))
            {
                return;
            }

            double unit = IntelTuningCodec.WattsPerUnit(info);
            snapshot.Pl1Watts = (int)Math.Round(IntelTuningCodec.DecodePowerLimit(limit, 0) * unit);
            snapshot.Pl2Watts = (int)Math.Round(
                IntelTuningCodec.DecodePowerLimit(limit, IntelTuningCodec.PowerLimit2Shift) * unit);
            snapshot.TauSeconds = IntelTuningCodec.DecodeTimeWindow(limit, IntelTuningCodec.TimeWindow2Shift);
        }

        public IntelTuningResult ApplyPowerLimits(int? pl1Watts, int? pl2Watts, int? tauSeconds)
        {
            IntelTuningResult result = new();

            if (pl1Watts is null && pl2Watts is null && tauSeconds is null)
            {
                result.AllSucceeded = true;
                return result;
            }

            if (pl1Watts is <= 0 || pl2Watts is <= 0 || tauSeconds is < 0)
            {
                result.Fatal = "功耗上限必须为正，窗口不能为负";
                return result;
            }

            lock (_gate)
            {
                if (!_device.TryRead(IntelTuningCodec.MsrPkgPowerLimit, out ulong current)
                    || !_device.TryRead(IntelTuningCodec.MsrPkgPowerInfo, out ulong info))
                {
                    result.Fatal = "无法读取 MSR 0x610 / 0x614";
                    return result;
                }

                double unit = IntelTuningCodec.WattsPerUnit(info);

                uint rawPl1 = pl1Watts.HasValue
                    ? IntelTuningCodec.EncodePowerLimit(pl1Watts.Value, unit)
                    : (uint)IntelTuningCodec.DecodePowerLimit(current, 0);

                uint rawPl2 = pl2Watts.HasValue
                    ? IntelTuningCodec.EncodePowerLimit(pl2Watts.Value, unit)
                    : (uint)IntelTuningCodec.DecodePowerLimit(current, IntelTuningCodec.PowerLimit2Shift);

                uint rawTau = tauSeconds.HasValue
                    ? IntelTuningCodec.EncodeTimeWindow(tauSeconds.Value)
                    : (uint)IntelTuningCodec.DecodeTimeWindow(current, IntelTuningCodec.TimeWindow2Shift);

                ulong target = IntelTuningCodec.ComposePowerLimit(current, rawPl1, rawPl2, rawTau);

                if (!_device.TryWrite(IntelTuningCodec.MsrPkgPowerLimit, target))
                {
                    result.Fatal = "写入 MSR 0x610 被拒绝（BIOS 可能锁了功耗限制）";
                    return result;
                }

                if (!_device.TryRead(IntelTuningCodec.MsrPkgPowerLimit, out ulong readBack))
                {
                    result.Failures.Add("功耗上限：写入后无法回读");
                    result.AllSucceeded = false;
                    return result;
                }

                // 只有请求里出现过的项才核对；未填的项沿用原值，不必报告。
                if (pl1Watts.HasValue)
                    Verify(item: "PL1", requested: pl1Watts.Value,
                        actual: (int)Math.Round(IntelTuningCodec.DecodePowerLimit(readBack, 0) * unit), result);

                if (pl2Watts.HasValue)
                    Verify(item: "PL2", requested: pl2Watts.Value,
                        actual: (int)Math.Round(
                            IntelTuningCodec.DecodePowerLimit(readBack, IntelTuningCodec.PowerLimit2Shift) * unit),
                        result);

                if (tauSeconds.HasValue)
                {
                    int actual = IntelTuningCodec.DecodeTimeWindow(readBack, IntelTuningCodec.TimeWindow2Shift);
                    if (actual != tauSeconds.Value)
                        result.Failures.Add($"Tau：回读 {actual} 秒，与写入 {tauSeconds.Value} 秒不一致");
                }

                result.AllSucceeded = result.Failures.Count == 0;
            }

            return result;
        }

        /// <summary>功耗上限按 1 W 容差判档：寄存器步进不是整瓦。</summary>
        private static void Verify(string item, int requested, int actual, IntelTuningResult result)
        {
            if (Math.Abs(actual - requested) <= 1)
            {
                result.Applied[item] = actual;
                return;
            }

            result.Failures.Add($"{item}：回读 {actual} W，与写入 {requested} W 不一致");
        }

        public IntelTuningResult Restore(IntelTuningSnapshot baseline)
        {
            IntelTuningResult result = new();

            Dictionary<IntelVoltagePlane, int> planes = new();
            if (baseline.CoreMilliVolts.HasValue)
                planes[IntelVoltagePlane.Core] = baseline.CoreMilliVolts.Value;
            if (baseline.GpuMilliVolts.HasValue)
                planes[IntelVoltagePlane.Gpu] = baseline.GpuMilliVolts.Value;
            if (baseline.CacheMilliVolts.HasValue)
                planes[IntelVoltagePlane.Cache] = baseline.CacheMilliVolts.Value;

            if (planes.Count > 0)
            {
                IntelTuningResult voltage = ApplyVoltage(planes);
                result.Failures.AddRange(voltage.Failures);
                foreach ((string key, int value) in voltage.Applied)
                    result.Applied[key] = value;
            }

            if (baseline.Ratios.Length == IntelTuningCodec.RatioSlots)
            {
                IntelTuningResult ratios = ApplyRatios(baseline.Ratios);
                result.Failures.AddRange(ratios.Failures);
            }

            result.AllSucceeded = result.Failures.Count == 0;
            return result;
        }

        private int? ReadVoltage(IntelVoltagePlane plane)
        {
            if (!_device.TryWrite(
                    IntelTuningCodec.MsrOcMailbox,
                    IntelTuningCodec.EncodeVoltageRead(plane)))
            {
                return null;
            }

            return _device.TryRead(IntelTuningCodec.MsrOcMailbox, out ulong value)
                ? IntelTuningCodec.DecodeVoltage(value)
                : null;
        }

        private static string PlaneLabel(IntelVoltagePlane plane) => plane switch
        {
            IntelVoltagePlane.Gpu => "核显电压",
            IntelVoltagePlane.Cache => "缓存电压",
            _ => "核心电压"
        };

        public void Dispose() => _device.Dispose();
    }
}
