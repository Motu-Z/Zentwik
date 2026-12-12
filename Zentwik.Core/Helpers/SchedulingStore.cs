using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using Zentwik.Core.Services;
using Zentwik.Core.Serialization;

namespace Zentwik.Core.Helpers
{
    /// <summary>进程调度目标。只有「默认」和「掩码」两种。只有「默认」和「掩码」两种。</summary>
    public enum SchedulingTarget
    {
        None = 0,

        /// <summary>按掩码绑定，具体核集合由 <see cref="ScheduleRule.MaskId"/> 或快照值给出。</summary>
        TargetMask = 3
    }

    /// <summary>单条调度规则：进程名 → 目标 CCD / 自定义掩码。</summary>
    public sealed class ScheduleRule
    {
        /// <summary>规则 Id（32 位无横线 GUID）。本工程已裁定不做任何数据迁移，因此 Id 只有一条产生路径： 对象构造时生成，随下一次 Save 落盘。</summary>
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        /// <summary>进程名（含 .exe，如 "msedge.exe"）。</summary>
        public string Name { get; set; } = string.Empty;

        public SchedulingTarget Target { get; set; } = SchedulingTarget.None;

        /// <summary>自定义掩码引用（Target = TargetMask 时有效），指向 <see cref="MaskStore"/> 中的 Id。</summary>
        public string MaskId { get; set; } = string.Empty;

        /// <summary>自定义掩码的快照值（Target = TargetMask 时有效）。</summary>
        public CoreMask TargetMask { get; set; }

        /// <summary>规则来源路径（仅用于排障与界面回显）。规则本身按进程名匹配，路径不参与任何判断 —— 同一程序的多个安装位置 应该共用同一条规则，否则用户换个目录就要重配一次。</summary>
        public string Path { get; set; } = string.Empty;

        /// <summary>掩码名称快照。掩码被删除或改名后，旧规则仍能显示当初绑的区域， 且模型不必反查 IMaskStore —— 反查会让 POCO 依赖服务， 序列化与 AOT 裁剪都会跟着变复杂。</summary>
        public string MaskName { get; set; } = string.Empty;

        /// <summary>随规则一起保存的优先级档位（High / Above Normal / Normal / Below Normal / Low）。空字符串表示「这条规则不碰优先级」，只有掩码调度 —— 旧配置文件没有这个字段， 反序列化后就是空串，行为与升级前完全一致。</summary>
        public string Priority { get; set; } = string.Empty;

        /// <summary>绑定方式的快照。</summary>
        public MaskType BindType { get; set; } = MaskType.CpuSets;

        /// <summary>该规则是否启用。</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>旧版按 CCD 序号绑定的规则：落盘值是 1（CCD0）或 2（CCD1）。</summary>
        public bool IsLegacyCcd => (int)Target is 1 or 2;

        /// <summary>旧版 CCD 序号（<see cref="IsLegacyCcd"/> 为 true 时有效）。</summary>
        public int LegacyCcdIndex => IsLegacyCcd ? (int)Target - 1 : -1;

        /// <summary>把旧版 CCD 目标改写成掩码。已是掩码时返回 false。</summary>
        public bool ApplyLegacyMask(CoreMask mask, string maskId, string maskName)
        {
            if (!IsLegacyCcd)
                return false;

            Target = SchedulingTarget.TargetMask;
            TargetMask = mask;
            MaskId = maskId ?? string.Empty;
            MaskName = maskName ?? string.Empty;
            return true;
        }

        /// <summary>规则的展示名（如 "CCD 0"、"纯大核"、"0-7,16-23"）。</summary>
        public string Label
        {
            get
            {
                if (IsLegacyCcd)
                    return $"CCD {LegacyCcdIndex}";

                if (Target == SchedulingTarget.TargetMask)
                {
                    return string.IsNullOrEmpty(MaskName)
                        ? MaskFormatter.ToRangeText(TargetMask)
                        : MaskName;
                }

                return "默认";
            }
        }
    }

