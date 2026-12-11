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
        /// <summary>进程列表查询可接受的快照年龄。</summary>
        private static readonly TimeSpan ProcessSnapshotMaxAge = TimeSpan.FromSeconds(2);

        /// <summary>进程列表 + 规则命中。2 秒内的快照直接复用，过期才现采。</summary>
        internal Task<PipeResponse> RunQueryProcessesAsync()
        {
            IReadOnlyList<ProcessRefresher.Entry> snapshot =
                _refresher.TryGetSnapshot(ProcessSnapshotMaxAge)
                ?? _refresher.SampleOnSamplerThread(TimeSpan.FromSeconds(2));

            List<ProcessEntryPayload> items = BuildProcessEntries(
                snapshot,
                _scheduling.Profile.Rules);

            return Task.FromResult(new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = $"共 {items.Count} 个进程",
                Payload = JsonSerializer.Serialize(items, IpcJsonContext.Default.ListProcessEntryPayload)
            });
        }

        /// <summary>采样条目 → 协议条目，用与下发绑定时同一份规则匹配算 matchedRuleName。</summary>
        internal static List<ProcessEntryPayload> BuildProcessEntries(
            IReadOnlyList<ProcessRefresher.Entry> entries,
            IReadOnlyList<ScheduleRule> rules)
        {
            List<ProcessEntryPayload> items = new(entries.Count);

            // 与真正下发绑定时同一份索引：跳过未启用、双方 Trim、忽略大小写。
            Dictionary<string, ScheduleRule> index = ProcessWatcher.BuildRuleIndex(rules);

            foreach (ProcessRefresher.Entry entry in entries)
            {
                ScheduleRule? rule = index.TryGetValue(entry.Name.Trim(), out ScheduleRule? hit) ? hit : null;

                items.Add(new ProcessEntryPayload
                {
                    Pid = entry.Pid,
                    Name = entry.Name,
                    Path = entry.Path,
                    Cpu = entry.Cpu,
                    Priority = entry.PriorityClass,
                    MatchedRuleName = rule?.Name
                });
            }

            return items;
        }

        /// <summary>query-cpu-topology：掩码网格格子数来源（逻辑核数 + 核关系）。</summary>
        internal PipeResponse RunQueryCpuTopology()
        {
            int logical = _cpuSets.LogicalProcessorCount;
            if (logical <= 0)
                logical = Environment.ProcessorCount;
            if (logical <= 0)
                return Fail("无法读取本机逻辑处理器数量");

            // 真实核关系优先：混合架构的 P / E 边界只能从这里拿到。
            CpuTopologyProbe.TryReadCores(out CpuTopologyProbe.CoreRelation[] relations);
            bool hasRelations = relations.Length > 0;

            int cores;
            int threadsPerCore;

            if (hasRelations)
            {
                cores = relations.Length;
                threadsPerCore = Math.Max(1, relations[0].Mask.PopCount);
            }
            else if (!CpuTopologyProbe.TryRead(out cores, out threadsPerCore) || cores <= 0)
            {
                cores = logical;
                threadsPerCore = 1;
            }

            if (cores > logical)
                cores = logical;

            CpuVendor vendor = CpuVendorProbe.Detect();

            // CCD 宽度只有 AMD 的 SMU 能直给；其他厂商拿处理器组数冒充会得到一个假 CCD。
            int coresPerCcd = _coreGroupHint.TryGetCoresPerGroup(out int hintCores) ? hintCores : 0;

            if (coresPerCcd <= 0)
            {
                int groupCount = _cpuSets.CoreGroups.Count;
                coresPerCcd = groupCount > 0 ? Math.Max(1, cores / groupCount) : 0;
            }

            if (coresPerCcd <= 0 || coresPerCcd > cores)
                coresPerCcd = cores;

            CpuTopologyPayload payload = new()
            {
                Cores = cores,
                CoresPerCcd = coresPerCcd,
                ThreadsPerCore = threadsPerCore > 0 ? threadsPerCore : 1,
                Vendor = CpuVendorNames.ToName(vendor),
                CoreMasks = hasRelations ? Array.ConvertAll(relations, r => r.Mask) : Array.Empty<CoreMask>(),
                CoreClasses = hasRelations ? Array.ConvertAll(relations, r => (int)r.EfficiencyClass) : Array.Empty<int>()
            };

            string message = vendor == CpuVendor.Amd
                ? $"{cores} 核 / 每 CCD {coresPerCcd} 核 / 每核 {payload.ThreadsPerCore} 线程"
                : $"{cores} 核 / 每核 {payload.ThreadsPerCore} 线程";

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = message,
                Payload = JsonSerializer.Serialize(payload, IpcJsonContext.Default.CpuTopologyPayload)
            };
        }
    }
}
