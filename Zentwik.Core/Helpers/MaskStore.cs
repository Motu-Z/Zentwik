using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Zentwik.Core.Services;
using Zentwik.Core.Serialization;

namespace Zentwik.Core.Helpers
{
    /// <summary>掩码的下发方式：CpuSets 默认 CPU 集；AffinityMask 传统亲和性，受 64 位宽度与处理器组限制，只支持处理器组 0。</summary>
    public enum MaskType
    {
        /// <summary>CPU 集（默认）。</summary>
        CpuSets = 0,

        /// <summary>关联掩码。</summary>
        AffinityMask = 1,
    }

    /// <summary>掩码类型的线上写法（cpuSets / affinityMask）。</summary>
    public static class MaskTypeNames
    {
        public const string CpuSets = "cpuSets";

        public const string AffinityMask = "affinityMask";

        public static MaskType Parse(string? value) =>
            string.Equals(value, AffinityMask, StringComparison.OrdinalIgnoreCase)
                ? MaskType.AffinityMask
                : MaskType.CpuSets;

        public static string ToName(MaskType type) =>
            type == MaskType.AffinityMask ? AffinityMask : CpuSets;
    }

    /// <summary>一条用户自定义的 CPU 核心掩码配置。</summary>
    public sealed class CustomMask
    {
        /// <summary>稳定 ID（用于规则引用，删除/改名不影响引用）。</summary>
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        /// <summary>用户自定义名称，如「纯大核」「CCD1 no SMT」。</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>逻辑核掩码，位 i = 1 表示包含逻辑处理器 i。</summary>
        public CoreMask Mask { get; set; }

        /// <summary>下发方式。老数据没有这个字段，反序列化后为 <see cref="MaskType.CpuSets"/>。</summary>
        public MaskType Type { get; set; }

        /// <summary>是否由核心组自动铺出来的预置项。</summary>
        public bool Preset { get; set; }

        /// <summary>已勾选的逻辑核数量（用于列表展示）。</summary>
        public int CoreCount => Mask.PopCount;
    }

    /// <summary>自定义掩码持久化：保存到 %APPDATA%\Zentwik\masks.json。</summary>
    public class MaskStore : IMaskStore
    {
        private readonly ILogService _log;
        private readonly IAppPaths _paths;

        public MaskStore(ILogService log, IAppPaths paths)
        {
            ArgumentNullException.ThrowIfNull(log);
            _log = log;
            ArgumentNullException.ThrowIfNull(paths);
            _paths = paths;
        }

        private string FilePath => _paths.File("masks.json");

        private readonly List<CustomMask> _masks = new();

        public IReadOnlyList<CustomMask> Masks => _masks;

        /// <summary>用户自建掩码套数上限。</summary>
        public const int MaxCount = 10;

        private int UserMaskCount => _masks.Count(m => !m.Preset);

        /// <summary>当前是否已经达到套数上限（新建前用它决定是否还允许加草稿）。</summary>
        public bool IsFull => UserMaskCount >= MaxCount;

        /// <summary>除某个 Id 之外已占用的名称，供重名校验使用。</summary>
        public IEnumerable<string> NamesExceptId(string? excludeId)
        {
            foreach (CustomMask m in _masks)
            {
                if (excludeId != null && string.Equals(m.Id, excludeId, StringComparison.Ordinal))
                    continue;
                yield return m.Name;
            }
        }

        /// <summary>任一掩码被新增 / 改名 / 删除时触发（用于联动主界面下拉框）。</summary>
        public event Action? Changed;

        public void Load()
        {
            try
            {
                List<CustomMask>? loaded = JsonFile.Read(FilePath, AppJsonContext.Default.ListCustomMask);
                if (loaded == null)
                    return;

                _masks.Clear();
                _masks.AddRange(loaded.Where(m => !string.IsNullOrWhiteSpace(m.Name)));
            }
            catch (Exception ex)
            {
                _log.Error($"读取自定义掩码失败：{ex.Message}");
            }
        }

