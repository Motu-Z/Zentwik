using Zentwik.Contracts.Protocol;
using Zentwik.Contracts.Model;

using Zentwik.Core.State;

namespace Zentwik.Core.State;

/// <summary>
/// 自定义掩码库。与方案/场景同存一份 <c>state.json</c>：规则引用掩码 Id，分两个文件存就会有
/// 「规则先落盘、掩码后失败」的悬挂引用。
/// </summary>
public sealed class MaskLibrary(StateStore store)
{
    public IReadOnlyList<CpuMask> All => store.Current.Masks;

    /// <summary>新增或按 Id 覆盖。名称与套数在存储层把关：界面能被绕过，存储层才是唯一的关卡。</summary>
    public async Task<IReadOnlyList<CpuMask>> UpsertAsync(
        string? id,
        string? name,
        string? mask,
        string? type,
        CancellationToken ct = default)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || MaskNamePolicy.Weight(trimmed) > MaskNamePolicy.MaxWeight)
        {
            throw new CoreException(ErrorCodes.PayloadInvalid, $"掩码名称不能为空，且{MaskNamePolicy.Hint}。");
        }

        if (!CpuMaskRules.TryParse(mask, out var bits) || bits == 0)
        {
            throw new CoreException(ErrorCodes.PayloadInvalid, "掩码必须是非零的十六进制逻辑核位图。");
        }

        var masks = store.Current.Masks;
        var existing = string.IsNullOrWhiteSpace(id)
            ? null
            : masks.FirstOrDefault(mask => string.Equals(mask.Id, id, StringComparison.Ordinal));

        foreach (var other in masks)
        {
            if (existing is not null && string.Equals(other.Id, existing.Id, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(other.Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
            {
                throw new CoreException(ErrorCodes.PayloadInvalid, MaskNamePolicy.DuplicateError);
            }
        }

        // 新建才查上限；改已有的不增加条数。预置项由硬件决定条数，不占配额。
        if (existing is null && masks.Count(static mask => !mask.Preset) >= CpuMaskRules.MaxCount)
        {
            throw new CoreException(ErrorCodes.PayloadInvalid, $"最多只能保存 {CpuMaskRules.MaxCount} 套掩码。");
        }

        var updated = existing is null
            ? new CpuMask
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = trimmed,
                Mask = CpuMaskRules.Format(bits),
                Type = CpuMaskTypes.Parse(type),
            }
            : existing with
            {
                Name = trimmed,
                Mask = CpuMaskRules.Format(bits),
                Type = CpuMaskTypes.Parse(type),
            };

        var next = existing is null
            ? masks.Append(updated).ToArray()
            : masks.Select(mask => string.Equals(mask.Id, existing.Id, StringComparison.Ordinal) ? updated : mask).ToArray();

        var saved = await store.UpdateAsync(document => document with { Masks = next }, ct).ConfigureAwait(false);
        return saved?.Masks ?? next;
    }

    public async Task<IReadOnlyList<CpuMask>> DeleteAsync(string id, CancellationToken ct = default)
    {
        var next = store.Current.Masks
            .Where(mask => !string.Equals(mask.Id, id, StringComparison.Ordinal))
            .ToArray();

        var saved = await store.UpdateAsync(document => document with { Masks = next }, ct).ConfigureAwait(false);
        return saved?.Masks ?? next;
    }
}
