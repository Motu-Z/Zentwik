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
        /// <summary>解绑；空 Payload = 解绑全部，给进程 Id = 只解绑那一个。</summary>
        internal async Task<PipeResponse> RunClearAllSchedulesAsync(
            string? payload,
            CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(payload))
            {
                int unbound = await Task.Run(() => _watcher.ClearAllSchedules(), token).ConfigureAwait(false);

                return new PipeResponse
                {
                    Version = WorkerPipeContract.ProtocolVersion,
                    Success = true,
                    Message = $"已解绑 {unbound} 个进程",
                    Payload = null
                };
            }

            if (!int.TryParse(payload.Trim(), out int pid) || pid <= 0)
            {
                return new PipeResponse
                {
                    Version = WorkerPipeContract.ProtocolVersion,
                    Success = false,
                    Message = $"Payload 必须是进程 Id 或留空，收到：{payload}",
                    Payload = null
                };
            }

            bool ok = await Task.Run(() => _watcher.ClearSchedule(pid)).ConfigureAwait(false);

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = ok,
                Message = ok
                    ? $"已解绑 PID {pid}"
                    : $"PID {pid} 解绑失败（进程可能已退出，或权限不足）",
                Payload = null
            };
        }

        /// <summary>新增或覆盖调度规则后立刻重扫；带 id 就地更新，否则按进程名匹配。</summary>
        internal async Task<PipeResponse> RunSaveScheduleRuleAsync(string? payload, CancellationToken token)
        {
            if (string.IsNullOrEmpty(payload))
            {
                return Fail(
                    "缺少 Payload（需要 {\"processName\":\"...\",\"targetType\":\"ccd|mask\"," +
                    "\"targetValue\":\"...\",\"priority\":\"...\"}）");
            }

            SaveScheduleRulePayload? request;
            try
            {
                request = JsonSerializer.Deserialize(payload, IpcJsonContext.Default.SaveScheduleRulePayload);
            }
            catch (JsonException ex)
            {
                return Fail($"保存计划规则失败：{ex.Message}");
            }

            if (request is null || string.IsNullOrWhiteSpace(request.ProcessName))
                return Fail("processName 不能为空");

            string processName = request.ProcessName.Trim();
            string requestId = (request.Id ?? string.Empty).Trim();

            // Enabled 留空 = 不动这条规则，新建按启用处理。
            bool enabled = request.Enabled ?? true;

            ScheduleRule rule = new() { Name = processName, Enabled = enabled };

            string targetType = (request.TargetType ?? string.Empty).Trim();
            string targetValue = (request.TargetValue ?? string.Empty).Trim();

            if (string.Equals(targetType, "ccd", StringComparison.OrdinalIgnoreCase))
            {
                // 旧协议：ccd + 核心组序号。换算成掩码后按掩码规则存，不再有 CCD 枚举。
                // 早期界面发的是 "CCD0"，这里一并兼容。
                string ccdText = targetValue.StartsWith("CCD", StringComparison.OrdinalIgnoreCase)
                    ? targetValue[3..]
                    : targetValue;

                if (!int.TryParse(ccdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int groupIndex))
                    return Fail($"ccd 的 targetValue 必须是核心组序号，收到：{targetValue}");

                if (!TryResolveGroupMask(groupIndex, out ulong groupMask, out CustomMask? preset))
                    return Fail(
                        $"核心组 {groupIndex} 不存在或读不到拓扑（本机 {_cpuSets.CoreGroups.Count} 组）");

                rule.Target = SchedulingTarget.TargetMask;
                rule.TargetMask = groupMask;
                rule.MaskId = preset?.Id ?? string.Empty;
                rule.MaskName = preset?.Name ?? MaskFormatter.ToRangeText(groupMask);
                rule.BindType = preset?.Type ?? MaskType.CpuSets;
            }
            else if (string.Equals(targetType, "mask", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(targetValue))
                    return Fail("targetType=mask 时 targetValue 必须是掩码 Id");

                // 掩码值一起快照进规则：掩码日后被删，规则仍能按快照下发。
                CustomMask? mask = _masks.FindById(targetValue);

                // 2.4.0 之前规则里存的是掩码位而不是 Id，这里按位反查，优先 CPU 集（那时只有这一种）。
                if (mask is null
                    && ulong.TryParse(targetValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong legacyBits)
                    && legacyBits != 0)
                {
                    foreach (CustomMask candidate in _masks.Masks)
                    {
                        if (candidate.Mask != legacyBits)
                        {
                            continue;
                        }

                        if (candidate.Type == MaskType.CpuSets)
                        {
                            mask = candidate;
                            break;
                        }

                        mask ??= candidate;
                    }
                }

                if (mask is null)
                    return Fail($"掩码不存在：{targetValue}");

                rule.Target = SchedulingTarget.TargetMask;
                rule.MaskId = mask.Id;
                rule.TargetMask = mask.Mask;
                rule.MaskName = mask.Name;
                rule.BindType = mask.Type;
            }
            else if (string.Equals(targetType, "none", StringComparison.OrdinalIgnoreCase))
            {
                // 恢复默认：规则保留，不再绑定任何核。
                rule.Target = SchedulingTarget.None;
                rule.TargetMask = 0;
                rule.MaskId = string.Empty;
                rule.MaskName = string.Empty;
            }
            else
            {
                return Fail($"targetType 必须是 ccd、mask 或 none，收到：{request.TargetType}");
            }

            if (!TryNormalizePriority(request.Priority, out string priority))
            {
                return Fail(
                    $"未知的优先级档位：{request.Priority}" +
                    $"（可选 {string.Join(" / ", ProcessPriority.Options)}，留空表示不改优先级）");
            }

            rule.Priority = priority;

            await Task.Run(
                () =>
                {
                    // Profile.Rules 是内部列表的引用，先复制再改。
                    List<ScheduleRule> rules = _scheduling.Profile.Rules.ToList();

                    int index = -1;

                    if (requestId.Length > 0)
                    {
                        index = rules.FindIndex(r =>
                            string.Equals(r.Id, requestId, StringComparison.OrdinalIgnoreCase));
                    }

                    // Id 没命中就退回按进程名匹配，保证同名规则只有一条。
                    if (index < 0)
                    {
                        index = rules.FindIndex(r =>
                            string.Equals((r.Name ?? string.Empty).Trim(), processName, StringComparison.OrdinalIgnoreCase));
                    }

                    if (index >= 0)
                    {
                        // 覆盖时保留原 Id：换 Id 会让界面手里的 Id 立刻失效。
                        rule.Id = rules[index].Id;
                        rules[index] = rule;
                    }
                    else
                    {
                        rules.Add(rule);
                    }

                    _scheduling.Save(rules);
                    _watcher.ReapplyNow();
                },
                token).ConfigureAwait(false);

            _log.Info($"调度规则已保存：{processName} → {rule.Label}（优先级：{(priority.Length == 0 ? "保持原样" : priority)}，{(enabled ? "已启用" : "已禁用")}）");

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = $"已保存规则：{processName} → {rule.Label}",
                Payload = null
            };
        }

        /// <summary>删除调度规则并重扫；按 Id 删，找不到退回按名字。删规则不解绑已绑进程。</summary>
        internal async Task<PipeResponse> RunDeleteScheduleRuleAsync(string? payload, CancellationToken token)
        {
            string key = (payload ?? string.Empty).Trim();
            if (key.Length == 0)
                return Fail("Payload 必须是规则 Id（也可继续传进程名，如 msedge.exe）");

            string? removedName = await Task.Run(
                () =>
                {
                    List<ScheduleRule> rules = _scheduling.Profile.Rules.ToList();

                    int index = rules.FindIndex(r =>
                        string.Equals(r.Id, key, StringComparison.OrdinalIgnoreCase));

                    if (index < 0)
                    {
                        index = rules.FindIndex(r =>
                            string.Equals((r.Name ?? string.Empty).Trim(), key, StringComparison.OrdinalIgnoreCase));
                    }

                    if (index < 0)
                        return (string?)null;

                    string name = string.IsNullOrEmpty(rules[index].Name) ? key : rules[index].Name;
                    rules.RemoveAt(index);

                    _scheduling.Save(rules);
                    _watcher.ReapplyNow();
                    return name;
                },
                token).ConfigureAwait(false);

            if (removedName is null)
                return Fail($"规则不存在：{key}");

            _log.Info($"调度规则已删除：{removedName}");

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = $"已删除规则：{removedName}",
                Payload = null
            };
        }

        /// <summary>核心组序号换算成预置掩码项。旧协议（targetType=ccd）的落点。</summary>
        private bool TryResolveGroupMask(int groupIndex, out ulong mask, out CustomMask? preset)
        {
            mask = 0;
            preset = null;

            IReadOnlyList<CpuCoreGroup> groups = _cpuSets.CoreGroups;
            if (groupIndex < 0 || groupIndex >= groups.Count)
                return false;

            ulong resolved = groups[groupIndex].Mask;
            if (resolved == 0)
                return false;

            mask = resolved;

            // 同掩码的预置项优先，让规则能挂上稳定的 MaskId
            preset = _masks.Masks.FirstOrDefault(m => m.Mask == resolved);
            return true;
        }

        /// <summary>优先级归一化：空串合法，其余必须命中 Options 里的常量并回写标准大小写。</summary>
        private static bool TryNormalizePriority(string? raw, out string canonical)
        {
            canonical = string.Empty;

            if (string.IsNullOrWhiteSpace(raw))
                return true;

            string text = raw.Trim();

            foreach (string option in ProcessPriority.Options)
            {
                if (string.Equals(option, text, StringComparison.OrdinalIgnoreCase))
                {
                    canonical = option;
                    return true;
                }
            }

            return false;
        }

        /// <summary>全部调度规则的只读投影；不重读盘，本进程是唯一写入方。</summary>
        internal PipeResponse RunQuerySchedulingRules()
        {
            List<ScheduleRulePayload> items = BuildScheduleRulePayloads(_scheduling.Profile.Rules);

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = $"共 {items.Count} 条调度规则",
                Payload = JsonSerializer.Serialize(items, IpcJsonContext.Default.ListScheduleRulePayload)
            };
        }

        /// <summary>ScheduleRule → 协议投影。</summary>
        internal List<ScheduleRulePayload> BuildScheduleRulePayloads(IReadOnlyList<ScheduleRule> rules)
        {
            List<ScheduleRulePayload> items = new(rules.Count);

            foreach (ScheduleRule rule in rules)
            {
                // 旧版 CCD 规则给组序号，掩码规则给掩码 Id，none 给空串 —— 格式见 ScheduleRulePayload 注释。
                string targetType;
                string targetValue;

                if (rule.IsLegacyCcd)
                {
                    targetType = "ccd";
                    targetValue = rule.LegacyCcdIndex.ToString(CultureInfo.InvariantCulture);
                }
                else if (rule.Target == SchedulingTarget.TargetMask)
                {
                    targetType = "mask";
                    targetValue = MaskTargetValueOf(rule);
                }
                else
                {
                    targetType = "none";
                    targetValue = string.Empty;
                }

                items.Add(new ScheduleRulePayload
                {
                    // Id 只由 ScheduleRule 初始化器生成，投影时不现场补。
                    Id = rule.Id ?? string.Empty,
                    ProcessName = rule.Name ?? string.Empty,
                    TargetType = targetType,
                    TargetValue = targetValue,
                    Priority = rule.Priority ?? string.Empty,
                    Enabled = rule.Enabled,
                    Path = rule.Path ?? string.Empty
                });
            }

            return items;
        }
    }
}
