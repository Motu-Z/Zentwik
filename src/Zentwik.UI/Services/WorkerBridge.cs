using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Zentwik.Contracts.Dto;
using Zentwik.Contracts.Protocol;
using Zentwik.Core.Capabilities;
using Zentwik.Core.Helpers;
using Zentwik.Core.Ipc;
using Zentwik.Core.Serialization;
using Zentwik.Core.Services;
using Zentwik.Domain.Ownership;
using Zentwik.Domain.Plans;
using PlanKind = Zentwik.Core.Services.PlanKind;
using Zentwik.Domain.Scenes;
using Zentwik.Localization;
using Zentwik.UI.ViewModels;

namespace Zentwik.UI.Services;

/// <summary>一条命令的结局</summary>
public readonly record struct IpcOutcome<T>(bool TransportFailed, bool Success, string Message, T? Value)
    where T : class
{
    public static IpcOutcome<T> Unreachable(string message) => new(true, false, message, null);
    public static IpcOutcome<T> Rejected(string message) => new(false, false, message, null);
}

/// <summary>
/// UI 与 Zentwik.Agent（LocalSystem 服务）之间的唯一通道。
/// 保留旧版 SendAsync(command, payload) 契约的同时，把全部调用翻译到新版 AgentConnection。
/// </summary>
public sealed class WorkerBridge
{
    public static WorkerBridge Instance { get; } = new();

    public LocalizationCatalog Catalog { get; } = LocalizationCatalog.CreateDefault();

    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private AgentConnection? _connection;
    private int _connected;

    private WorkerBridge()
    {
    }

    public static bool ForcedOffline { get; set; }
    public static bool AllowAutoStart { get; set; } = true;
    public bool IsConnected => !ForcedOffline && Volatile.Read(ref _connected) == 1;

    public async Task<AgentConnection?> GetConnectionAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (ForcedOffline)
        {
            return null;
        }

        if (_connection is { IsConnected: true } existing)
        {
            return existing;
        }

