using System.Globalization;

namespace Zentwik.Domain.Processes;

/// <summary>掩码的下发方式。二者对进程的最终约束相同，差别在覆盖面与可撤销性。</summary>
public static class CpuMaskTypes
{
    /// <summary>CPU Sets（默认），按 CpuSetId 下发，不受 64 位掩码宽度限制。</summary>
    public const string CpuSets = "cpuSets";

    /// <summary>传统关联掩码，只有处理器组 0 能被正确表达。</summary>
    public const string AffinityMask = "affinityMask";

    public static readonly string[] All = [CpuSets, AffinityMask];

    /// <summary>不认识的写法一律按 CPU Sets：与加这个字段之前的行为一致。</summary>
    public static string Parse(string? value) =>
        string.Equals(value, AffinityMask, StringComparison.OrdinalIgnoreCase) ? AffinityMask : CpuSets;
}

/// <summary>一条用户自定义的核心掩码。规则靠 <see cref="Id"/> 引用，改名不影响绑定。</summary>
public sealed record CpuMask
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    /// <summary>逻辑核掩码，位 i = 1 表示包含逻辑处理器 i。存储为十六进制文本（如 <c>0xFFFF</c>）。</summary>
    public required string Mask { get; init; }

    public string Type { get; init; } = CpuMaskTypes.CpuSets;

    /// <summary>由核心组自动铺出来的预置项。只用于列表区分，能改名、能删、删了不重建。</summary>
    public bool Preset { get; init; }
}

/// <summary>名称上限按显示宽度算：全角计 2、半角计 1，12 权重即 6 个中文或 12 个英文。</summary>
public static class MaskNamePolicy
{
    public const int MaxWeight = 12;

    public const string Hint = "最多 6 个中文或 12 个英文";

    public const string DuplicateError = "这个名称已经用过了，请换一个。";

    public static int Weight(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var total = 0;
        for (var i = 0; i < text.Length; i++)
        {
            // 增补平面字符占两个 char，跳过低代理，避免重复计数。
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                total += 2;
                i++;
                continue;
            }

            total += WeightOf(text[i]);
        }

        return total;
    }

    private static int WeightOf(char c)
    {
        if (char.IsHighSurrogate(c) || char.IsLowSurrogate(c))
        {
            return 2;
        }

        int code = c;
        return code switch
        {
            >= 0x1100 and <= 0x115F => 2,
            >= 0x2E80 and <= 0xA4CF => 2,
            >= 0xAC00 and <= 0xD7A3 => 2,
            >= 0xF900 and <= 0xFAFF => 2,
            >= 0xFE30 and <= 0xFE4F => 2,
            >= 0xFF00 and <= 0xFF60 => 2,
            >= 0xFFE0 and <= 0xFFE6 => 2,
            _ => 1,
        };
    }
}

public static class CpuMaskRules
{
    /// <summary>自建掩码套数上限。只算非预置项：预置条数由硬件决定，不该占配额。</summary>
    public const int MaxCount = 10;

    /// <summary>置位的逻辑核数量。解析不了返回 0，调用方据此判断掩码是否有效。</summary>
    public static int CoreCount(string? mask)
    {
        if (!TryParse(mask, out var value))
        {
            return 0;
        }

        var count = 0;
        for (var bits = value; bits != 0; bits &= bits - 1)
        {
            count++;
        }

        return count;
    }

    public static bool TryParse(string? mask, out ulong value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(mask))
        {
            return false;
        }

        var span = mask.AsSpan().Trim();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            span = span[2..];
        }

        return span.Length > 0
               && ulong.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>规范化成 <c>0x</c> 前缀的大写十六进制，去掉前导零。</summary>
    public static string Format(ulong value) => $"0x{value:X}";
}
