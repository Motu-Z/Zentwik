using System.Globalization;

namespace Zentwik.Contracts.Model;

/// <summary>
/// Curve Optimizer 分层范围定义（见 knowledge/hardware/cpu/amd-curve-optimizer.md §5）：
/// L1（固件/AGESA 实际范围）AMD 未公开，观测负向常达 -50、正向多为 +30，二者不对称；
/// L2（软件输入钳制）为 Zentwik 的不对称软限制，不冒充固件上限。
/// </summary>
public static class CurveOptimizerBounds
{
    public const int L2MinOffset = -50;
    public const int L2MaxOffset = 30;

    public static bool IsWithinL2(int offset) => offset is >= L2MinOffset and <= L2MaxOffset;

    public static string FormatL2Rejection(int offset) =>
        $"CO 值 {offset} 超出 L2 软件输入钳制范围 [{L2MinOffset}, +{L2MaxOffset}]（不对称软限制；AMD 未公开 L1 固件/AGESA 范围）。";
}

/// <summary>
/// Intel MSR 0x150 电压偏移输入范围（仅当前会话有效，重启由固件恢复）。
/// </summary>
public static class IntelVoltageOffsetBounds
{
    public const int MinMillivolts = -150;
    public const int MaxMillivolts = 100;

    public static bool IsWithinRange(int millivolts) => millivolts is >= MinMillivolts and <= MaxMillivolts;

    public static string FormatRejection(int millivolts) =>
        $"Intel 电压偏移 {millivolts} mV 超出允许范围 [{MinMillivolts}, +{MaxMillivolts}] mV。";
}

/// <summary>
/// CPU Sets 规范解析、规范化与逻辑处理器映射校验（如 "0-3,8,10-11"）。
/// </summary>
public static class CpuSetSpec
{
    public static bool TryParse(string? spec, out IReadOnlyList<int> logicalIndices, out string? error)
    {
        logicalIndices = [];
        error = null;

        if (string.IsNullOrWhiteSpace(spec))
        {
            error = "CPU Sets 规范不能为空。";
            return false;
        }

        var result = new SortedSet<int>();
        foreach (var rawToken in spec.Split(',', StringSplitOptions.TrimEntries))
        {
            if (string.IsNullOrWhiteSpace(rawToken))
            {
                error = $"CPU Sets 包含空项：\"{spec}\"。";
                return false;
            }

            var dash = rawToken.IndexOf('-', StringComparison.Ordinal);
            if (dash < 0)
            {
                if (!int.TryParse(rawToken, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var single) || single < 0)
                {
                    error = $"无法解析 CPU Sets 索引 \"{rawToken}\"。";
                    return false;
                }

                result.Add(single);
                continue;
            }

            var left = rawToken[..dash].Trim();
            var right = rawToken[(dash + 1)..].Trim();
            if (!int.TryParse(left, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var start)
                || !int.TryParse(right, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var end)
                || start < 0
                || end < start)
            {
                error = $"无法解析 CPU Sets 范围 \"{rawToken}\"。";
                return false;
            }

            for (var i = start; i <= end; i++)
            {
                result.Add(i);
            }
        }

        if (result.Count == 0)
        {
            error = "CPU Sets 未包含任何逻辑处理器。";
            return false;
        }

        logicalIndices = [.. result];
        return true;
    }

    public static string Format(IEnumerable<int> logicalIndices) =>
        string.Join(",", logicalIndices.Distinct().Order());

    public static bool TryNormalize(string? spec, out string normalized, out string? error)
    {
        if (!TryParse(spec, out var indices, out error))
        {
            normalized = string.Empty;
            return false;
        }

        normalized = Format(indices);
        return true;
    }

    public static bool ValidateAndResolve(
        IReadOnlyList<int> requestedLogicalIndices,
        IReadOnlyDictionary<int, uint> logicalToCpuSetId,
        out uint[] cpuSetIds,
        out string? error)
    {
        cpuSetIds = [];
        error = null;

        if (requestedLogicalIndices.Count == 0)
        {
            error = "CPU Sets 未指定任何逻辑处理器。";
            return false;
        }

        var missing = requestedLogicalIndices.Where(idx => !logicalToCpuSetId.ContainsKey(idx)).ToArray();
        if (missing.Length > 0)
        {
            error = $"逻辑处理器 {string.Join(",", missing)} 不在系统 CPU Sets 拓扑中。";
            return false;
        }

        cpuSetIds = requestedLogicalIndices.Select(idx => logicalToCpuSetId[idx]).Distinct().ToArray();
        return true;
    }
}
