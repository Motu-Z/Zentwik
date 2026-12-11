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
        /// <summary>query-masks：列出全部掩码与套数上限；读内存不重读盘。</summary>
        internal PipeResponse RunQueryMasks()
        {
            MaskListPayload payload = BuildMaskListPayload();

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,

                Success = true,
                Message = $"共 {payload.Masks.Count} 套自定义掩码",
                Payload = JsonSerializer.Serialize(payload, IpcJsonContext.Default.MaskListPayload)
            };
        }

        /// <summary>save-mask：新增或按 Id 覆盖一套掩码，成功后回整份列表。</summary>
        internal PipeResponse RunSaveMask(string? payload)
        {
            if (string.IsNullOrEmpty(payload))
            {
                return Fail("缺少 Payload（需要 {\"id\":\"...\",\"name\":\"...\",\"mask\":\"0xFF00\"}）");
            }

            SaveMaskPayload? request;
            try
            {
                request = JsonSerializer.Deserialize(payload, IpcJsonContext.Default.SaveMaskPayload);
            }
            catch (JsonException ex)
            {
                // 前缀由命令给出：这里能反序列化失败的只有字段类型与掩码串，
                // 直接抛「Payload」这种词，用户看不出该改哪。
                return Fail($"保存掩码失败：{ex.Message}");
            }

            if (request is null)
                return Fail("保存掩码失败：请求为空");

            if (request.Mask == 0)
                return Fail("至少要选一个逻辑处理器");

            string id = (request.Id ?? string.Empty).Trim();

            CustomMask mask = new()
            {
                Name = (request.Name ?? string.Empty).Trim(),
                Mask = request.Mask,
                Type = MaskTypeNames.Parse(request.Type)
            };

            if (id.Length > 0)
            {
                if (_masks.FindById(id) is null)
                    return Fail($"掩码不存在：{id}");

                mask.Id = id;
            }

            if (!_masks.Upsert(mask, out MaskStore.UpsertError error))
                return Fail(MaskStore.Describe(error));

            _log.Info($"掩码已保存：{mask.Name}（{mask.CoreCount} 个逻辑处理器，掩码 {mask.Mask}）");

            // 规则里存的是掩码 Id，改核不改 Id：不重发的话已绑进程还跑在旧核上。
            if (id.Length > 0)
                _watcher.ReapplyNow();

            return MaskListResponse($"已保存掩码：{mask.Name}");
        }

        /// <summary><c>delete-mask</c>：按 Id 删除，成功后回整份列表。</summary>
        internal PipeResponse RunDeleteMask(string? payload)
        {
            string id = (payload ?? string.Empty).Trim();

            if (id.Length == 0)
                return Fail("缺少掩码 Id");

            CustomMask? mask = _masks.FindById(id);
            if (mask is null)
                return Fail($"掩码不存在：{id}");

            _masks.Remove(id);

            // 规则与方案都留着失效引用，两条链都得当场断开：
            // 规则不破，删除后仍按快照继续绑；方案不破，应用时会把引用带回来。
            int rules = ClearMaskFromRules(id);
            int plans = ClearMaskFromPlans(id);

            string detail = rules > 0 && plans > 0
                ? $"，{rules} 条调度规则与 {plans} 个调度方案里的引用已恢复默认"
                : rules > 0
                    ? $"，{rules} 条调度规则已恢复默认"
                    : plans > 0
                        ? $"，{plans} 个调度方案里的引用已恢复默认"
                        : string.Empty;

            _log.Info($"掩码已删除：{mask.Name}{detail}");

            return MaskListResponse($"已删除掩码：{mask.Name}");
        }

        /// <summary>query-mask-usage：当前规则集与已保存方案各有多少处引用这个掩码。</summary>
        internal PipeResponse RunQueryMaskUsage(string? payload)
        {
            if (string.IsNullOrEmpty(payload))
                return Fail("缺少 Payload（需要 {\"maskId\":\"…\"}）");

            MaskUsagePayload? request;

            try
            {
                request = JsonSerializer.Deserialize(payload, IpcJsonContext.Default.MaskUsagePayload);
            }
            catch (JsonException ex)
            {
                return Fail($"查询掩码占用失败：{ex.Message}");
            }

            string id = (request?.MaskId ?? string.Empty).Trim();

            if (id.Length == 0)
                return Fail("缺少掩码 Id");

            MaskUsagePayload usage = new()
            {
                MaskId = id,
                Rules = _scheduling.Profile.Rules.Count(
                    r => r.Target == SchedulingTarget.TargetMask
                         && string.Equals(r.MaskId, id, StringComparison.Ordinal)),
                Plans = _plans.Items(PlanKind.Scheduling).Count(
                    p => p.ScheduleRules.Any(
                        r => r.Target == SchedulingTarget.TargetMask
                             && string.Equals(r.MaskId, id, StringComparison.Ordinal)))
            };

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = "ok",
                Payload = JsonSerializer.Serialize(usage, IpcJsonContext.Default.MaskUsagePayload)
            };
        }

        /// <summary>把当前规则集里引用该掩码的规则改为默认，返回被改的条数。</summary>
        private int ClearMaskFromRules(string maskId)
        {
            int touched = 0;

            foreach (ScheduleRule rule in _scheduling.Profile.Rules)
            {
                if (rule.Target != SchedulingTarget.TargetMask
                    || !string.Equals(rule.MaskId, maskId, StringComparison.Ordinal))
                {
                    continue;
                }

                // 只改目标，规则本身与优先级保留：用户删的是掩码，不是这条调度。
                rule.Target = SchedulingTarget.None;
                rule.MaskId = string.Empty;
                rule.TargetMask = 0;
                rule.MaskName = string.Empty;
                touched++;
            }

            if (touched > 0)
                _scheduling.Save(_scheduling.Profile.Rules);

            return touched;
        }

        /// <summary>把调度方案里引用该掩码的规则改成默认，返回被改的方案数。</summary>
        private int ClearMaskFromPlans(string maskId)
        {
            int touched = 0;

            foreach (PlanEntry plan in _plans.Items(PlanKind.Scheduling))
            {
                bool changed = false;

                foreach (ScheduleRule rule in plan.ScheduleRules)
                {
                    if (rule.Target != SchedulingTarget.TargetMask
                        || !string.Equals(rule.MaskId, maskId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    rule.Target = SchedulingTarget.None;
                    rule.MaskId = string.Empty;
                    rule.TargetMask = 0;
                    rule.MaskName = string.Empty;
                    changed = true;
                }

                if (!changed)
                    continue;

                _plans.Save(plan);
                touched++;
            }

            return touched;
        }

        private PipeResponse MaskListResponse(string message) => new()
        {
            Version = WorkerPipeContract.ProtocolVersion,
            Success = true,
            Message = message,
            Payload = JsonSerializer.Serialize(BuildMaskListPayload(), IpcJsonContext.Default.MaskListPayload)
        };

        private MaskListPayload BuildMaskListPayload()
        {
            MaskListPayload payload = new()
            {
                Limit = MaskStore.MaxCount,
                AffinityMaskSupported = _cpuSets.IsAffinityMaskSupported
            };

            foreach (CustomMask mask in _masks.Masks)
            {
                payload.Masks.Add(new MaskEntryPayload
                {
                    Id = mask.Id,
                    Name = mask.Name,
                    Mask = mask.Mask,
                    CoreCount = mask.CoreCount,
                    Type = MaskTypeNames.ToName(mask.Type)
                });
            }

            return payload;
        }

        /// <summary>
        /// 规则指向的掩码，按 Id 输出。
        ///
        /// 2.3.x 及以前的规则只有掩码位、没有 MaskId：直接按位反查掩码表补上，
        /// 让「规则」与「方案快照」投影出同一个值 —— 否则界面按 Id 算指纹、
        /// 方案按掩码位算指纹，两边永不相等，「调度未保存」会一直亮着且保存不掉。
        /// 掩码已被删除时退回掩码位，两侧一致。
        /// </summary>
        private string MaskTargetValueOf(ScheduleRule rule)
        {
            if (!string.IsNullOrEmpty(rule.MaskId))
            {
                return rule.MaskId;
            }

            CustomMask? fallback = null;

            foreach (CustomMask candidate in _masks.Masks)
            {
                if (candidate.Mask != rule.TargetMask)
                {
                    continue;
                }

                if (candidate.Type == MaskType.CpuSets)
                {
                    return candidate.Id;
                }

                fallback ??= candidate;
            }

            return fallback?.Id ?? rule.TargetMask.ToString();
        }
    }
}
