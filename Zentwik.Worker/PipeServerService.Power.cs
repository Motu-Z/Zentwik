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
        // 三个电源命令做成 static 便于单测，不必构造整个 PipeServerService。

        /// <summary><c>query-power-schemes</c>：列出本机全部方案与当前活动方案。</summary>
        internal static PipeResponse RunQueryPowerSchemes(PowerPolicyService power)
        {
            PowerSchemeListPayload payload = BuildSchemeList(power);

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,

                // 一个方案都列不出来也算查询成功，空列表就是答案。
                Success = true,
                Message = $"共 {payload.Schemes.Count} 个电源方案",
                Payload = JsonSerializer.Serialize(payload, IpcJsonContext.Default.PowerSchemeListPayload)
            };
        }

        /// <summary>方案列表 + 当前活动方案；三条变更命令共用。</summary>
        private static PowerSchemeListPayload BuildSchemeList(PowerPolicyService power)
        {
            PowerSchemeListPayload payload = new()
            {
                ActiveGuid = power.GetActiveScheme()
            };

            foreach ((Guid guid, string name) in power.ListSchemes())
            {
                payload.Schemes.Add(new PowerSchemeEntry
                {
                    Guid = guid,
                    Name = name
                });
            }

            return payload;
        }

        /// <summary>create-power-scheme：派生 + 改名 + 切过去；切失败报「建成了但没切」。</summary>
        internal static PipeResponse RunCreatePowerScheme(PowerPolicyService power, string? payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return Fail(PowerPolicyService.EmptySchemeNameMessage);

            CreatePowerSchemePayload? request;
            try
            {
                request = JsonSerializer.Deserialize(payload, IpcJsonContext.Default.CreatePowerSchemePayload);
            }
            catch (JsonException ex)
            {
                return Fail($"请求格式错误：{ex.Message}");
            }

            if (request is null)
                return Fail(PowerPolicyService.EmptySchemeNameMessage);

            (bool created, Guid guid, string? error) = power.CreateScheme(request.TemplateGuid, request.Name);

            if (!created)
                return Fail(error ?? PowerPolicyService.CreateSchemeFailedMessage);

            // 新建即切换。
            (bool activated, string? activateError) = power.SetActiveScheme(guid);

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = activated
                    ? "已创建并切换电源方案"
                    : $"已创建电源方案，但未能切换：{activateError}",
                Payload = JsonSerializer.Serialize(BuildSchemeList(power), IpcJsonContext.Default.PowerSchemeListPayload)
            };
        }

        /// <summary><c>rename-power-scheme</c>：改显示名。</summary>
        internal static PipeResponse RunRenamePowerScheme(PowerPolicyService power, string? payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return Fail(PowerPolicyService.EmptySchemeNameMessage);

            RenamePowerSchemePayload? request;
            try
            {
                request = JsonSerializer.Deserialize(payload, IpcJsonContext.Default.RenamePowerSchemePayload);
            }
            catch (JsonException ex)
            {
                return Fail($"请求格式错误：{ex.Message}");
            }

            if (request is null)
                return Fail(PowerPolicyService.EmptySchemeNameMessage);

            (bool renamed, string? error) = power.RenameScheme(request.Guid, request.Name);

            return renamed
                ? new PipeResponse
                {
                    Version = WorkerPipeContract.ProtocolVersion,
                    Success = true,
                    Message = "已重命名电源方案",
                    Payload = JsonSerializer.Serialize(BuildSchemeList(power), IpcJsonContext.Default.PowerSchemeListPayload)
                }
                : Fail(error ?? PowerPolicyService.RenameSchemeFailedMessage);
        }

        /// <summary><c>delete-power-scheme</c>：删除方案，返回重新枚举后的列表。</summary>
        internal static PipeResponse RunDeletePowerScheme(PowerPolicyService power, string? payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return Fail(PowerPolicyService.EmptySchemeIdMessage);

            if (!Guid.TryParse(payload.Trim(), out Guid guid))
                return Fail("方案 Id 格式错误");

            (bool deleted, string? error) = power.DeleteScheme(guid);

            return deleted
                ? new PipeResponse
                {
                    Version = WorkerPipeContract.ProtocolVersion,

                    // 删掉的可能正是活动方案，活动 GUID 必须重读。
                    Success = true,
                    Message = "已删除电源方案",
                    Payload = JsonSerializer.Serialize(BuildSchemeList(power), IpcJsonContext.Default.PowerSchemeListPayload)
                }
                : Fail(error ?? PowerPolicyService.DeleteSchemeFailedMessage);
        }

        /// <summary>set-active-scheme：只换生效方案，不碰方案里的任何值。</summary>
        internal static PipeResponse RunSetActivePowerScheme(
            PowerPolicyService power,
            PlanService plans,
            string? payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return Fail(PowerPolicyService.EmptySchemeIdMessage);

            // Payload 是裸 GUID 字符串，不是 JSON 对象。
            if (!Guid.TryParse(payload.Trim(), out Guid guid))
                return Fail("方案 Id 格式错误");

            (bool success, string? error) = power.SetActiveScheme(guid);

            if (!success)
                return Fail(error ?? PowerPolicyService.ActivateFailedMessage);

            // 系统计划换人，「生效中」标记要跟着走，否则界面还写上一份。
            plans.MarkActive(PlanKind.Power, plans.FindPowerByScheme(guid)?.Id);

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = "已切换电源方案",
                Payload = null
            };
        }

        /// <summary><c>query-power-policy</c>：读一份快照。</summary>
        /// <summary>Payload 里的方案 GUID。空串或解析不出按「没点名」处理，落到活动方案。</summary>
        private static Guid? ParseSchemeId(string? payload)
            => Guid.TryParse((payload ?? string.Empty).Trim(), out Guid guid) && guid != Guid.Empty
                ? guid
                : null;

        /// <summary>query-power-policy：Payload 可选，是一个方案 GUID。</summary>
        internal static PipeResponse RunQueryPowerPolicy(PowerPolicyService power, string? payload = null)
        {
            Guid? scheme = ParseSchemeId(payload);
            PowerPolicySnapshot snapshot = scheme is null
                ? power.ReadSnapshot()
                : power.ReadSnapshot(scheme.Value);

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,

                // 查询成功；读不到方案是快照内容，不是查询失败。
                Success = true,
                Message = snapshot.ActiveSchemeGuid == Guid.Empty
                    ? PowerPolicyService.NoActiveSchemeForSnapshotMessage
                    : $"电源方案：{snapshot.ActiveSchemeName}",
                Payload = JsonSerializer.Serialize(snapshot, IpcJsonContext.Default.PowerPolicySnapshot)
            };
        }

        /// <summary>apply-power-policy：逐项写、逐项报，最后统一激活一次。</summary>
        internal static PipeResponse RunApplyPowerPolicy(
            PowerPolicyService power, string? payload, IProcessWatcher? watcher = null)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return Fail(PowerPolicyService.EmptyPayloadMessage);

            ApplyPowerPolicyPayload? request;
            try
            {
                request = JsonSerializer.Deserialize(payload, IpcJsonContext.Default.ApplyPowerPolicyPayload);
            }
            catch (JsonException ex)
            {
                // 请求坏了与请求合法但没填字段是两回事，分开报。
                return Fail($"请求格式错误：{ex.Message}");
            }

            if (request is null || request.IsEmpty)
                return Fail(PowerPolicyService.EmptyPayloadMessage);

            // 写哪个方案由请求点名；没点名才落到活动方案。
            Guid? target = request.SchemeId;

            // 第一次应用前记下八项前值：之后的「恢复应用前值」按它写回。
            // 只认请求点名的方案：没点名的是「活动方案」，此时多查一次会打乱调用方对调用次数的预期。
            if (target is Guid ledgerScheme)
                power.RecordBaselineOnce(ledgerScheme, PowerSchemeBaseline.PreviousKind);

            List<string> errors = new();
            int applied = 0;
            bool parkingWritten = false;

            if (request.Epp is int epp)
                MergeWriteResult(errors, ref applied, power.WriteEpp(epp, target: target));

            if (request.BoostMode is int boostMode)
                MergeWriteResult(errors, ref applied, power.WriteBoostMode(boostMode, target: target));

            if (request.MaxProcessorState is int maxState)
                MergeWriteResult(errors, ref applied, power.WriteMaxProcessorState(maxState, target: target));

            if (request.MinProcessorState is int minState)
                MergeWriteResult(errors, ref applied, power.WriteMinProcessorState(minState, target: target));

            if (request.CoolingPolicy is int cooling)
                MergeWriteResult(errors, ref applied, power.WriteCoolingPolicy(cooling, target: target));

            if (request.CoreParkingMin is int coreParking)
            {
                int before = errors.Count;
                MergeWriteResult(errors, ref applied, power.WriteCoreParkingMin(coreParking, target: target));
                parkingWritten |= errors.Count == before;
            }

            if (request.Aspm is int aspm)
                MergeWriteResult(errors, ref applied, power.WriteAspm(aspm, target: target));

            if (request.IdleDisable is bool idleDisable)
                MergeWriteResult(errors, ref applied, power.WriteIdleDisable(idleDisable, target: target));

            if (request.DcEpp is int dcEpp)
                MergeWriteResult(errors, ref applied, power.WriteEpp(dcEpp, dc: true, target: target));

            if (request.DcBoostMode is int dcBoostMode)
                MergeWriteResult(errors, ref applied, power.WriteBoostMode(dcBoostMode, dc: true, target: target));

            if (request.DcMaxProcessorState is int dcMaxState)
                MergeWriteResult(errors, ref applied, power.WriteMaxProcessorState(dcMaxState, dc: true, target: target));

            if (request.DcMinProcessorState is int dcMinState)
                MergeWriteResult(errors, ref applied, power.WriteMinProcessorState(dcMinState, dc: true, target: target));

            if (request.DcCoolingPolicy is int dcCooling)
                MergeWriteResult(errors, ref applied, power.WriteCoolingPolicy(dcCooling, dc: true, target: target));

            if (request.DcCoreParkingMin is int dcCoreParking)
            {
                int before = errors.Count;
                MergeWriteResult(errors, ref applied, power.WriteCoreParkingMin(dcCoreParking, dc: true, target: target));
                parkingWritten |= errors.Count == before;
            }

            if (request.DcAspm is int dcAspm)
                MergeWriteResult(errors, ref applied, power.WriteAspm(dcAspm, dc: true, target: target));

            if (request.DcIdleDisable is bool dcIdleDisable)
                MergeWriteResult(errors, ref applied, power.WriteIdleDisable(dcIdleDisable, dc: true, target: target));

            if (applied == 0)
            {
                return Fail(errors.Count == 0
                    ? PowerPolicyService.EmptyPayloadMessage
                    : string.Join("，", errors));
            }

            // 只有写到活动方案时才需要重新激活：写别的方案不影响系统此刻的行为，
            // 那份值等它被激活时自然生效。
            bool targetIsActive = target is null || target.Value == power.GetActiveScheme();

            (bool activated, string? activateError) = targetIsActive
                ? power.RefreshActiveScheme()
                : (true, null);

            // 停泊变了就重绑：旧 CPU Set 是按停泊时期下发的，不重扫回不到目标集合。
            if (parkingWritten)
                watcher?.ReapplyNow();

            // 部分失败仍报失败，否则界面会把没写成的项也画成已应用。
            if (errors.Count > 0)
            {
                string summary = string.Join("，", errors);

                // 激活失败时不加「部分字段写入失败」前缀：两类问题并列陈述。
                string message = activated
                    ? $"部分字段写入失败：{summary}"
                    : $"{summary}；配置已写入但{activateError}";

                return new PipeResponse
                {
                    Version = WorkerPipeContract.ProtocolVersion,
                    Success = false,
                    Message = message,
                    Payload = TryReadSnapshotPayload(power, target)
                };
            }

            if (!activated)
            {
                return new PipeResponse
                {
                    Version = WorkerPipeContract.ProtocolVersion,
                    Success = false,
                    Message = $"配置已写入但{activateError}",
                    Payload = TryReadSnapshotPayload(power, target)
                };
            }

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = $"已应用 {applied} 项电源策略",
                Payload = TryReadSnapshotPayload(power, target)
            };
        }

        /// <summary>restore-power-defaults：按方案写回系统默认值，最后统一激活一次。</summary>
        internal static PipeResponse RunRestorePowerDefaults(PowerPolicyService power, string? payload)
        {
            Guid scheme = ParseSchemeId(payload) ?? power.GetActiveScheme();
            if (scheme == Guid.Empty)
                return Fail(PowerPolicyService.NoActiveSchemeMessage);

            (bool success, int restored, int skipped, string? error) = power.RestoreDefaults(scheme);

            if (!success)
                return Fail(error ?? PowerPolicyService.NoSchemeDefaultsMessage);

            // 只在目标是活动方案时激活：写别的方案不影响系统此刻的行为。
            (bool activated, string? activateError) = scheme == power.GetActiveScheme()
                ? power.RefreshActiveScheme()
                : (true, null);

            string skippedNote = skipped > 0 ? $"，{skipped} 项本机无默认值" : string.Empty;

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = activated,
                Message = activated
                    ? $"已恢复 {restored} 项系统默认值{skippedNote}"
                    : $"已恢复 {restored} 项{skippedNote}，但{activateError}",
                Payload = TryReadSnapshotPayload(power, scheme)
            };
        }

        /// <summary>import-power-scheme：Payload 是 .pow 绝对路径。导入后立刻记下基线。</summary>
        internal static PipeResponse RunImportPowerScheme(PowerPolicyService power, string? payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return Fail(PowerPolicyService.ImportPathEmptyMessage);

            (bool imported, Guid scheme, string? error) = power.ImportScheme(payload.Trim());

            if (!imported)
                return Fail(error ?? PowerPolicyService.ImportFailedMessage);

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = "已导入电源方案，并记下导入时的基线",
                Payload = JsonSerializer.Serialize(BuildSchemeList(power), IpcJsonContext.Default.PowerSchemeListPayload)
            };
        }

        /// <summary>restore-power-previous：写回第一次应用前的八项取值。</summary>
        internal static PipeResponse RunRestorePowerPrevious(PowerPolicyService power, string? payload)
        {
            Guid scheme = ParseSchemeId(payload) ?? power.GetActiveScheme();
            if (scheme == Guid.Empty)
                return Fail(PowerPolicyService.NoActiveSchemeMessage);

            (bool success, int restored, int failed, string? error) =
                power.RestoreBaseline(scheme, PowerSchemeBaseline.PreviousKind);

            if (!success)
                return Fail(error ?? "这份方案还没有应用前值可恢复");

            (bool activated, string? activateError) = scheme == power.GetActiveScheme()
                ? power.RefreshActiveScheme()
                : (true, null);

            string note = failed > 0 ? $"，{failed} 项失败" : string.Empty;

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = activated,
                Message = activated
                    ? $"已恢复 {restored} 项应用前值{note}"
                    : $"已恢复 {restored} 项{note}，但{activateError}",
                Payload = TryReadSnapshotPayload(power, scheme)
            };
        }

        /// <summary>失败路径的快照兜底：读得到就回，降级快照回 null。</summary>
        private static string? TryReadSnapshotPayload(PowerPolicyService power, Guid? target = null)
        {
            try
            {
                PowerPolicySnapshot snapshot = target is null
                    ? power.ReadSnapshot()
                    : power.ReadSnapshot(target.Value);
                if (snapshot.ActiveSchemeGuid == Guid.Empty)
                    return null;

                return JsonSerializer.Serialize(snapshot, IpcJsonContext.Default.PowerPolicySnapshot);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>把一项写入结果并进已写数 / 错误表，失败原因去重。</summary>
        private static void MergeWriteResult(
            List<string> errors, ref int applied, (bool Success, string? Error) result)
        {
            if (result.Success)
            {
                applied++;
                return;
            }

            string message = string.IsNullOrEmpty(result.Error) ? "未知错误" : result.Error!;
            if (!errors.Contains(message))
                errors.Add(message);
        }
    }
}
