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
        /// <summary>按 Id 应用调校方案；plans.json 的主副本在 Worker，只能走 IPC。</summary>
        private async Task<PipeResponse> RunApplyTuningByIdAsync(string id, CancellationToken token)
        {
            bool found = await Task.Run(
                () => _plans.Apply(PlanKind.Tuning, id, ignoreStartupGate: true).Success,
                token).ConfigureAwait(false);

            if (!found)
            {
                return new PipeResponse
                {
                    Version = WorkerPipeContract.ProtocolVersion,
                    Success = false,
                    Message = $"配置不存在：{id}",
                    Payload = ApplyStatusFailed
                };
            }

            TuningApplyOutcome? outcome = _tuningApply.LastOutcome;
            if (outcome is null)
            {
                return new PipeResponse
                {
                    Version = WorkerPipeContract.ProtocolVersion,
                    Success = false,
                    Message = "方案已切换，但未取得调校执行结果",
                    Payload = ApplyStatusFailed
                };
            }

            return BuildApplyTuningResponse(outcome);
        }

        /// <summary>query-plans：某一类方案的列表与生效项。</summary>
        internal PipeResponse RunQueryPlans(string? payload)
        {
            if (string.IsNullOrEmpty(payload))
                return Fail("缺少 Payload（需要 {\"kind\":\"tuning|scheduling|power\"}）");

            PlanQueryPayload? request;
            try
            {
                request = JsonSerializer.Deserialize(payload, IpcJsonContext.Default.PlanQueryPayload);
            }
            catch (JsonException ex)
            {
                return Fail($"查询方案失败：{ex.Message}");
            }

            if (request is null || !PlanKinds.TryParse(request.Kind, out PlanKind kind))
                return Fail("kind 必须是 tuning / scheduling / power");

            IReadOnlyList<PlanEntry> source = _plans.Items(kind);
            List<PlanEntryPayload> items = new(source.Count);

            foreach (PlanEntry entry in source)
                items.Add(ToPayload(entry));

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = $"共 {items.Count} 份方案",
                Payload = JsonSerializer.Serialize(
                    new PlanListPayload
                    {
                        ActiveId = _plans.ActiveId(kind),
                        Plans = items
                    },
                    IpcJsonContext.Default.PlanListPayload)
            };
        }

        /// <summary>query-active-plans：三类方案各自当前生效的 Id。</summary>
        internal PipeResponse RunQueryActivePlans()
        {
            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = "ok",
                Payload = JsonSerializer.Serialize(
                    new ActivePlansPayload
                    {
                        Tuning = _plans.ActiveId(PlanKind.Tuning),
                        Scheduling = _plans.ActiveId(PlanKind.Scheduling),
                        Power = _plans.ActiveId(PlanKind.Power)
                    },
                    IpcJsonContext.Default.ActivePlansPayload)
            };
        }

        private PlanEntryPayload ToPayload(PlanEntry entry) => new()
        {
            Id = entry.Id,
            Name = entry.Name,
            Kind = PlanKinds.ToWire(entry.Kind),
            IsActive = entry.IsActive,
            CoreMargins = entry.CurveOptimizer ?? Array.Empty<int>(),
            FMaxMHz = entry.FMaxMHz,
            PowerLimit = entry.PowerLimit,
            Intel = entry.Intel,
            Vendor = entry.Vendor,
            RuleCount = entry.ScheduleRules?.Count ?? 0,
            RuleDigest = ScheduleRuleDigest.Of(
                entry.ScheduleRules is null
                    ? null
                    : BuildScheduleRulePayloads(entry.ScheduleRules)),
            PowerSchemeGuid = entry.PowerSchemeGuid,
            PowerSchemeName = entry.PowerSchemeName,
            PowerPolicy = entry.PowerPolicy
        };

        /// <summary>save-plan：新建或按 Id 覆盖一份方案；调度方案存保存那一刻的规则集。</summary>
        internal async Task<PipeResponse> RunSavePlanAsync(string? payload, CancellationToken token)
        {
            if (string.IsNullOrEmpty(payload))
                return Fail("缺少 Payload（需要 {\"kind\":...,\"name\":...}）");

            SavePlanPayload? request;
            try
            {
                request = JsonSerializer.Deserialize(payload, IpcJsonContext.Default.SavePlanPayload);
            }
            catch (JsonException ex)
            {
                return Fail($"保存方案失败：{ex.Message}");
            }

            if (request is null || !PlanKinds.TryParse(request.Kind, out PlanKind kind))
                return Fail("kind 必须是 tuning / scheduling / power");

            string name = (request.Name ?? string.Empty).Trim();
            if (name.Length == 0)
                return Fail("名称不能为空");

            string? id = string.IsNullOrWhiteSpace(request.Id) ? null : request.Id.Trim();
            string? guid = request.PowerSchemeGuid;

            (bool ok, string message, string? savedId) = await Task.Run(
                () =>
                {
                    PlanEntry? target = null;

                    if (id is not null)
                    {
                        target = _plans.Find(kind, id);
                        if (target is null)
                            return (false, $"方案不存在：{id}", (string?)null);
                    }

                    if (_plans.NameExists(kind, name, target?.Id))
                        return (false, $"已存在同名方案：{name}", (string?)null);

                    PlanEntry entry = target ?? _plans.CaptureCurrent(kind, name);
                    entry.Name = name;

                    switch (kind)
                    {
                        case PlanKind.Tuning:
                        {
                            bool wantsIntel = request.Intel is { IsEmpty: false };

                            if (request.CoreMargins is not null)
                                entry.CurveOptimizer = request.CoreMargins;
                            if (request.FMaxMHz.HasValue)
                                entry.FMaxMHz = request.FMaxMHz.Value;
                            if (request.PowerLimit is not null)
                                entry.PowerLimit = request.PowerLimit.IsEmpty ? null : request.PowerLimit;
                            if (request.Intel is not null)
                                entry.Intel = wantsIntel ? request.Intel : null;

                            // AMD 与 Intel 内容互斥：存了 Intel 块就清掉 AMD 那三项，反之亦然。
                            if (wantsIntel)
                            {
                                entry.CurveOptimizer = Array.Empty<int>();
                                entry.FMaxMHz = 0;
                                entry.PowerLimit = null;
                                entry.Vendor = CpuVendorNames.Intel;
                            }
                            else if (entry.Intel is null)
                            {
                                entry.Vendor = CpuVendorNames.Amd;
                            }

                            break;
                        }

                        case PlanKind.Scheduling:
                        {
                            PlanEntry captured = _plans.CaptureCurrent(kind, name);
                            entry.ScheduleRules = captured.ScheduleRules;
                            break;
                        }

                        default:
                        {
                            // 系统计划可选：给了就校验存在，不给沿用原值。
                            if (!string.IsNullOrWhiteSpace(guid))
                            {
                                if (!Guid.TryParse(guid, out Guid scheme))
                                    return (false, "电源方案 GUID 无效", (string?)null);

                                bool exists = false;
                                string systemName = string.Empty;

                                try
                                {
                                    foreach ((Guid itemGuid, string? itemName) in _power.ListSchemes())
                                    {
                                        if (itemGuid != scheme)
                                            continue;

                                        exists = true;
                                        systemName = itemName ?? string.Empty;
                                        break;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    return (false, $"读取电源方案失败：{ex.Message}", (string?)null);
                                }

                                if (!exists)
                                    return (false, "这个电源方案不存在（可能已被系统删除）", (string?)null);

                                entry.PowerSchemeGuid = scheme.ToString("D");
                                entry.PowerSchemeName = systemName;
                            }

                            // 五项参数由界面送上；不传表示只改名 / 只改 GUID。
                            if (request.PowerPolicy is not null)
                                entry.PowerPolicy = request.PowerPolicy;

                            break;
                        }
                    }

                    _plans.Save(entry);
                    return (true, $"已保存「{name}」", entry.Id);
                },
                token).ConfigureAwait(false);

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = ok,
                Message = message,
                Payload = savedId
            };
        }

        /// <summary><c>delete-plan</c>：删除一份方案。生效中方案被删只清标记，不回滚硬件。</summary>
        internal async Task<PipeResponse> RunDeletePlanAsync(string? payload, CancellationToken token)
        {
            if (string.IsNullOrEmpty(payload))
                return Fail("缺少 Payload（需要 {\"kind\":...,\"id\":\"...\"}）");

            PlanRefPayload? request;
            try
            {
                request = JsonSerializer.Deserialize(payload, IpcJsonContext.Default.PlanRefPayload);
            }
            catch (JsonException ex)
            {
                return Fail($"删除方案失败：{ex.Message}");
            }

            if (request is null
                || !PlanKinds.TryParse(request.Kind, out PlanKind kind)
                || string.IsNullOrWhiteSpace(request.Id))
            {
                return Fail("kind 与 id 都必须给全");
            }

            string id = request.Id.Trim();
            bool deleted = await Task.Run(() => _plans.Delete(kind, id), token).ConfigureAwait(false);

            // 方案没了，引用它的场景规则要一并置为「保持原样」，否则命中即失败。
            int detached = deleted ? _scenarios.DetachPlan(kind, id) : 0;

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = deleted,
                Message = deleted
                    ? (detached > 0
                        ? $"已删除方案，{detached} 条场景规则解除引用"
                        : "已删除方案")
                    : $"方案不存在：{id}",
                Payload = null
            };
        }

        /// <summary><c>rename-plan</c>：改名。改名不改 Id —— 场景规则引用的是 Id。</summary>
        internal Task<PipeResponse> RunRenamePlanAsync(string? payload)
        {
            if (string.IsNullOrEmpty(payload))
                return Task.FromResult(Fail("缺少 Payload（需要 {\"kind\":...,\"id\":\"...\",\"newName\":\"...\"}）"));

            RenamePlanPayload? request;
            try
            {
                request = JsonSerializer.Deserialize(payload, IpcJsonContext.Default.RenamePlanPayload);
            }
            catch (JsonException ex)
            {
                return Task.FromResult(Fail($"重命名方案失败：{ex.Message}"));
            }

            if (request is null
                || !PlanKinds.TryParse(request.Kind, out PlanKind kind)
                || string.IsNullOrWhiteSpace(request.Id))
            {
                return Task.FromResult(Fail("kind 与 id 都必须给全"));
            }

            string newName = (request.NewName ?? string.Empty).Trim();
            if (newName.Length == 0)
                return Task.FromResult(Fail("名称不能为空"));

            bool ok = _plans.Rename(kind, request.Id.Trim(), newName, out string message);

            return Task.FromResult(new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = ok,
                Message = message,
                Payload = null
            });
        }

        /// <summary>apply-plan：只写方案所属的那一块（调校 / 调度 / 电源）。</summary>
        internal async Task<PipeResponse> RunApplyPlanAsync(string? payload, CancellationToken token)
        {
            if (string.IsNullOrEmpty(payload))
                return Fail("缺少 Payload（需要 {\"kind\":...,\"id\":\"...\"}）");

            PlanRefPayload? request;
            try
            {
                request = JsonSerializer.Deserialize(payload, IpcJsonContext.Default.PlanRefPayload);
            }
            catch (JsonException ex)
            {
                return Fail($"应用方案失败：{ex.Message}");
            }

            if (request is null
                || !PlanKinds.TryParse(request.Kind, out PlanKind kind)
                || string.IsNullOrWhiteSpace(request.Id))
            {
                return Fail("kind 与 id 都必须给全");
            }

            string id = request.Id.Trim();

            (bool success, string message, string status) = await Task.Run(
                () =>
                {
                    PlanEntry? entry = _plans.Find(kind, id);

                    string machineVendor = CpuVendorNames.ToName(CpuVendorProbe.Detect());
                    string planVendor = entry?.Vendor ?? string.Empty;

                    if (kind == PlanKind.Tuning
                        && planVendor.Length > 0
                        && !string.Equals(planVendor, machineVendor, StringComparison.Ordinal))
                    {
                        return (false, $"这份方案是为 {(planVendor == CpuVendorNames.Intel ? "Intel" : "AMD")} 处理器保存的，本机不适用", "failed");
                    }

                    PlanApplyResult result = _plans.Apply(kind, id, ignoreStartupGate: true);
                    if (!result.Success)
                        return (false, result.Message, result.Status);

                    if (kind != PlanKind.Power)
                        return (true, result.Message, result.Status);

                    // 方案没绑电源计划时上面不会切系统计划，这份值就按「当前活动方案」写 ——
                    // 也就是用户此刻正在用的那一份，所以必须先 Apply 再写。
                    ApplyPowerPolicyPayload? patch = _plans.Find(PlanKind.Power, id)?.PowerPolicy;
                    if (patch is null || patch.IsEmpty)
                        return (true, result.Message, result.Status);

                    PipeResponse write = RunApplyPowerPolicy(
                        _power,
                        JsonSerializer.Serialize(patch, IpcJsonContext.Default.ApplyPowerPolicyPayload),
                        _watcher);

                    return write.Success
                        ? (true, result.Message, result.Status)
                        : (false, $"{result.Message}；{write.Message}", "failed");
                },
                token).ConfigureAwait(false);

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = success,
                Message = message,
                Payload = status
            };
        }
    }
}