    /// <summary>schedules.json 的根对象。</summary>
    public sealed class SchedulingProfile
    {
        public List<ScheduleRule> Rules { get; set; } = new();
    }

    /// <summary>调度规则持久化：保存到 %APPDATA%\Zentwik\schedules.json。</summary>
    public class SchedulingStore : ISchedulingStore
    {
        private readonly ILogService _log;
        private readonly IAppPaths _paths;

        public SchedulingStore(ILogService log, IAppPaths paths)
        {
            ArgumentNullException.ThrowIfNull(log);
            _log = log;
            ArgumentNullException.ThrowIfNull(paths);
            _paths = paths;
        }

        private string FilePath => _paths.File("schedules.json");

        /// <summary>保护 Profile 引用与磁盘读写。</summary>
        private readonly object _sync = new();

        private SchedulingProfile _profile = new();

        /// <summary>当前规则集。这里返回的是**快照引用**而非拷贝： 读取方通常只做 Where/ToList 遍历，拷贝整份列表在每秒一次的轮询里没有必要。</summary>
        public SchedulingProfile Profile
        {
            get { lock (_sync) return _profile; }
        }

        public void Load()
        {
            lock (_sync)
            {
                try
                {
                    _profile = ReadFromDisk() ?? new SchedulingProfile();
                }
                catch
                {
                    _profile = new SchedulingProfile();
                }
            }
        }

        /// <summary>读盘。文件不存在或反序列化出 null 时返回 null， 让调用方自己决定「落成空档」还是「保持现状」。</summary>
        private SchedulingProfile? ReadFromDisk()
            => JsonFile.Read(FilePath, AppJsonContext.Default.SchedulingProfile);

        /// <summary>用给定规则集合覆盖并落盘（原子替换）。</summary>
        public void Save(IEnumerable<ScheduleRule> rules)
        {
            SchedulingProfile profile = new() { Rules = new List<ScheduleRule>(rules) };
            lock (_sync)
            {
                try
                {
                    JsonFile.Write(FilePath, profile, AppJsonContext.Default.SchedulingProfile);
                    _profile = profile;
                }
                catch (Exception ex)
                {
                    _log.Error($"保存调度规则失败：{ex.Message}");
                    throw;
                }
            }
        }

        /// <summary>恢复出厂：清空全部调度规则。</summary>
        public void ResetToFactory()
        {
            if (Profile.Rules.Count == 0)
                return;

            Save(Array.Empty<ScheduleRule>());
            _log.Info("全局重置：调度规则已清空");
        }

        /// <summary>从磁盘重新读取规则（供后台监听在每轮扫描前调用，让界面改动立即生效）。</summary>
        public void Reload()
        {
            lock (_sync)
            {
                try
                {
                    SchedulingProfile? loaded = ReadFromDisk();
                    if (loaded != null)
                        _profile = loaded;
                }
                catch
                {
                    // 读取失败：保持当前内存中的规则不变
                }
            }
        }

        /// <summary>是否存在「会实际生效」的调度规则。</summary>
        public bool HasEnabledRules => Profile.Rules.Any(IsEffective);

        /// <summary>根据进程名查询调度目标（无规则返回 null）。</summary>
        public ScheduleRule? LookupByName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return null;

            string normalized = name.Trim().ToLowerInvariant();
            return Profile.Rules.FirstOrDefault(rule =>
                !string.IsNullOrWhiteSpace(rule.Name) &&
                rule.Name.Trim().ToLowerInvariant() == normalized);
        }

        /// <summary>规则是否真会生效：启用、目标不是 None、进程名不为空，缺一不可。</summary>
        private static bool IsEffective(ScheduleRule rule) =>
            rule.Enabled &&
            rule.Target != SchedulingTarget.None &&
            !string.IsNullOrWhiteSpace(rule.Name);
    }
}
