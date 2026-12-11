using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Zentwik.Core.Capabilities;
using Zentwik.Core.Helpers;
using Zentwik.Core.Ipc;
using Zentwik.Core.Serialization;
using Zentwik.Core.Services;

namespace Zentwik.Worker
{
    /// <summary>命名管道服务端：请求-响应，一行一条 JSON，每次请求一个连接。</summary>
    internal sealed partial class PipeServerService : IWorkerService
    {
        /// <summary>
        /// 把核心组铺成预置掩码项。
        ///
        /// 核心组由硬件决定，运行中不会变，所以只在启动时跑一次；
        /// 掩码库非空时 <see cref="IMaskStore.SeedPresets"/> 自己会跳过。
        /// </summary>
        private void SeedMaskPresets()
        {
            IReadOnlyList<CpuCoreGroup> groups = _cpuSets.CoreGroups;
            if (groups.Count == 0)
            {
                _log.Warn("核心组拓扑不可用，跳过预置掩码生成");
                return;
            }

            CpuVendor vendor = CpuVendorProbe.Detect();

            List<(string Name, CoreMask Mask)> presets = new(groups.Count);
            foreach (CpuCoreGroup group in groups)
            {
                presets.Add((
                    CpuVendorProbe.GroupName(vendor, group.Index, groups.Count),
                    group.Mask));
            }

            // 老版本按 CCD0 / Tile0 / 分组0 / 全核心 命名，这里一次性对齐到现行叫法。
            List<(string Legacy, string Current)> renames = new(groups.Count * 4 + 1);
            foreach (CpuCoreGroup group in groups)
            {
                string current = CpuVendorProbe.GroupName(vendor, group.Index, groups.Count);
                renames.Add(($"CCD{group.Index}", current));
                renames.Add(($"Tile{group.Index}", current));
                renames.Add(($"分组{group.Index}", current));
                renames.Add(($"处理器组 {group.Index}", current));
            }

            renames.Add(("全核心", CpuVendorProbe.GroupName(vendor, 0, groups.Count)));

            int renamed = _masks.RenamePresets(renames);
            if (renamed > 0)
                _log.Info($"预置掩码改名 {renamed} 条（按现行分组命名）");

            if (_cpuSets.PerformanceMask != 0)
                presets.Add(("P-Core", _cpuSets.PerformanceMask));

            if (_cpuSets.EfficiencyMask != 0)
                presets.Add(("E-Core", _cpuSets.EfficiencyMask));

            int added = _masks.SeedPresets(presets);
            if (added > 0)
                _log.Info($"生成 {added} 个预置掩码（{vendor}，{groups.Count} 个核心组）");
        }

        /// <summary>
        /// 旧版按 CCD 序号绑定的规则改写成掩码。
        ///
        /// 不改也能跑（ProcessWatcher 留了 ScheduleToCcd 兜底），改完才能让
        /// 「组数超过 2」和「核心组改名 / 删除」这些场景成立。
        /// </summary>
        private void MigrateLegacyCcdRules()
        {
            IReadOnlyList<CpuCoreGroup> groups = _cpuSets.CoreGroups;
            if (groups.Count == 0)
                return;

            List<ScheduleRule> rules = _scheduling.Profile.Rules.ToList();
            int migrated = 0;

            foreach (ScheduleRule rule in rules)
            {
                if (MigrateRule(rule, groups))
                    migrated++;
            }

            if (migrated > 0)
            {
                _scheduling.Save(rules);
                _log.Info($"已将 {migrated} 条旧版 CCD 规则改写为掩码");
            }

            MigratePlanSnapshots(groups);
        }

        /// <summary>
        /// 方案快照里的旧 CCD 规则一并改写。
        ///
        /// 只迁移 schedules.json 的话，方案里还是 `ccd|1`、实时规则已是 `mask|值`，
        /// 指纹永远不相等 —— 界面每次重启都把方案标成「未保存」。
        /// </summary>
        private void MigratePlanSnapshots(IReadOnlyList<CpuCoreGroup> groups)
        {
            foreach (PlanEntry plan in _plans.Items(PlanKind.Scheduling))
            {
                int changed = 0;

                foreach (ScheduleRule rule in plan.ScheduleRules)
                {
                    if (MigrateRule(rule, groups))
                        changed++;
                }

                if (changed == 0)
                    continue;

                _plans.Save(plan);
                _log.Info($"方案「{plan.Name}」里的 {changed} 条旧版 CCD 规则已改写成掩码");
            }
        }

        /// <summary>单条规则的 ccd → mask 改写。已经是掩码时返回 false。</summary>
        private bool MigrateRule(ScheduleRule rule, IReadOnlyList<CpuCoreGroup> groups)
        {
            int index = rule.LegacyCcdIndex;
            if (index < 0 || index >= groups.Count)
                return false;

            CpuCoreGroup group = groups[index];
            CustomMask? preset = _masks.Masks.FirstOrDefault(m => m.Mask == group.Mask);

            return rule.ApplyLegacyMask(
                group.Mask,
                preset?.Id ?? string.Empty,
                preset?.Name ?? MaskFormatter.ToRangeText(group.Mask));
        }
    }
}
