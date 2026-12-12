using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Zentwik.Core.Services
{
    /// <summary>功耗墙请求。null = 该项不改；功率 W、电流 A，下发前换算成 mW / mA。</summary>
    public sealed class PowerLimitRequest
    {
        [JsonPropertyName("fastWatts")]
        public int? FastWatts { get; set; }

        [JsonPropertyName("slowWatts")]
        public int? SlowWatts { get; set; }

        [JsonPropertyName("tdcAmps")]
        public int? TdcAmps { get; set; }

        [JsonPropertyName("edcAmps")]
        public int? EdcAmps { get; set; }

        [JsonIgnore]
        public bool IsEmpty =>
            FastWatts is null && SlowWatts is null && TdcAmps is null && EdcAmps is null;
    }

    public enum PowerLimitState
    {
        /// <summary>回读与请求在容差内一致。</summary>
        Applied,

        /// <summary>回读变了但与请求不符，固件按自身策略折算过。</summary>
        Diverged,

        /// <summary>SMU 收下了，但该项没有回读通道。</summary>
        Accepted,

        /// <summary>写入被拒，或回读与写前逐字相同。</summary>
        Rejected,
    }

    public sealed class PowerLimitItem
    {
        /// <summary>fast / slow / tdc / edc。</summary>
        [JsonPropertyName("item")]
        public string Item { get; set; } = string.Empty;

        [JsonPropertyName("requested")]
        public int Requested { get; set; }

        /// <summary>null = 该项没有回读通道。</summary>
        [JsonPropertyName("actual")]
        public int? Actual { get; set; }

        [JsonPropertyName("state")]
        public PowerLimitState State { get; set; }

        [JsonPropertyName("detail")]
        public string? Detail { get; set; }
    }

    /// <summary>PM 表里的生效上限（W）与熔断值。null = 读不到，不是「没有上限」。</summary>
    public sealed class PowerLimitSnapshot
    {
        [JsonPropertyName("supported")]
        public bool Supported { get; set; }

        /// <summary>STAPM 只读，命令在 MP1 邮箱。</summary>
        [JsonPropertyName("stapmWatts")]
        public int? StapmWatts { get; set; }

        [JsonPropertyName("fastWatts")]
        public int? FastWatts { get; set; }

        [JsonPropertyName("slowWatts")]
        public int? SlowWatts { get; set; }

        /// <summary>TDC VDD 当前生效上限；固件不提供回读的表版本为 null。</summary>
        [JsonPropertyName("tdcAmps")]
        public int? TdcAmps { get; set; }

        /// <summary>EDC VDD 当前生效上限；只有验证过的表版本才会回。</summary>
        [JsonPropertyName("edcAmps")]
        public int? EdcAmps { get; set; }

        /// <summary>出厂熔断值，作滑块上限。</summary>
        [JsonPropertyName("fusedFastWatts")]
        public int? FusedFastWatts { get; set; }

        [JsonPropertyName("fusedSlowWatts")]
        public int? FusedSlowWatts { get; set; }

        [JsonPropertyName("fusedTdcAmps")]
        public int? FusedTdcAmps { get; set; }

        /// <summary>接管前的系统值；null = 没被接管过。</summary>
        [JsonPropertyName("originFastWatts")]
        public int? OriginFastWatts { get; set; }

        [JsonPropertyName("originSlowWatts")]
        public int? OriginSlowWatts { get; set; }

        [JsonPropertyName("originTdcAmps")]
        public int? OriginTdcAmps { get; set; }

        [JsonPropertyName("originEdcAmps")]
        public int? OriginEdcAmps { get; set; }

        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }

    /// <summary>一次写入的汇总。Items 为空且 Fatal 非空 = 通道层面就没走通。</summary>
    public sealed class PowerLimitResult
    {
        [JsonPropertyName("items")]
        public List<PowerLimitItem> Items { get; set; } = new();

        [JsonPropertyName("snapshot")]
        public PowerLimitSnapshot? Snapshot { get; set; }

        [JsonPropertyName("fatal")]
        public string? Fatal { get; set; }
    }

    /// <summary>取值范围与回读判定。越界即拒，不静默钳到边界。</summary>
    public static class PowerLimits
    {
        public const int MinWatts = 1;
        public const int MaxWatts = 1000;
        public const int MinAmps = 1;
        public const int MaxAmps = 500;

        /// <summary>四个命令都吃「用户单位 × 1000」。</summary>
        public const int WireScale = 1000;

        /// <summary>PM 表按 1 W 取整，固件还有刷新滞后。</summary>
        public const int ReadBackToleranceWatts = 2;

        public static int ToWire(int value) => value * WireScale;

        /// <summary>fast / slow / tdc / edc 的界面用语；日志与提示共用同一套，不各写一份。</summary>
        public static string LabelOf(string item) => item switch
        {
            "fast" => "短时功耗",
            "slow" => "长时功耗",
            "tdc" => "持续电流",
            "edc" => "峰值电流",
            _ => item
        };

        /// <summary>回读值的单位跟着项走，功率 W、电流 A。</summary>
        public static string UnitOf(string item) => item is "tdc" or "edc" ? "A" : "W";

        public static string? Validate(PowerLimitRequest request)
        {
            if (request.IsEmpty)
                return "没有给出任何要修改的项";

            if (request.FastWatts is int fast && (fast < MinWatts || fast > MaxWatts))
                return $"短时功耗上限 {fast} W 超出 {MinWatts}-{MaxWatts}";

            if (request.SlowWatts is int slow && (slow < MinWatts || slow > MaxWatts))
                return $"长时功耗上限 {slow} W 超出 {MinWatts}-{MaxWatts}";

            if (request.TdcAmps is int tdc && (tdc < MinAmps || tdc > MaxAmps))
                return $"持续电流上限 {tdc} A 超出 {MinAmps}-{MaxAmps}";

            if (request.EdcAmps is int edc && (edc < MinAmps || edc > MaxAmps))
                return $"峰值电流上限 {edc} A 超出 {MinAmps}-{MaxAmps}";

            if (request.FastWatts is int f && request.SlowWatts is int s && s > f)
                return $"长时上限 {s} W 高于短时上限 {f} W";

            return null;
        }

        /// <summary>没落地的项按原因归并：同一句原因只报一次，前面列出撞上它的项。</summary>
        public static string DescribeRejected(IEnumerable<PowerLimitItem> items)
        {
            Dictionary<string, List<string>> byReason = new();

            foreach (PowerLimitItem item in items)
            {
                if (item.State != PowerLimitState.Rejected)
                    continue;

                string reason = string.IsNullOrWhiteSpace(item.Detail) ? "写入被拒" : item.Detail!;

                if (!byReason.TryGetValue(reason, out List<string>? labels))
                    byReason[reason] = labels = new List<string>();

                labels.Add(LabelOf(item.Item));
            }

            List<string> parts = new();

            foreach (KeyValuePair<string, List<string>> pair in byReason)
                parts.Add($"{string.Join("、", pair.Value)}：{pair.Key}");

            return string.Join("；", parts);
        }

        /// <summary>把请求值与写前 / 写后回读判成一档。</summary>
        public static PowerLimitState Classify(int requested, int? actual, int? previous)
        {
            if (actual is null)
                return PowerLimitState.Accepted;

            if (Math.Abs(actual.Value - requested) <= ReadBackToleranceWatts)
                return PowerLimitState.Applied;

            if (previous is null || previous.Value != actual.Value)
                return PowerLimitState.Diverged;

            return PowerLimitState.Rejected;
        }
    }
}