        private void Save()
        {
            try
            {
                JsonFile.Write(FilePath, _masks, AppJsonContext.Default.ListCustomMask);
                Changed?.Invoke();
            }
            catch (Exception ex)
            {
                _log.Error($"保存自定义掩码失败：{ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// 掩码为何无法写入。
        /// </summary>
        public enum UpsertError
        {
            None = 0,
            /// <summary>名称为空或超出长度上限。</summary>
            BadName,
            /// <summary>与已有掩码重名（忽略大小写）。</summary>
            DuplicateName,
            /// <summary>已是第 11 套，超过 <see cref="MaxCount"/>。</summary>
            TooMany
        }

        /// <summary>把写入失败的原因翻译成一句可直接给用户看的话。</summary>
        public static string Describe(UpsertError error) => error switch
        {
            UpsertError.BadName => $"掩码名称不能为空，且{MaskNamePolicy.Hint}",
            UpsertError.DuplicateName => MaskNamePolicy.DuplicateError,
            UpsertError.TooMany => $"最多只能保存 {MaxCount} 套掩码",
            _ => string.Empty
        };

        /// <summary>恢复出厂：清空全部自定义掩码并落盘。</summary>
        public void ResetToFactory()
        {
            if (_masks.Count == 0)
                return;

            _masks.Clear();
            Save();
            _log.Info("全局重置：自定义掩码已清空");
        }

        /// <summary>新增或按 Id 覆盖一条掩码；失败返回 false 并给出原因。</summary>
        public bool Upsert(CustomMask mask, out UpsertError error)
        {
            string name = (mask.Name ?? string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(name) ||
                MaskNamePolicy.Weight(name) > MaskNamePolicy.MaxWeight)
            {
                error = UpsertError.BadName;
                return false;
            }

            CustomMask? existing = _masks.FirstOrDefault(m => m.Id == mask.Id);

            // 新建才查数量上限；改已有的不会增加条数
            if (existing == null && UserMaskCount >= MaxCount)
            {
                error = UpsertError.TooMany;
                return false;
            }

            foreach (CustomMask other in _masks)
            {
                if (ReferenceEquals(other, existing) || string.Equals(other.Id, mask.Id, StringComparison.Ordinal))
                    continue;

                if (string.Equals(other.Name.Trim(), name, StringComparison.OrdinalIgnoreCase))
                {
                    error = UpsertError.DuplicateName;
                    return false;
                }
            }

            mask.Name = name;

            if (existing != null)
            {
                existing.Name = mask.Name;
                existing.Mask = mask.Mask;
                existing.Type = mask.Type;
            }
            else
            {
                _masks.Add(mask);
            }

            error = UpsertError.None;
            Save();
            return true;
        }

        public void Remove(string id)
        {
            if (_masks.RemoveAll(m => m.Id == id) > 0)
                Save();
        }

        /// <summary>把核心组铺成预置掩码项，返回新增条数。只在掩码库为空时铺：铺完落盘，库里有东西就不再铺 —— 一次性动作不需要 账本去记「哪些铺过了」，库非空就是铺过了。</summary>
        public int SeedPresets(IEnumerable<(string Name, CoreMask Mask)> presets)
        {
            if (_masks.Count > 0)
                return 0;

            int added = 0;

            foreach ((string name, CoreMask mask) in presets)
            {
                if (mask.IsZero)
                    continue;

                _masks.Add(new CustomMask { Name = name, Mask = mask, Preset = true });
                added++;
            }

            if (added > 0)
                Save();

            return added;
        }

        /// <summary>把旧命名的预置项改成现行命名。只改 CustomMask.Preset 项且名字与旧名 完全一致，用户自己改过名的一律不碰。</summary>
        public int RenamePresets(IEnumerable<(string Legacy, string Current)> pairs)
        {
            int renamed = 0;

            foreach ((string legacy, string current) in pairs)
            {
                foreach (CustomMask mask in _masks)
                {
                    if (!mask.Preset || !string.Equals(mask.Name, legacy, StringComparison.Ordinal))
                        continue;

                    mask.Name = current;
                    renamed++;
                }
            }

            if (renamed > 0)
                Save();

            return renamed;
        }

        public CustomMask? FindById(string id) => _masks.FirstOrDefault(m => m.Id == id);

        public CustomMask? FindByName(string name) =>
            _masks.FirstOrDefault(m => m.Name == name);
    }
}