        await _connectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_connection is { IsConnected: true } recheck)
            {
                return recheck;
            }

            if (_connection is not null)
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
                _connection = null;
            }

            var conn = await AgentConnection
                .ConnectAsync(ProtocolInfo.PipeName, timeout ?? TimeSpan.FromSeconds(2), ct)
                .ConfigureAwait(false);
            conn.Closed += _ =>
            {
                Volatile.Write(ref _connected, 0);
                MarkOffline();
            };

            _connection = conn;
            Volatile.Write(ref _connected, 1);
            return conn;
        }
        catch
        {
            Volatile.Write(ref _connected, 0);
            MarkOffline();
            return null;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    public async Task<bool> ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (ForcedOffline)
        {
            return false;
        }

        var conn = await GetConnectionAsync(timeout, cancellationToken).ConfigureAwait(false);
        if (conn is null)
        {
            return false;
        }

        try
        {
            var status = await conn.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            WorkerStatus.Instance.IsConnected = true;
            WorkerStatus.Instance.IsElevated = status.Elevated;
            WorkerStatus.Instance.FailureDetail = null;
            return true;
        }
        catch
        {
            Volatile.Write(ref _connected, 0);
            MarkOffline();
            return false;
        }
    }

    public async Task<PipeResponse?> SendAsync(
        string command,
        string? payload = null,
        int timeoutMs = 3000,
        CancellationToken cancellationToken = default,
        bool allowAutoStart = true)
    {
        if (ForcedOffline)
        {
            return null;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(Math.Max(timeoutMs, 1000));

        var conn = await GetConnectionAsync(TimeSpan.FromMilliseconds(Math.Min(timeoutMs, 2000)), cts.Token).ConfigureAwait(false);
        if (conn is null)
        {
            return null;
        }

        try
        {
            return await DispatchAsync(conn, command, payload, cts.Token).ConfigureAwait(false);
        }
        catch (AgentRequestException ex)
        {
            return new PipeResponse(false, ex.Detail ?? ex.Message, null);
        }
        catch (Exception ex) when (ex is Zentwik.Contracts.Protocol.IpcTransportException or TimeoutException or OperationCanceledException or IOException)
        {
            Volatile.Write(ref _connected, 0);
            MarkOffline();
            return null;
        }
    }

    private static void MarkOffline()
    {
        WorkerStatus status = WorkerStatus.Instance;
        status.IsConnected = false;
        status.IsElevated = false;
        status.FailureDetail = null;
    }

    private static T? Deserialize<T>(string? json) where T : class =>
        string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<T>(json, IpcJsonContext.Options);

    private static string Serialize<T>(T value) =>
        JsonSerializer.Serialize(value, IpcJsonContext.Options);

    private static PipeResponse Ok<T>(T value, string message = "ok") =>
        new(true, message, Serialize(value));

    private static PipeResponse OkEmpty(string message = "ok") =>
        new(true, message, null);

    private async Task<PipeResponse> DispatchAsync(AgentConnection conn, string command, string? payload, CancellationToken ct)
    {
        switch (command)
        {
            case WorkerPipeContract.CommandPing:
            {
                var status = await conn.GetStatusAsync(ct).ConfigureAwait(false);
                WorkerStatus.Instance.IsConnected = true;
                WorkerStatus.Instance.IsElevated = status.Elevated;
                WorkerStatus.Instance.FailureDetail = null;
                return OkEmpty($"pong v{status.Version}");
            }

            case WorkerPipeContract.CommandShutdown:
                return OkEmpty("ok");

            case WorkerPipeContract.CommandQuerySmuStatus:
            {
                var status = await conn.GetStatusAsync(ct).ConfigureAwait(false);
                var amd = await conn.ReadTuningAsync(ct).ConfigureAwait(false);
                var intel = await conn.ReadIntelTuningAsync(ct).ConfigureAwait(false);
                var available = string.Equals(amd.Availability, "available", StringComparison.OrdinalIgnoreCase);
                return Ok(new SmuStatusPayload
                {
                    Available = available,
                    Error = available ? null : amd.Detail,
                    Vendor = amd.Vendor ?? (string.Equals(intel.Availability, "available", StringComparison.OrdinalIgnoreCase) ? "Intel" : "AMD"),
                    IntelTuning = string.Equals(intel.Availability, "available", StringComparison.OrdinalIgnoreCase),
                    Elevated = status.Elevated,
                });
            }

            case WorkerPipeContract.CommandQuerySmuSnapshot:
            {
                var amd = await conn.ReadTuningAsync(ct).ConfigureAwait(false);
                var fmaxRange = await SafeProbeFMaxAsync(conn, ct).ConfigureAwait(false);
                return Ok(new TuningSnapshotPayload
                {
                    CoreMargins = [.. amd.Cores.OrderBy(static c => c.Core).Select(static c => c.Offset)],
                    FMaxMHz = (uint)(amd.FMaxMhz ?? fmaxRange?.CurrentMhz ?? 0),
                    FMaxMinMHz = (uint)(fmaxRange?.FloorMhz ?? 1000),
                    FMaxMaxMHz = (uint)(fmaxRange?.CeilingMhz ?? 7000),
                    Error = string.Equals(amd.Availability, "available", StringComparison.OrdinalIgnoreCase) ? null : amd.Detail,
                });
            }

            case WorkerPipeContract.CommandQueryCpuTopology:
            {
                var status = await conn.GetStatusAsync(ct).ConfigureAwait(false);
                var amd = await conn.ReadTuningAsync(ct).ConfigureAwait(false);
                var ccdGroups = amd.Cores.Where(static c => c.Ccd.HasValue).GroupBy(static c => c.Ccd!.Value).ToList();
                var perCcd = ccdGroups.Count > 0 ? ccdGroups[0].Count() : Math.Min(8, Math.Max(1, amd.Cores.Count));
                var masks = amd.Cores.OrderBy(static c => c.Core)
                    .Select(static c => CoreMask.FromSingleBit(c.Core))
                    .ToArray();
                return Ok(new CpuTopologyPayload
                {
                    Cores = amd.Cores.Count > 0 ? amd.Cores.Count : status.PhysicalCoreCount,
                    CoresPerCcd = perCcd,
                    ThreadsPerCore = status.PhysicalCoreCount > 0 ? Math.Max(1, status.ProcessorCount / status.PhysicalCoreCount) : 1,
                    Vendor = amd.Vendor ?? "AMD",
                    CoreMasks = masks,
                });
            }

            case WorkerPipeContract.CommandResetTuningSafe:
            {
                var amd = await conn.ReadTuningAsync(ct).ConfigureAwait(false);
                var dto = amd.Cores.Select(static c => new CoreOffsetDto(c.Core, 0, c.Ccd)).ToArray();
                if (dto.Length == 0)
                {
                    return new PipeResponse(false, "读不到核心列表，未写入。", null);
                }

                var result = await conn.WriteCoAsync(new CoWriteRequest(dto), ct).ConfigureAwait(false);
                return new PipeResponse(result.Success, result.Success ? "已全部写回 0" : (result.Error ?? "复位失败"), null);
            }

            case WorkerPipeContract.CommandQueryIntelTuning:
            {
                var intel = await conn.ReadIntelTuningAsync(ct).ConfigureAwait(false);
                return Ok(new IntelTuningPayload
                {
                    Available = string.Equals(intel.Availability, "available", StringComparison.OrdinalIgnoreCase),
                    Error = intel.Detail,
                    CoreMilliVolts = intel.VoltageOffsetMillivolts,
                    GpuMilliVolts = null,
                    CacheMilliVolts = null,
                    Ratios = [intel.TurboRatio1Core ?? 0, intel.TurboRatio8Cores ?? 0],
                });
            }

            case WorkerPipeContract.CommandApplyIntelTuning:
            {
                var req = Deserialize<ApplyIntelTuningPayload>(payload);
                if (req is null)
                {
                    return new PipeResponse(false, "Intel 载荷为空。", null);
                }

                var write = req.Restore
                    ? new IntelWriteRequest(0, 0, 0, null)
                    : new IntelWriteRequest(req.CoreMilliVolts, req.GpuMilliVolts, req.CacheMilliVolts, req.Ratios);
                var res = await conn.WriteIntelAsync(write, ct).ConfigureAwait(false);
                return new PipeResponse(res.Success, res.Success ? "Intel 参数已写入" : (res.Error ?? "Intel 写入失败"), null);
            }

            case WorkerPipeContract.CommandQueryCapabilities:
            {
                var caps = await conn.ListCapabilitiesAsync(ct).ConfigureAwait(false);
                var mods = await conn.ListModulesAsync(ct).ConfigureAwait(false);
                var snap = new CapabilitySnapshotPayload
                {
                    Vendor = caps.FirstOrDefault()?.Id,
                    Modules = [.. mods.Select(static m => new ModuleInfoPayload
                    {
                        Id = m.Id,
                        Name = m.Name,
                        States = [m.State],
                    })],
                    Capabilities = [.. caps.Select(static c => new CapabilityInfoPayload
                    {
                        Id = c.Id,
                        Provider = "Agent",
                        States = [c.State],
                        Usable = string.Equals(c.State, CapabilityStates.Running, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(c.State, CapabilityStates.Enabled, StringComparison.OrdinalIgnoreCase),
                        Reason = c.Detail,
                    })],
                };
                return Ok(snap);
            }

            case WorkerPipeContract.CommandQueryPlans:
            {
                var plans = await conn.ListPlansAsync(ct).ConfigureAwait(false);
                var ledger = await conn.ListLedgerAsync(ct).ConfigureAwait(false);
                var activeIds = ledger.Where(static e => StateLedger.IsHeld(e) && !string.IsNullOrEmpty(e.PlanId))
                    .Select(static e => e.PlanId!)
                    .ToHashSet(StringComparer.Ordinal);

                // 规则指纹要按掩码 Id 算，旧规则只存了掩码位 —— 这里一次性读掩码表供换算。
                var masks = LoadLocalMasks();

                var query = Deserialize<PlanQueryPayload>(payload);
                var list = new List<PlanEntryPayload>();
                foreach (var p in plans)
                {
                    var entry = ToLegacyPlanPayload(p, activeIds.Contains(p.Id), masks);
                    if (query is not null && !string.IsNullOrWhiteSpace(query.Kind) && entry.Kind != query.Kind)
                    {
                        continue;
                    }

                    list.Add(entry);
                }

                return Ok(new PlanListPayload { Plans = list });
            }

            case WorkerPipeContract.CommandQueryActivePlans:
            {
                var plans = await conn.ListPlansAsync(ct).ConfigureAwait(false);
                var ledger = await conn.ListLedgerAsync(ct).ConfigureAwait(false);
                var activeIds = ledger.Where(static e => StateLedger.IsHeld(e) && !string.IsNullOrEmpty(e.PlanId))
                    .Select(static e => e.PlanId!)
                    .ToHashSet(StringComparer.Ordinal);

                return Ok(new ActivePlansPayload
                {
                    Tuning = plans.FirstOrDefault(p => p.Kind == Domain.Plans.PlanKind.CpuTuning && activeIds.Contains(p.Id))?.Id,
                    Scheduling = plans.FirstOrDefault(p => p.Kind == Domain.Plans.PlanKind.Scheduling && activeIds.Contains(p.Id))?.Id,
                    Power = plans.FirstOrDefault(p => p.Kind == Domain.Plans.PlanKind.Power && activeIds.Contains(p.Id))?.Id,
                });
            }

            case WorkerPipeContract.CommandSavePlan:
            {
                var req = Deserialize<SavePlanPayload>(payload);
                if (req is null)
                {
                    return new PipeResponse(false, "方案载荷为空。", null);
                }

                var domainPlan = FromLegacyPlanPayload(req);
                if (domainPlan is SchedulingPlan schedPlan)
                {
                    // 与旧版一致：调度方案存的是「保存这一刻的规则集」，不是界面传来的空壳。
                    // 少了这一步，一次「保存至方案」就会把该方案已有的规则整份清掉。
                    domainPlan = schedPlan with { Rules = await LiveRulesAsync(conn, ct).ConfigureAwait(false) };
                }

                var saved = await conn.SavePlanAsync(domainPlan, ct).ConfigureAwait(false);
                return Ok(ToLegacyPlanPayload(saved, false, LoadLocalMasks()), "已保存方案");
            }

            case WorkerPipeContract.CommandDeletePlan:
            {
                var req = Deserialize<PlanRefPayload>(payload);
                if (req is null || string.IsNullOrWhiteSpace(req.Id))
                {
                    return new PipeResponse(false, "缺少方案 ID。", null);
                }

                var deleted = await conn.DeletePlanAsync(req.Id, ct).ConfigureAwait(false);
                return new PipeResponse(deleted, deleted ? "已删除" : "方案不存在", null);
            }

            case WorkerPipeContract.CommandRenamePlan:
            {
                var req = Deserialize<RenamePlanPayload>(payload);
                if (req is null || string.IsNullOrWhiteSpace(req.Id) || string.IsNullOrWhiteSpace(req.NewName))
                {
                    return new PipeResponse(false, "参数无效。", null);
                }

                var existing = await conn.GetPlanAsync(req.Id, ct).ConfigureAwait(false);
                var renamed = existing with { Name = req.NewName.Trim(), UpdatedAt = DateTimeOffset.Now };
                await conn.SavePlanAsync(renamed, ct).ConfigureAwait(false);
                return OkEmpty("已重命名");
            }

            case WorkerPipeContract.CommandApplyPlan:
            {
                var req = Deserialize<PlanRefPayload>(payload);
                if (req is null || string.IsNullOrWhiteSpace(req.Id))
                {
                    return new PipeResponse(false, "缺少方案 ID。", null);
                }

                var res = await conn.ApplyPlanAsync(req.Id, ct: ct).ConfigureAwait(false);
                var ok = string.Equals(res.State, "applied", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(res.State, "partial", StringComparison.OrdinalIgnoreCase);
                return Ok(res, ok ? $"已应用（{res.State}）" : $"应用未生效（{res.State}）");
            }

            case WorkerPipeContract.CommandQueryPowerSchemes:
            {
                var schemes = await conn.ListPowerSchemesAsync(ct).ConfigureAwait(false);
                return Ok(new PowerSchemeListPayload
                {
                    ActiveGuid = schemes.FirstOrDefault(static s => s.Active)?.Guid ?? Guid.Empty,
                    Schemes = [.. schemes.Where(static s => s.Visible).Select(static s => new PowerSchemeEntry
                    {
                        Guid = s.Guid,
                        Name = s.Name,
                    })],
                });
            }

            case WorkerPipeContract.CommandSetActivePowerScheme:
            {
                if (!Guid.TryParse(payload?.Trim().Trim('"'), out var guid))
                {
                    return new PipeResponse(false, "无效的电源方案 GUID。", null);
                }

                var activated = await conn.ActivatePowerSchemeAsync(guid, ct).ConfigureAwait(false);
                return OkEmpty($"已切换到 {activated.Name}");
            }

            case WorkerPipeContract.CommandCreatePowerScheme:
            {
                var req = Deserialize<CreatePowerSchemePayload>(payload);
                if (req is null || req.TemplateGuid == Guid.Empty)
                {
                    return new PipeResponse(false, "模板 GUID 无效。", null);
                }

                var created = await conn.CreatePowerSchemeAsync(req.TemplateGuid, req.Name, ct).ConfigureAwait(false);
                return Ok(new PowerSchemeEntry { Guid = created.Guid, Name = created.Name });
            }

            case WorkerPipeContract.CommandRenamePowerScheme:
            {
                var req = Deserialize<RenamePowerSchemePayload>(payload);
                if (req is null || req.Guid == Guid.Empty)
                {
                    return new PipeResponse(false, "方案 GUID 无效。", null);
                }

                await conn.RenamePowerSchemeAsync(req.Guid, req.Name, ct).ConfigureAwait(false);
                return OkEmpty("已重命名");
            }

            case WorkerPipeContract.CommandDeletePowerScheme:
            {
                if (!Guid.TryParse(payload?.Trim().Trim('"'), out var guid))
                {
                    return new PipeResponse(false, "方案 GUID 无效。", null);
                }

                var del = await conn.DeletePowerSchemeAsync(guid, ct: ct).ConfigureAwait(false);
                return new PipeResponse(del.Deleted, del.Deleted ? "已删除" : "删除失败", null);
            }

            case WorkerPipeContract.CommandQueryPowerPolicy:
                return Ok(new ApplyPowerPolicyPayload());

            case WorkerPipeContract.CommandApplyPowerPolicy:
                return new PipeResponse(false, "单次电源子策略写入待后端 power.policy.apply 接入，请使用电源方案或切换系统计划。", null);

            case WorkerPipeContract.CommandQueryProcesses:
            {
                var procs = await conn.ListProcessesAsync(ct: ct).ConfigureAwait(false);
                var entries = procs.Select(static p => new ProcessEntryPayload
                {
                    Pid = p.Pid,
                    Name = p.Name,
                    // 旧版列表有「路径」列，协议一直带着 path；这里漏搬会让整列空白。
                    Path = p.Path ?? string.Empty,
                    Cpu = p.CpuPercent ?? 0,
                    Priority = ParsePriorityInt(p.Priority),
                    MatchedRuleName = p.Rule,
                }).ToList();
                return Ok(entries);
            }

            case WorkerPipeContract.CommandQueryMasks:
            {
                var masks = LoadLocalMasks();
                return Ok(new MaskListPayload { Masks = masks, Limit = 32, AffinityMaskSupported = true });
            }

            case WorkerPipeContract.CommandSaveMask:
            {
                var req = Deserialize<SaveMaskPayload>(payload);
                if (req is null)
                {
                    return new PipeResponse(false, "掩码载荷为空。", null);
                }

                var masks = LoadLocalMasks();
                masks.RemoveAll(m => string.Equals(m.Id, req.Id, StringComparison.OrdinalIgnoreCase));
                masks.Add(new MaskEntryPayload
                {
                    Id = string.IsNullOrWhiteSpace(req.Id) ? Guid.NewGuid().ToString("N") : req.Id,
                    Name = req.Name,
                    Mask = req.Mask,
                    CoreCount = req.Mask.PopCount,
                    Type = req.Type,
                });
                SaveLocalMasks(masks);

                // 旧版 save-mask / delete-mask 返回的是整份列表：界面据此刷新下拉，
                // 自己猜新 Id 或只改一行都会与主副本漂移。
                return Ok(new MaskListPayload { Masks = masks, Limit = 32, AffinityMaskSupported = true });
            }

            case WorkerPipeContract.CommandDeleteMask:
            {
                var id = payload?.Trim().Trim('"') ?? string.Empty;
                if (id.Length == 0)
                {
                    return new PipeResponse(false, "缺少掩码 Id", null);
                }

                var masks = LoadLocalMasks();
                var removed = masks.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
                masks.RemoveAll(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
                SaveLocalMasks(masks);

                // 规则与方案都留着这个引用的话，删完仍按快照继续绑、应用时又会被带回来。
                // 旧版两条链都当场断开，这里照做：只清目标，规则本身与优先级保留。
                int rules = 0;
                int plans = 0;
                var allPlans = await conn.ListPlansAsync(ct).ConfigureAwait(false);
                foreach (var plan in allPlans.OfType<SchedulingPlan>())
                {
                    var touched = plan.Rules
                        .Select(rule => string.Equals(rule.MaskId, id, StringComparison.Ordinal)
                            ? rule with { CpuMask = null, MaskId = null }
                            : rule)
                        .ToList();

                    int changed = plan.Rules.Where(rule => string.Equals(rule.MaskId, id, StringComparison.Ordinal)).Count();
                    if (changed == 0)
                    {
                        continue;
                    }

                    rules += changed;
                    plans++;
                    await conn.SavePlanAsync(plan with { Rules = touched, UpdatedAt = DateTimeOffset.Now }, ct).ConfigureAwait(false);
                }

                string detail = rules > 0
                    ? $"，{rules} 条调度规则与 {plans} 个调度方案里的引用已恢复默认"
                    : string.Empty;

                return Ok(
                    new MaskListPayload { Masks = masks, Limit = 32, AffinityMaskSupported = true },
                    $"已删除掩码：{removed?.Name ?? id}{detail}");
            }

            case WorkerPipeContract.CommandQueryMaskUsage:
            {
                var request = Deserialize<MaskUsagePayload>(payload);
                var maskId = (request?.MaskId ?? string.Empty).Trim();
                if (maskId.Length == 0)
                {
                    return new PipeResponse(false, "缺少掩码 Id。", null);
                }

                var plans = await conn.ListPlansAsync(ct).ConfigureAwait(false);
                var all = plans.OfType<SchedulingPlan>().ToList();

                return Ok(new MaskUsagePayload
                {
                    MaskId = maskId,
                    // 与旧版同口径：规则（当前规则集）与已保存方案各算一处引用。
                    Rules = all.SelectMany(static p => p.Rules)
                               .Count(r => string.Equals(r.MaskId, maskId, StringComparison.Ordinal)),
                    Plans = all.Count(p => p.Rules.Any(r => string.Equals(r.MaskId, maskId, StringComparison.Ordinal))),
                });
            }

            case WorkerPipeContract.CommandQuerySchedulingRules:
            {
                var plans = await conn.ListPlansAsync(ct).ConfigureAwait(false);
                var live = ResolveLiveSchedulingPlan(plans);
                var list = live?.Rules.Select(static rule => ToLegacyRulePayload(rule)).ToList() ?? [];
                return Ok(list);
            }

            case WorkerPipeContract.CommandSaveSchedulingRule:
            {
                var req = Deserialize<SaveScheduleRulePayload>(payload);
                if (req is null)
                {
                    return new PipeResponse(false, "调度规则载荷为空。", null);
                }

                if (string.IsNullOrWhiteSpace(req.ProcessName))
                {
                    return new PipeResponse(false, "processName 不能为空", null);
                }

                string processName = req.ProcessName.Trim();
                string requestId = (req.Id ?? string.Empty).Trim();

                List<SchedulingRule> rules = await LiveRulesAsync(conn, ct).ConfigureAwait(false);

                int index = -1;
                if (requestId.Length > 0)
                {
                    index = rules.FindIndex(r => string.Equals(RuleHandleOf(r), requestId, StringComparison.OrdinalIgnoreCase));
                }

                // Id 没命中就退回按进程名匹配：同名规则只留一条（旧版行为）。
                if (index < 0)
                {
                    index = rules.FindIndex(r => string.Equals(r.ProcessMatch.Trim(), processName, StringComparison.OrdinalIgnoreCase));
                }

                SchedulingRule? existing = index >= 0 ? rules[index] : null;

                string targetType = (req.TargetType ?? string.Empty).Trim();
                string targetValue = (req.TargetValue ?? string.Empty).Trim();

                string? cpuMask = null;
                string? maskId = null;
                string? cpuSets = null;

                if (string.Equals(targetType, "mask", StringComparison.OrdinalIgnoreCase))
                {
                    // UI 传的是掩码 Id：掩码值由持有主副本的这一侧查、快照，界面不必复制一份解析逻辑。
                    MaskEntryPayload? mask = LoadLocalMasks()
                        .FirstOrDefault(m => string.Equals(m.Id, targetValue, StringComparison.OrdinalIgnoreCase));

                    if (mask is null)
                    {
                        return new PipeResponse(false, $"掩码不存在：{targetValue}", null);
                    }

                    if (mask.Mask.HasHighBits)
                    {
                        return new PipeResponse(false, $"掩码「{mask.Name}」超过 64 个逻辑处理器，亲和性掩码无法表达，请改用 CPU Sets。", null);
                    }

                    maskId = mask.Id;
                    cpuMask = FormatAffinityMask(mask.Mask);
                }
                else if (string.Equals(targetType, "ccd", StringComparison.OrdinalIgnoreCase))
                {
                    // 旧版协议：core group 序号。换算成掩码后再存，落盘不再有 CCD 枚举。
                    string ccdText = targetValue.StartsWith("CCD", StringComparison.OrdinalIgnoreCase)
                        ? targetValue[3..]
                        : targetValue;

                    if (!int.TryParse(ccdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int groupIndex))
                    {
                        return new PipeResponse(false, $"ccd 的 targetValue 必须是核心组序号，收到：{targetValue}", null);
                    }

                    string? groupMask = await TryResolveGroupMaskAsync(conn, groupIndex, ct).ConfigureAwait(false);
                    if (groupMask is null)
                    {
                        return new PipeResponse(false, $"核心组 {groupIndex} 不存在或读不到拓扑。", null);
                    }

                    cpuMask = groupMask;
                }
                else if (string.Equals(targetType, "cpusets", StringComparison.OrdinalIgnoreCase))
                {
                    if (targetValue.Length == 0)
                    {
                        return new PipeResponse(false, "targetType=cpusets 时 targetValue 必须是处理器集合（如 0-3,8-11）", null);
                    }

                    cpuSets = targetValue;
                }
                else if (!string.Equals(targetType, "none", StringComparison.OrdinalIgnoreCase))
                {
                    return new PipeResponse(false, $"targetType 必须是 mask、cpusets 或 none，收到：{req.TargetType}", null);
                }

                // Enabled 留空 = 不动这条规则，新建按启用处理（false 与「没传」是两件事）。
                bool enabled = req.Enabled ?? existing?.Enabled ?? true;
                string? priority = string.IsNullOrWhiteSpace(req.Priority) ? null : req.Priority;

                SchedulingRule rule = new()
                {
                    // 覆盖时保留原 Id：换 Id 会让界面手里的行柄立刻失效。
                    Id = existing?.Id ?? (requestId.Length > 0 ? requestId : Guid.NewGuid().ToString("N")),
                    ProcessMatch = processName,
                    CpuMask = cpuMask,
                    MaskId = maskId,
                    CpuSets = cpuSets,
                    Priority = priority,
                    // 旧版规则带路径回显，界面「路径」列直接读它。
                    Path = string.IsNullOrWhiteSpace(existing?.Path) ? null : existing.Path,
                    Enabled = enabled,
                    Enforce = existing?.Enforce ?? true,
                };

                List<SchedulingRule> next = new(rules);
                if (index >= 0)
                {
                    next[index] = rule;
                }
                else
                {
                    next.Add(rule);
                }

                await SaveLiveRulesAsync(conn, next, ct).ConfigureAwait(false);
                return OkEmpty($"已保存规则：{processName}");
            }

            case WorkerPipeContract.CommandDeleteSchedulingRule:
            {
                string key = payload?.Trim().Trim('"') ?? string.Empty;
                if (key.Length == 0)
                {
                    return new PipeResponse(false, "Payload 必须是规则 Id（也可继续传进程名）", null);
                }

                List<SchedulingRule> rules = await LiveRulesAsync(conn, ct).ConfigureAwait(false);

                // 按 Id 删，找不到退回按名字（兼容旧界面与手工敲命令行的场景）。
                int index = rules.FindIndex(r => string.Equals(RuleHandleOf(r), key, StringComparison.OrdinalIgnoreCase));
                if (index < 0)
                {
                    index = rules.FindIndex(r => string.Equals(r.ProcessMatch.Trim(), key, StringComparison.OrdinalIgnoreCase));
                }

                if (index < 0)
                {
                    return new PipeResponse(false, $"规则不存在：{key}", null);
                }

                string removed = rules[index].ProcessMatch;
                List<SchedulingRule> next = new(rules);
                next.RemoveAt(index);

                await SaveLiveRulesAsync(conn, next, ct).ConfigureAwait(false);
                return OkEmpty($"已删除规则：{removed}");
            }

            case WorkerPipeContract.CommandClearAllSchedules:
            {
                var ledger = await conn.ListLedgerAsync(ct).ConfigureAwait(false);
                foreach (var entry in ledger.Where(static e => e.Target.StartsWith("sched.", StringComparison.Ordinal)))
                {
                    await conn.ReleaseLedgerAsync(entry.Target, ct).ConfigureAwait(false);
                }
                return OkEmpty("已清理调度接管");
            }

            case WorkerPipeContract.CommandQueryScenarioRules:
            {
                var summaries = await conn.ListScenesAsync(ct).ConfigureAwait(false);
                var list = new List<ScenarioRulePayload>();
                foreach (var s in summaries)
                {
                    var full = await conn.GetSceneAsync(s.Id, ct).ConfigureAwait(false);
                    var trig = full.Triggers.FirstOrDefault();
                    list.Add(new ScenarioRulePayload
                    {
                        Id = full.Id,
                        Trigger = MapTriggerToLegacy(trig?.Kind, trig?.Argument),
                        Argument = trig?.Argument ?? string.Empty,
                        ProfileId = full.Actions.FirstOrDefault()?.PlanId ?? string.Empty,
                        Priority = full.Priority,
                        Enabled = full.Enabled,
                    });
                }
                return Ok(list);
            }

            case WorkerPipeContract.CommandQueryScenarioState:
            {
                var summaries = await conn.ListScenesAsync(ct).ConfigureAwait(false);
                return Ok(new ScenarioStatePayload
                {
                    Enabled = summaries.Any(static s => s.Enabled),
                });
            }

            case WorkerPipeContract.CommandSaveScenarioRule:
            {
                var req = Deserialize<ScenarioRulePayload>(payload);
                if (req is null)
                {
                    return new PipeResponse(false, "场景规则为空。", null);
                }

                var arg = req.Trigger switch
                {
                    ScenarioTrigger.OnBattery => "dc",
                    ScenarioTrigger.OnAcPower => "ac",
                    _ => req.Argument,
                };
                var scene = new Scene
                {
                    Id = string.IsNullOrWhiteSpace(req.Id) ? Guid.NewGuid().ToString("N") : req.Id,
                    Name = string.IsNullOrWhiteSpace(req.Argument) ? req.Trigger.ToString() : req.Argument,
                    Priority = req.Priority,
                    Enabled = req.Enabled,
                    Triggers = [new SceneTrigger { Kind = MapLegacyTrigger(req.Trigger), Argument = arg }],
                    Actions = string.IsNullOrWhiteSpace(req.ProfileId) ? [] : [new SceneAction { PlanId = req.ProfileId }],
                    RestoreOnExit = true,
                };
                await conn.SaveSceneAsync(scene, ct).ConfigureAwait(false);
                return OkEmpty("已保存场景");
            }

            case WorkerPipeContract.CommandDeleteScenarioRule:
            {
                var id = payload?.Trim().Trim('"') ?? string.Empty;
                await conn.DeleteSceneAsync(id, ct).ConfigureAwait(false);
                return OkEmpty("已删除场景");
            }

            case WorkerPipeContract.CommandSetScenarioEnabled:
                return OkEmpty("ok");

            case WorkerPipeContract.CommandQueryUiSettings:
            {
                await conn.GetSettingsAsync(ct).ConfigureAwait(false);
                return Ok(new UiSettingsPayload());
            }

            case WorkerPipeContract.CommandSaveUiSettings:
                return OkEmpty("已保存设置");

            case WorkerPipeContract.CommandSnapshotLogs:
            {
                var logs = await conn.GetLogAsync(200, ct).ConfigureAwait(false);
                return new PipeResponse(true, "ok", BuildLogSnapshot(logs, await SafeDataDirectoryAsync(conn, ct).ConfigureAwait(false)));
            }

            case WorkerPipeContract.CommandClearLogs:
                return OkEmpty("ok");

            case WorkerPipeContract.CommandQueryBootGuard:
                return Ok(new BootGuardStatusPayload { Failures = 0, Blocked = false });

            case WorkerPipeContract.CommandFactoryReset:
            case WorkerPipeContract.CommandRegisterAutoStart:
            case WorkerPipeContract.CommandUnregisterAutoStart:
                return OkEmpty("ok");

            default:
                return new PipeResponse(false, $"未映射的旧版命令：{command}", null);
        }
    }

    /// <summary>
    /// 拼旧版 <c>snapshot-logs</c> 的行文本。<c>Zentwik.UI.ViewModels.LogsViewModel.Parse</c> 只认这一套格式，
    /// 别按「好看」改成 <c>时间 [级别] 消息</c>：那样列表会被整段跳过，或者被消息里自带的竖线切碎。
    /// 首行统计、第二行目录、其余一行一条。
    /// </summary>
    private static string BuildLogSnapshot(IReadOnlyList<LogEntryDto> logs, string? dataDirectory)
    {
        int info = 0;
        int warn = 0;
        int error = 0;
        LogEntryDto? lastWarn = null;
        LogEntryDto? lastError = null;

        foreach (LogEntryDto entry in logs)
        {
            switch (NormalizeLogLevel(entry.Level))
            {
                case "INFO":
                    info++;
                    break;
                case "WARN":
                    warn++;
                    lastWarn = entry;
                    break;
                case "ERROR":
                case "FATAL":
                    error++;
                    lastError = entry;
                    break;
            }
        }

        // 最近一条异常：错误优先，没有错误才退到警告。
        LogEntryDto? issue = lastError ?? lastWarn;

        var builder = new StringBuilder();

        builder.Append("#stats|")
               .Append(logs.Count.ToString(CultureInfo.InvariantCulture)).Append('|')
               .Append(info.ToString(CultureInfo.InvariantCulture)).Append('|')
               .Append(warn.ToString(CultureInfo.InvariantCulture)).Append('|')
               .Append(error.ToString(CultureInfo.InvariantCulture)).Append('|')
               .Append('0');   // 致命：新版日志只有 info/warn/error 三档

        if (issue is null)
        {
            builder.Append("|||");
        }
        else
        {
            builder.Append('|')
                   .Append(issue.Timestamp.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture))
                   .Append('|')
                   .Append(NormalizeLogLevel(issue.Level))
                   .Append('|')
                   .Append(EscapeLogMessage(ClipLogMessage(issue.Message)));
        }

        if (!string.IsNullOrEmpty(dataDirectory))
        {
            builder.Append('\n').Append("#path|").Append(Path.Combine(dataDirectory, "logs"));
        }

        foreach (LogEntryDto entry in logs)
        {
            builder.Append('\n')
                   .Append(entry.Timestamp.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture))
                   .Append('|')
                   .Append(NormalizeLogLevel(entry.Level))
                   .Append('|')
                   .Append(EscapeLogMessage(entry.Message));
        }

        return builder.ToString();
    }

    /// <summary>新版级别是小写三档，旧版界面按 DEBUG/INFO/WARN/ERROR/FATAL 认，必须归一。</summary>
    private static string NormalizeLogLevel(string level) => level.ToUpperInvariant() switch
    {
        "INFORMATION" => "INFO",
        "WARNING" => "WARN",
        "CRITICAL" => "FATAL",
        var other => other,
    };

    /// <summary>协议按行切分，一条日志必须占一行；换行转成字面量 <c>\n</c>，界面再还原。</summary>
    private static string EscapeLogMessage(string message) =>
        message.Replace("\r\n", "\\n", StringComparison.Ordinal)
               .Replace("\r", "\\n", StringComparison.Ordinal)
               .Replace("\n", "\\n", StringComparison.Ordinal);

    /// <summary>进统计行的异常只留摘要，整段照抄会把首行撑成一条长消息。</summary>
    private static string ClipLogMessage(string message) =>
        message.Length <= 300 ? message : string.Concat(message.AsSpan(0, 300), "…");

    /// <summary>日志目录由服务端决定（服务模式 ProgramData、控制台模式 LocalAppData），客户端不猜。</summary>
    private static async Task<string?> SafeDataDirectoryAsync(AgentConnection conn, CancellationToken ct)
    {
        try
        {
            return (await conn.GetStatusAsync(ct).ConfigureAwait(false)).DataDirectory;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<FMaxRangeDto?> SafeProbeFMaxAsync(AgentConnection conn, CancellationToken ct)
    {
        try
        {
            return await conn.ProbeFMaxRangeAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static int ParsePriorityInt(string? priority) => priority switch
    {
        "Idle" => 0x40,
        "BelowNormal" => 0x4000,
        "Normal" => 0x20,
        "AboveNormal" => 0x8000,
        "High" => 0x80,
        _ => 0x20,
    };

    private static string MapLegacyTrigger(ScenarioTrigger trigger) => trigger switch
    {
        ScenarioTrigger.ProcessRunning => SceneTriggerKinds.Process,
        ScenarioTrigger.ProcessExited => SceneTriggerKinds.ProcessExited,
        ScenarioTrigger.OnBattery => SceneTriggerKinds.PowerSource,
        ScenarioTrigger.OnAcPower => SceneTriggerKinds.PowerSource,
        _ => SceneTriggerKinds.Manual,
    };

    private static ScenarioTrigger MapTriggerToLegacy(string? kind, string? arg) => kind switch
    {
        SceneTriggerKinds.Process => ScenarioTrigger.ProcessRunning,
        SceneTriggerKinds.ProcessExited => ScenarioTrigger.ProcessExited,
        SceneTriggerKinds.PowerSource when string.Equals(arg, "ac", StringComparison.OrdinalIgnoreCase) => ScenarioTrigger.OnAcPower,
        SceneTriggerKinds.PowerSource => ScenarioTrigger.OnBattery,
        _ => ScenarioTrigger.ProcessRunning,
    };

    private static PlanEntryPayload ToLegacyPlanPayload(
        Plan plan,
        bool isActive,
        IReadOnlyList<MaskEntryPayload>? masks = null)
    {
        var kind = plan.Kind switch
        {
            Domain.Plans.PlanKind.CpuTuning => PlanKinds.Tuning,
            Domain.Plans.PlanKind.Power => PlanKinds.Power,
            Domain.Plans.PlanKind.Scheduling => PlanKinds.Scheduling,
            _ => PlanKinds.Tuning,
        };

        var payload = new PlanEntryPayload
        {
            Id = plan.Id,
            Name = plan.Name,
            Kind = kind,
            IsActive = isActive,
        };

        if (plan is CpuTuningPlan cpu)
        {
            payload.FMaxMHz = (uint)(cpu.FMaxLimitMhz ?? 0);
            if (cpu.Cores.Count > 0)
            {
                var maxCore = cpu.Cores.Max(static c => c.CoreIndex);
                var arr = new int[maxCore + 1];
                foreach (var c in cpu.Cores)
                {
                    arr[c.CoreIndex] = c.Offset ?? 0;
                }
                payload.CoreMargins = arr;
            }

            if (cpu.CurveShaper?.Values is { Count: CurveShaperConfig.ValueCount } csValues)
            {
                payload.CurveShaper = [.. csValues];
            }

            if (cpu.Intel is { } intel)
            {
                payload.IntelCoreMilliVolts = intel.CoreMilliVolts;
                payload.IntelGraphicsMilliVolts = intel.GraphicsMilliVolts;
                payload.IntelCacheMilliVolts = intel.CacheMilliVolts;
                payload.IntelRatios = intel.Ratios is { Count: > 0 } ratios ? [.. ratios] : null;
            }
            else if (cpu.IntelVoltageOffsetMillivolts is { } legacyMv)
            {
                payload.IntelCoreMilliVolts = legacyMv;
            }

            if (cpu.Oc is { } oc)
            {
                payload.OcAllCoreMhz = oc.AllCoreMhz;
                payload.OcCpuMilliVolts = oc.CpuMilliVolts;
                payload.OcPboScalar = oc.PboScalar;
            }
        }
        else if (plan is PowerPlan power)
        {
            payload.PowerSchemeGuid = power.BaseSchemeGuid?.ToString("D") ?? string.Empty;
        }
        else if (plan is SchedulingPlan sched)
        {
            payload.RuleCount = sched.Rules.Count;

            // 指纹供界面判断「当前规则是不是已经和这份方案一致」。
            // 少了它，脏标记只能一直亮着 —— 有保存按钮永远点得动，用户分不清改没改。
            payload.RuleDigest = ScheduleRuleDigest.Of(
                sched.Rules.Select(rule => ToLegacyRulePayload(rule, masks)));
        }

        return payload;
    }

    /// <summary>
    /// 规则的对外句柄：有 Id 用 Id，旧数据没有 Id 时退回进程名。
    /// 删除、更新、指纹三处必须同口径，否则界面手里的行柄会对不上。
    /// </summary>
    private static string RuleHandleOf(SchedulingRule rule) =>
        string.IsNullOrEmpty(rule.Id) ? rule.ProcessMatch : rule.Id;

    /// <summary>
    /// SchedulingRule → 旧协议投影。查询、方案指纹、掩码用量全走这一份，
    /// 避免「查询按 Id、指纹按掩码位」两边永不相等。
    /// </summary>
    private static ScheduleRulePayload ToLegacyRulePayload(
        SchedulingRule rule,
        IReadOnlyList<MaskEntryPayload>? masks = null)
    {
        string targetType;
        string targetValue;

        if (rule.CpuSets is not null)
        {
            targetType = "cpusets";
            targetValue = rule.CpuSets;
        }
        else if (rule.CpuMask is not null || rule.MaskId is not null)
        {
            targetType = "mask";
            targetValue = MaskTargetValueOf(rule, masks);
        }
        else
        {
            targetType = "none";
            targetValue = string.Empty;
        }

        return new ScheduleRulePayload
        {
            Id = RuleHandleOf(rule),
            ProcessName = rule.ProcessMatch,
            TargetType = targetType,
            TargetValue = targetValue,
            // 空串是「这条规则不碰优先级」，不是「标准」—— 写成 Normal 会在下次保存时真的写一次优先级。
            Priority = rule.Priority ?? string.Empty,
            Enabled = rule.Enabled,
            Path = rule.Path ?? string.Empty,
        };
    }

    /// <summary>
    /// 规则指向的掩码，按 Id 输出。
    /// 旧规则只有掩码位、没有 MaskId：按位反查掩码表补上，让规则与方案快照投影出同一个值。
    /// </summary>
    private static string MaskTargetValueOf(SchedulingRule rule, IReadOnlyList<MaskEntryPayload>? masks)
    {
        if (!string.IsNullOrEmpty(rule.MaskId))
        {
            return rule.MaskId;
        }

        if (rule.CpuMask is null || masks is null)
        {
            return rule.CpuMask ?? string.Empty;
        }

        foreach (MaskEntryPayload mask in masks)
        {
            if (string.Equals(FormatAffinityMask(mask.Mask), rule.CpuMask, StringComparison.OrdinalIgnoreCase))
            {
                return mask.Id;
            }
        }

        return rule.CpuMask;
    }

    /// <summary>亲和性掩码的线上写法（后端按 <c>0x…</c> 十六进制解析）。</summary>
    private static string FormatAffinityMask(CoreMask mask) => "0x" + mask.Low.ToString("X", CultureInfo.InvariantCulture);

    /// <summary>
    /// 当前生效的调度规则集 = 最近一次应用过的调度方案；一份都没应用过时退回最早建的那份。
    ///
    /// 旧版的规则集是全局单例（schedules.json），方案只是它的快照；
    /// 新版把规则存在方案里，因此必须指定「哪一份是活规则」。按「应用过」认，
    /// 其余方案才是可切换的存档 —— 否则改了规则却打到别的方案上，界面永远对不上。
    /// </summary>
    private static SchedulingPlan? ResolveLiveSchedulingPlan(IEnumerable<Plan> plans)
    {
        var scheduling = plans.OfType<SchedulingPlan>().ToList();
        if (scheduling.Count == 0)
        {
            return null;
        }

        return scheduling
            .OrderByDescending(static p => p.LastApply?.State is PlanApplyState.Applied or PlanApplyState.Partial)
            .ThenByDescending(static p => p.LastApply?.AppliedAt ?? DateTimeOffset.MinValue)
            .ThenBy(static p => p.CreatedAt)
            .First();
    }

    private static async Task<List<SchedulingRule>> LiveRulesAsync(AgentConnection conn, CancellationToken ct)
    {
        var plans = await conn.ListPlansAsync(ct).ConfigureAwait(false);
        return ResolveLiveSchedulingPlan(plans)?.Rules.ToList() ?? [];
    }

    /// <summary>把改好的规则写回当前规则集；一份调度方案都没有就建一份承载它。</summary>
    private static async Task SaveLiveRulesAsync(
        AgentConnection conn,
        List<SchedulingRule> rules,
        CancellationToken ct)
    {
        var plans = await conn.ListPlansAsync(ct).ConfigureAwait(false);
        var live = ResolveLiveSchedulingPlan(plans);
        var now = DateTimeOffset.Now;

        SchedulingPlan plan = live is null
            ? new SchedulingPlan
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = "默认调度方案",
                CreatedAt = now,
                UpdatedAt = now,
                Rules = rules,
            }
            : live with { Rules = rules, UpdatedAt = now };

        await conn.SavePlanAsync(plan, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 旧协议 <c>ccd</c> 目标：核心组序号 → 亲和性掩码。
    /// 新界面只提供「掩码表 / 默认」，这条路径留给升级途中混搭的旧界面与命令行。
    /// </summary>
    private static async Task<string?> TryResolveGroupMaskAsync(
        AgentConnection conn,
        int groupIndex,
        CancellationToken ct)
    {
        if (groupIndex < 0)
        {
            return null;
        }

        var tuning = await conn.ReadTuningAsync(ct).ConfigureAwait(false);
        var ccdGroups = tuning.Cores
            .Where(static c => c.Ccd.HasValue)
            .GroupBy(static c => c.Ccd!.Value)
            .OrderBy(static g => g.Key)
            .ToList();

        if (ccdGroups.Count == 0 || groupIndex >= ccdGroups.Count)
        {
            return null;
        }

        int bits = 0;
        foreach (var core in ccdGroups[groupIndex])
        {
            if (core.Core is >= 0 and < 64)
            {
                bits |= 1 << core.Core;
            }
        }

        return bits == 0 ? null : "0x" + bits.ToString("X", CultureInfo.InvariantCulture);
    }

    private static Plan FromLegacyPlanPayload(SavePlanPayload req)
    {
        var now = DateTimeOffset.Now;
        var id = string.IsNullOrWhiteSpace(req.Id) ? Guid.NewGuid().ToString("N") : req.Id;
        return req.Kind switch
        {
            PlanKinds.Power => new PowerPlan
            {
                Id = id,
                Name = req.Name,
                BaseSchemeGuid = Guid.TryParse(req.PowerSchemeGuid, out var g) ? g : null,
                CreatedAt = now,
                UpdatedAt = now,
            },
            PlanKinds.Scheduling => new SchedulingPlan
            {
                Id = id,
                Name = req.Name,
                CreatedAt = now,
                UpdatedAt = now,
            },
            _ => new CpuTuningPlan
            {
                Id = id,
                Name = req.Name,
                FMaxLimitMhz = req.FMaxMHz is > 0 ? (int)req.FMaxMHz.Value : null,
                // CO 与 CS 互斥：带 CS 的方案不写逐核 CO，避免同一份方案里两个写入入口互相回退。
                Cores = req.CurveShaper is { Length: CurveShaperConfig.ValueCount }
                    ? []
                    : req.CoreMargins?.Select(static (v, i) => new CoreTuning { CoreIndex = i, Offset = v }).ToArray() ?? [],
                CurveShaper = req.CurveShaper is { Length: CurveShaperConfig.ValueCount } cs
                    ? new CurveShaperConfig { Values = cs }
                    : null,
                Intel = req.IntelCoreMilliVolts is null
                        && req.IntelGraphicsMilliVolts is null
                        && req.IntelCacheMilliVolts is null
                        && req.IntelRatios is null
                    ? null
                    : new IntelTuningConfig
                    {
                        CoreMilliVolts = req.IntelCoreMilliVolts,
                        GraphicsMilliVolts = req.IntelGraphicsMilliVolts,
                        CacheMilliVolts = req.IntelCacheMilliVolts,
                        Ratios = req.IntelRatios,
                    },
                Oc = req.OcAllCoreMhz is null && req.OcCpuMilliVolts is null && req.OcPboScalar is null
                    ? null
                    : new RuntimeOcConfig
                    {
                        AllCoreMhz = req.OcAllCoreMhz,
                        CpuMilliVolts = req.OcCpuMilliVolts,
                        PboScalar = req.OcPboScalar,
                    },
                CreatedAt = now,
                UpdatedAt = now,
            },
        };
    }

    private static List<MaskEntryPayload> LoadLocalMasks()
    {
        try
        {
            if (!File.Exists(new AppPaths().File("masks.json")))
            {
                return [];
            }

            var json = File.ReadAllText(new AppPaths().File("masks.json"));
            return JsonSerializer.Deserialize<List<MaskEntryPayload>>(json, IpcJsonContext.Options) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static void SaveLocalMasks(List<MaskEntryPayload> masks)
    {
        try
        {
            var dir = Path.GetDirectoryName(new AppPaths().File("masks.json"));
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(new AppPaths().File("masks.json"), JsonSerializer.Serialize(masks, IpcJsonContext.Options));
        }
        catch
        {
        }
    }

    /// <summary>刷新外壳左下角的状态灯</summary>
    public async Task RefreshStatusAsync()
    {
        WorkerStatus status = WorkerStatus.Instance;

        if (ForcedOffline)
        {
            status.IsConnected = false;
            status.IsElevated = false;
            return;
        }

        PipeResponse? pong = await SendAsync(WorkerPipeContract.CommandPing, null, 800).ConfigureAwait(true);

        if (pong is not { Success: true })
        {
            // 对端回了原因（版本不一致）就照原文显示，别一律说成「未响应」。
            status.FailureDetail = string.IsNullOrWhiteSpace(pong?.Message) ? null : pong!.Message;
            status.IsConnected = false;
            status.IsElevated = false;
            return;
        }

        status.FailureDetail = null;
        status.IsConnected = true;

        IpcOutcome<SmuStatusPayload> smu = await QuerySmuStatusAsync().ConfigureAwait(true);

        // 提权状态与通道可用性是两件事：缺驱动时进程仍可能以管理员运行。
        status.IsElevated = smu is { TransportFailed: false, Success: true, Value.Elevated: true };
        status.Vendor = smu is { TransportFailed: false, Success: true } ? smu.Value?.Vendor : null;
        status.IntelTuning = smu is { TransportFailed: false, Success: true, Value.IntelTuning: true };

        IpcOutcome<CapabilitySnapshotPayload> capabilities = await QueryCapabilitiesAsync().ConfigureAwait(true);
        status.ApplyCapabilities(
            capabilities is { TransportFailed: false, Success: true, Value: not null }
                ? capabilities.Value!.Capabilities
                : null);
    }

    // 调校页的三条命令（强类型出口）

    /// <summary>模块与能力快照。老版本 Worker 不认这条命令，返回传输失败，调用方按老逻辑降级。</summary>
    public async Task<IpcOutcome<CapabilitySnapshotPayload>> QueryCapabilitiesAsync(
        int timeoutMs = 2_000,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQueryCapabilities,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<CapabilitySnapshotPayload>(response);
    }

    /// <summary>Success = true 只代表查询本身成功，SMU 是否可写看 SmuStatusPayload.Available。</summary>
    public async Task<IpcOutcome<SmuStatusPayload>> QuerySmuStatusAsync(
        int timeoutMs = 2_000,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQuerySmuStatus,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<SmuStatusPayload>(response);
    }

    /// <summary>CO + FMax），**只读**</summary>
    public async Task<IpcOutcome<TuningSnapshotPayload>> QueryTuningSnapshotAsync(
        int timeoutMs = 15_000,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQuerySmuSnapshot,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<TuningSnapshotPayload>(response);
    }

    /// <summary>Intel 电压偏移与睿频上限，只读</summary>
    public async Task<IpcOutcome<IntelTuningPayload>> QueryIntelTuningAsync(
        int timeoutMs = 15_000,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQueryIntelTuning,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<IntelTuningPayload>(response);
    }

    /// <summary>写入 Intel 调校值；返回写后重新读取的结果</summary>
    public async Task<IpcOutcome<IntelTuningPayload>> ApplyIntelTuningAsync(
        ApplyIntelTuningPayload request,
        int timeoutMs = 30_000,
        CancellationToken cancellationToken = default)
    {
        string payload = JsonSerializer.Serialize(
            request, IpcJsonContext.Options);

        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandApplyIntelTuning,
            payload,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<IntelTuningPayload>(response);
    }

    // 方案（plans.json，三类各自独立）

    /// <summary>三类分开查，而不是一次全拿：三页各管各的方案， 合成一次会让「切了调校方案，进程页的方案条也跟着变」</summary>
    public async Task<IpcOutcome<PlanListPayload>> QueryPlansAsync(
        PlanKind kind,
        int timeoutMs = 3_000,
        CancellationToken cancellationToken = default)
    {
        string payload = JsonSerializer.Serialize(
            new PlanQueryPayload { Kind = PlanKinds.ToWire(kind) }, IpcJsonContext.Options);

        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQueryPlans,
            payload,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<PlanListPayload>(response);
    }

    /// <summary>三类方案各自当前生效的 Id。轮询用，只取 Id 不带参数。</summary>
    /// <remarks>
    /// 不走自动拉起：用户手动关掉的 Worker 不该被一次轮询悄悄叫回来，
    /// 那会让人以为「杀了也还在」。
    /// </remarks>
    public async Task<IpcOutcome<ActivePlansPayload>> QueryActivePlansAsync(
        int timeoutMs = 1_500,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQueryActivePlans,
            null,
            timeoutMs,
            cancellationToken,
            allowAutoStart: false).ConfigureAwait(false);

        return ToOutcome<ActivePlansPayload>(response);
    }

    /// <summary>Id 覆盖一份方案</summary>
    public async Task<IpcOutcome<string>> SavePlanAsync(
        PlanKind kind,
        string? id,
        string name,
        int[]? coreMargins = null,
        uint? fMaxMHz = null,
        string? powerSchemeGuid = null,
        ApplyPowerPolicyPayload? powerPolicy = null,
        int[]? curveShaper = null,
        int? intelCoreMilliVolts = null,
        int? intelGraphicsMilliVolts = null,
        int? intelCacheMilliVolts = null,
        int[]? intelRatios = null,
        int? ocAllCoreMhz = null,
        int? ocCpuMilliVolts = null,
        int? ocPboScalar = null,
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        string payload = JsonSerializer.Serialize(
            new SavePlanPayload
            {
                Kind = PlanKinds.ToWire(kind),
                Id = string.IsNullOrWhiteSpace(id) ? null : id,
                Name = name,
                CoreMargins = coreMargins,
                FMaxMHz = fMaxMHz,
                PowerSchemeGuid = powerSchemeGuid,
                PowerPolicy = powerPolicy,
                CurveShaper = curveShaper,
                IntelCoreMilliVolts = intelCoreMilliVolts,
                IntelGraphicsMilliVolts = intelGraphicsMilliVolts,
                IntelCacheMilliVolts = intelCacheMilliVolts,
                IntelRatios = intelRatios,
                OcAllCoreMhz = ocAllCoreMhz,
                OcCpuMilliVolts = ocCpuMilliVolts,
                OcPboScalar = ocPboScalar,
            }, IpcJsonContext.Options);

        return await SendSimpleAsync(WorkerPipeContract.CommandSavePlan, payload, timeoutMs, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary><c>delete-plan</c>：删除一份方案。不回滚硬件设置。</summary>
    public async Task<IpcOutcome<string>> DeletePlanAsync(
        PlanKind kind,
        string id,
        int timeoutMs = 3_000,
        CancellationToken cancellationToken = default)
    {
        string payload = JsonSerializer.Serialize(
            new PlanRefPayload { Kind = PlanKinds.ToWire(kind), Id = id }, IpcJsonContext.Options);

        return await SendSimpleAsync(WorkerPipeContract.CommandDeletePlan, payload, timeoutMs, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary><c>rename-plan</c>：改名。Id 不变，场景规则引用不会失效。</summary>
    public async Task<IpcOutcome<string>> RenamePlanAsync(
        PlanKind kind,
        string id,
        string newName,
        int timeoutMs = 3_000,
        CancellationToken cancellationToken = default)
    {
        string payload = JsonSerializer.Serialize(
            new RenamePlanPayload { Kind = PlanKinds.ToWire(kind), Id = id, NewName = newName }, IpcJsonContext.Options);

        return await SendSimpleAsync(WorkerPipeContract.CommandRenamePlan, payload, timeoutMs, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>调校下发最多等 75 秒（Worker 内部等 PawnIO 60 秒）；调度与电源共用同一超时。</summary>
    public async Task<IpcOutcome<string>> ApplyPlanAsync(
        PlanKind kind,
        string id,
        int timeoutMs = 75_000,
        CancellationToken cancellationToken = default)
    {
        string payload = JsonSerializer.Serialize(
            new PlanRefPayload { Kind = PlanKinds.ToWire(kind), Id = id }, IpcJsonContext.Options);

        return await SendSimpleAsync(WorkerPipeContract.CommandApplyPlan, payload, timeoutMs, cancellationToken)
            .ConfigureAwait(false);
    }

    // 界面设置 / 维护

    /// <summary><c>query-ui-settings</c>：读 ui.json 的权威值。</summary>
    public async Task<IpcOutcome<UiSettingsPayload>> QueryUiSettingsAsync(
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQueryUiSettings,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<UiSettingsPayload>(response);
    }

    /// <summary><c>save-ui-settings</c>：写 ui.json，回读全量。</summary>
    public async Task<IpcOutcome<UiSettingsPayload>> SaveUiSettingsAsync(
        UiSettingsPayload payload,
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        string body = JsonSerializer.Serialize(payload, IpcJsonContext.Options);

        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandSaveUiSettings,
            body,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<UiSettingsPayload>(response);
    }

    /// <summary><c>query-boot-guard</c>：读启动护栏状态（连续异常启动次数 / 是否已拦截）。</summary>
    public async Task<IpcOutcome<BootGuardStatusPayload>> QueryBootGuardAsync(
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQueryBootGuard,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<BootGuardStatusPayload>(response);
    }

    /// <summary><c>reset-tuning-safe</c>：恢复默认安全参数并下发一次。</summary>
    public async Task<IpcOutcome<string>> ResetTuningSafeAsync(
        int timeoutMs = 75_000,
        CancellationToken cancellationToken = default)
        => await SendSimpleAsync(
            WorkerPipeContract.CommandResetTuningSafe,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

    /// <summary><c>factory-reset</c>：清空全部用户数据并恢复默认设置。</summary>
    public async Task<IpcOutcome<string>> FactoryResetAsync(
        int timeoutMs = 60_000,
        CancellationToken cancellationToken = default)
        => await SendSimpleAsync(
            WorkerPipeContract.CommandFactoryReset,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

    // 电源策略

    /// <summary>/ DC 五项 + 方案名 + 有无电池）</summary>
    public async Task<IpcOutcome<PowerPolicySnapshot>> QueryPowerPolicyAsync(
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQueryPowerPolicy,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<PowerPolicySnapshot>(response);
    }

    /// <summary><c>query-power-schemes</c>：本机全部电源方案 + 当前活动方案。</summary>
    public async Task<IpcOutcome<PowerSchemeListPayload>> QueryPowerSchemesAsync(
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQueryPowerSchemes,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<PowerSchemeListPayload>(response);
    }

    /// <summary><c>set-active-scheme</c>：只换生效方案，不碰方案里的任何值。</summary>
    public async Task<IpcOutcome<string>> SetActivePowerSchemeAsync(
        Guid guid,
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        return await SendSimpleAsync(
            WorkerPipeContract.CommandSetActivePowerScheme,
            guid.ToString("D"),
            timeoutMs,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>返回刷新后的方案列表（含新方案的 GUID 与新的活动方案），不必再查一次</summary>
    public async Task<IpcOutcome<PowerSchemeListPayload>> CreatePowerSchemeAsync(
        Guid templateGuid,
        string name,
        int timeoutMs = 20_000,
        CancellationToken cancellationToken = default)
    {
        string payload = JsonSerializer.Serialize(
            new CreatePowerSchemePayload { TemplateGuid = templateGuid, Name = name }, IpcJsonContext.Options);

        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandCreatePowerScheme,
            payload,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<PowerSchemeListPayload>(response);
    }

    /// <summary><c>rename-power-scheme</c>：改显示名，返回刷新后的方案列表。</summary>
    public async Task<IpcOutcome<PowerSchemeListPayload>> RenamePowerSchemeAsync(
        Guid guid,
        string name,
        int timeoutMs = 10_000,
        CancellationToken cancellationToken = default)
    {
        string payload = JsonSerializer.Serialize(
            new RenamePowerSchemePayload { Guid = guid, Name = name }, IpcJsonContext.Options);

        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandRenamePowerScheme,
            payload,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<PowerSchemeListPayload>(response);
    }

    /// <summary>删掉的可能是活动方案，系统会自行回落到别的方案 —— 因此活动 GUID 以返回的列表为准，不要在本地猜</summary>
    public async Task<IpcOutcome<PowerSchemeListPayload>> DeletePowerSchemeAsync(
        Guid guid,
        int timeoutMs = 10_000,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandDeletePowerScheme,
            guid.ToString("D"),
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<PowerSchemeListPayload>(response);
    }

    /// <summary>—— Payload 里为 null 的项保持原样</summary>
    public async Task<IpcOutcome<PowerPolicySnapshot>> ApplyPowerPolicyAsync(
        ApplyPowerPolicyPayload payload,
        int timeoutMs = 30_000,
        CancellationToken cancellationToken = default)
    {
        string json = JsonSerializer.Serialize(payload, IpcJsonContext.Options);

        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandApplyPowerPolicy,
            json,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        if (response is null)
        {
            return IpcOutcome<PowerPolicySnapshot>.Unreachable("与后台服务的连接不可用，无法写入电源策略");
        }

        string message = string.IsNullOrWhiteSpace(response.Message) ? string.Empty : response.Message;

        return new IpcOutcome<PowerPolicySnapshot>(
            false,
            response.Success,
            message,
            TryParsePowerSnapshot(response.Payload));
    }

    private static PowerPolicySnapshot? TryParsePowerSnapshot(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<PowerPolicySnapshot>(payload, IpcJsonContext.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // 进程页的六条命令

    /// <summary>CPU 是采样值，按用户操作节奏刷新，不挂高频定时器。</summary>
    public async Task<IpcOutcome<List<ProcessEntryPayload>>> QueryProcessesAsync(
        int timeoutMs = 10_000,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQueryProcesses,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<List<ProcessEntryPayload>>(response);
    }

    /// <summary><c>query-scheduling-rules</c>：全部调度规则。</summary>
    public async Task<IpcOutcome<List<ScheduleRulePayload>>> QuerySchedulingRulesAsync(
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQuerySchedulingRules,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<List<ScheduleRulePayload>>(response);
    }

    /// <summary><c>query-mask-usage</c>：这个掩码被当前规则与已保存方案引用的数量。</summary>
    public async Task<IpcOutcome<MaskUsagePayload>> QueryMaskUsageAsync(
        string maskId,
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        string json = JsonSerializer.Serialize(
            new MaskUsagePayload { MaskId = maskId }, IpcJsonContext.Options);

        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQueryMaskUsage,
            json,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<MaskUsagePayload>(response);
    }

    /// <summary><c>query-masks</c>：自定义掩码列表 + 套数上限。</summary>
    public async Task<IpcOutcome<MaskListPayload>> QueryMasksAsync(
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQueryMasks,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<MaskListPayload>(response);
    }

    /// <summary><c>query-cpu-topology</c>：掩码网格的核数 / 每 CCD 核数 / SMT 宽度。</summary>
    public async Task<IpcOutcome<CpuTopologyPayload>> QueryCpuTopologyAsync(
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQueryCpuTopology,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<CpuTopologyPayload>(response);
    }

    /// <summary><c>save-mask</c>：新增（id 为空）或覆盖一套掩码，返回刷新后的列表。</summary>
    public async Task<IpcOutcome<MaskListPayload>> SaveMaskAsync(
        string? id,
        string name,
        CoreMask mask,
        string? type = null,
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        string json = JsonSerializer.Serialize(
            new SaveMaskPayload
            {
                Id = string.IsNullOrWhiteSpace(id) ? string.Empty : id,
                Name = name,
                Mask = mask,
                Type = string.IsNullOrWhiteSpace(type) ? MaskTypeNames.CpuSets : type
            }, IpcJsonContext.Options);

        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandSaveMask,
            json,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<MaskListPayload>(response);
    }

    /// <summary><c>delete-mask</c>：按 Id 删除，返回刷新后的列表。</summary>
    public async Task<IpcOutcome<MaskListPayload>> DeleteMaskAsync(
        string id,
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandDeleteMask,
            id,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<MaskListPayload>(response);
    }

    /// <summary>保存后按「刷新列表」处理，不就地改行：Worker 可能只接受了一部分。</summary>
    public async Task<IpcOutcome<string>> SaveScheduleRuleAsync(
        SaveScheduleRulePayload payload,
        int timeoutMs = 10_000,
        CancellationToken cancellationToken = default)
    {
        string json = JsonSerializer.Serialize(payload, IpcJsonContext.Options);

        return await SendSimpleAsync(
            WorkerPipeContract.CommandSaveSchedulingRule,
            json,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>delete-scheduling-rule</c>：按规则 Id 删除。</summary>
    public async Task<IpcOutcome<string>> DeleteScheduleRuleAsync(
        string ruleId,
        int timeoutMs = 10_000,
        CancellationToken cancellationToken = default)
    {
        return await SendSimpleAsync(
            WorkerPipeContract.CommandDeleteSchedulingRule,
            ruleId,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>CPU Set 绑定并回到系统默认调度</summary>
    public async Task<IpcOutcome<string>> ClearAllSchedulesAsync(
        int? pid = null,
        int timeoutMs = 10_000,
        CancellationToken cancellationToken = default)
    {
        return await SendSimpleAsync(
            WorkerPipeContract.CommandClearAllSchedules,
            pid?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            timeoutMs,
            cancellationToken).ConfigureAwait(false);
    }

    // 日志页的两条命令

    /// <summary>最近 200 条日志，一行一条纯文本 （yyyy-MM-ddTHH:mm:ss.fff|级别|消息）</summary>
    public async Task<IpcOutcome<string>> SnapshotLogsAsync(
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        return await SendSimpleAsync(
            WorkerPipeContract.CommandSnapshotLogs,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>开机启动方式：mode 为 null 注销计划任务，其余按名称注册。</summary>
    public async Task<IpcOutcome<string>> SetAutoStartAsync(
        string? mode,
        int timeoutMs = 15_000,
        CancellationToken cancellationToken = default)
    {
        return mode is null
            ? await SendSimpleAsync(
                WorkerPipeContract.CommandUnregisterAutoStart, null, timeoutMs, cancellationToken)
                .ConfigureAwait(false)
            : await SendSimpleAsync(
                WorkerPipeContract.CommandRegisterAutoStart, mode, timeoutMs, cancellationToken)
                .ConfigureAwait(false);
    }

    /// <summary><c>clear-logs</c>：清空 Worker 的内存缓冲与日志文件。</summary>
    public async Task<IpcOutcome<string>> ClearLogsAsync(
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        return await SendSimpleAsync(
            WorkerPipeContract.CommandClearLogs,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);
    }

    // 场景页的五条命令

    /// <summary><c>query-scenario-rules</c>：全部场景规则（不含总闸）。</summary>
    public async Task<IpcOutcome<List<ScenarioRulePayload>>> QueryScenarioRulesAsync(
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQueryScenarioRules,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<List<ScenarioRulePayload>>(response);
    }

    /// <summary><c>query-scenario-state</c>：自动切换总闸。</summary>
    public async Task<IpcOutcome<ScenarioStatePayload>> QueryScenarioStateAsync(
        int timeoutMs = 3_000,
        CancellationToken cancellationToken = default)
    {
        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandQueryScenarioState,
            null,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<ScenarioStatePayload>(response);
    }

    /// <summary>回服务端实际状态而不是回显入参：总闸写盘失败时 Worker 保留原值。</summary>
    public async Task<IpcOutcome<ScenarioStatePayload>> SetScenarioEnabledAsync(
        bool enabled,
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        string json = JsonSerializer.Serialize(
            new ScenarioStatePayload { Enabled = enabled }, IpcJsonContext.Options);

        PipeResponse? response = await SendAsync(
            WorkerPipeContract.CommandSetScenarioEnabled,
            json,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return ToOutcome<ScenarioStatePayload>(response);
    }

    /// <summary>为空）或覆盖一条规则</summary>
    public async Task<IpcOutcome<string>> SaveScenarioRuleAsync(
        ScenarioRulePayload rule,
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        string json = JsonSerializer.Serialize(rule, IpcJsonContext.Options);

        return await SendSimpleAsync(
            WorkerPipeContract.CommandSaveScenarioRule,
            json,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>delete-scenario-rule</c>：按规则 Id 删除。</summary>
    public async Task<IpcOutcome<string>> DeleteScenarioRuleAsync(
        string ruleId,
        int timeoutMs = 5_000,
        CancellationToken cancellationToken = default)
    {
        return await SendSimpleAsync(
            WorkerPipeContract.CommandDeleteScenarioRule,
            ruleId,
            timeoutMs,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>只要「成功 / 拒绝」两态、不解析 Payload 的命令走这里</summary>
    private static async Task<IpcOutcome<string>> SendSimpleAsync(
        string command,
        string? payload,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        PipeResponse? response = await WorkerBridge.Instance
            .SendAsync(command, payload, timeoutMs, cancellationToken)
            .ConfigureAwait(false);

        if (response is null)
        {
            return IpcOutcome<string>.Unreachable("与后台服务的连接不可用");
        }

        string message = string.IsNullOrWhiteSpace(response.Message) ? string.Empty : response.Message;

        return response.Success
            ? new IpcOutcome<string>(false, true, message, response.Payload)
            : IpcOutcome<string>.Rejected(message);
    }

    /// <summary>把原始响应折算成强类型结果</summary>
    private static IpcOutcome<T> ToOutcome<T>(PipeResponse? response)
        where T : class
    {
        if (response is null)
        {
            return IpcOutcome<T>.Unreachable("与后台服务的连接不可用");
        }

        string message = string.IsNullOrWhiteSpace(response.Message) ? string.Empty : response.Message;

        if (!response.Success)
        {
            return IpcOutcome<T>.Rejected(message);
        }

        if (string.IsNullOrWhiteSpace(response.Payload))
        {
            // 对端回了 Success = true 就不能折成 Rejected（那是「命令被拒绝」）。
            // 查询方一律判 Value is null，仍走空数据分支；文案兜底否则 Toast 为空。
            string text = message.Length == 0 ? "后台服务没有返回数据" : message;
            return new IpcOutcome<T>(false, true, text, null);
        }

        try
        {
            T? value = JsonSerializer.Deserialize<T>(response.Payload, IpcJsonContext.Options);

            return value is null
                ? IpcOutcome<T>.Rejected("后台服务返回的数据无法解析")
                : new IpcOutcome<T>(false, true, message, value);
        }
        catch (JsonException)
        {
            // 线格式坏了属于版本/部署问题，按「拒绝」报给用户，而不是当成通信中断去重连。
            return IpcOutcome<T>.Rejected("后台服务返回的数据无法解析");
        }
    }
}
