using Zentwik.Core;
using Zentwik.Core.State;
using Zentwik.Core.Scenes;
using Zentwik.Core.Power;
using Zentwik.Core.Plans;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Zentwik.Service.Security;
using Zentwik.Contracts;
using Zentwik.Contracts.Dto;
using Zentwik.Contracts.Json;
using Zentwik.Contracts.Protocol;
using Zentwik.Core.Diagnostics;
using Zentwik.Contracts.Model;
using Zentwik.Platform;

namespace Zentwik.Service;

/// <summary>读循环负责分发，输出统一走一个写循环：两处同时写管道会让帧交错。</summary>
internal sealed class ClientSession : IAsyncDisposable
{
    private const int BacklogThreshold = 256;

    private readonly NamedPipeServerStream _pipe;
    private readonly ServiceServer _server;
    private readonly DiagnosticLog _log;
    private readonly CallerIdentity _caller;
    private readonly Channel<ResponseEnvelope> _outbound = Channel.CreateUnbounded<ResponseEnvelope>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private CancellationTokenSource? _telemetryCts;
    private CurveShaperDto? _curveShaper;
    private FMaxRangeDto? _fmaxRange;
    private int _backlog;
    private long _droppedSamples;
    private int _disposed;

    public ClientSession(NamedPipeServerStream pipe, ServiceServer server, DiagnosticLog log, CallerIdentity caller)
    {
        _pipe = pipe;
        _server = server;
        _log = log;
        _caller = caller;
        _server.SceneChanged += OnSceneChanged;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        // 连接生命周期只走 debug：旧版 Worker 只记操作事实与状态变更，从不记谁连上来。
        // 记成 Info 就是刷屏 —— 开关一次客户端、跑一次 zentwik status 都留下两条，
        // 日志页一打开满屏「客户端接入/断开」，真正要看的东西被挤出去。
        // debug 仍写进文件供排查，但不进日志页缓冲；同一 pid 短时间反复连会由
        // DiagnosticLog 合并成一行「重复 N 次」，不再是一屏一样的文本。
        _log.Debug($"客户端接入 pid {_caller.ProcessId}");

        var writer = WriteLoopAsync(ct);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var body = await Frames.ReadAsync(_pipe, ct).ConfigureAwait(false);
                if (body is null)
                {
                    break;
                }

                var response = await HandleFrameAsync(body, ct).ConfigureAwait(false);
                if (response is not null)
                {
                    Enqueue(response);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (FrameTruncatedException)
        {
            // 对端在一帧中途消失（关窗口、被强杀、诊断进程直接 Exit）。它是客户端没了，
            // 不是协议被破坏 —— 记 INFO，别让每次正常退出都在日志里留一条 WARN。
            _log.Info($"客户端在帧中途断开（pid {_caller.ProcessId}），丢弃该连接");
        }
        catch (ProtocolException ex)
        {
            _log.Warn($"协议错误，断开连接（pid {_caller.ProcessId}）：{ex.Message}");
        }
        catch (IOException ex)
        {
            _log.Warn($"管道中断（pid {_caller.ProcessId}）：{ex.Message}");
        }
        finally
        {
            StopTelemetry();
            _outbound.Writer.TryComplete();
            try
            {
                await writer.ConfigureAwait(false);
            }
            catch (IOException)
            {
            }

            long dropped = Interlocked.Read(ref _droppedSamples);
            _log.Debug($"客户端断开 pid {_caller.ProcessId}");

            // 丢弃采样是真实问题（客户端跟不上推送），值得用户知道；正常断开不记。
            if (dropped > 0)
            {
                _log.Warn($"客户端 pid {_caller.ProcessId} 会话期间丢弃 {dropped} 帧采样（推送跟不上消费）。");
            }
        }
    }

    private async Task<ResponseEnvelope?> HandleFrameAsync(byte[] body, CancellationToken ct)
    {
        RequestEnvelope? request;
        try
        {
            request = JsonSerializer.Deserialize(body, ZentwikJson.Default.RequestEnvelope);
        }
        catch (JsonException ex)
        {
            _log.Warn($"请求解析失败：{ex.Message}");
            return ResponseEnvelope.Failure(0, string.Empty, ErrorCodes.ProtocolMalformed, ex.Message);
        }

        if (request is null)
        {
            return ResponseEnvelope.Failure(0, string.Empty, ErrorCodes.ProtocolMalformed, "空请求。");
        }

        if (request.V != ProtocolInfo.Version)
        {
            return ResponseEnvelope.Failure(
                request.Id,
                request.Op,
                ErrorCodes.ProtocolVersionMismatch,
                $"客户端 v{request.V}，代理 v{ProtocolInfo.Version}。");
        }

        try
        {
            return await DispatchAsync(request, ct).ConfigureAwait(false);
        }
        catch (CoreException ex)
        {
            return ResponseEnvelope.Failure(request.Id, request.Op, ex.Code, ex.Message);
        }
        catch (JsonException ex)
        {
            return ResponseEnvelope.Failure(request.Id, request.Op, ErrorCodes.PayloadInvalid, ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Error($"命令 {request.Op} 失败：{ex}");
            return ResponseEnvelope.Failure(request.Id, request.Op, ErrorCodes.Internal, ex.Message);
        }
    }

    private async Task<ResponseEnvelope> DispatchAsync(RequestEnvelope request, CancellationToken ct)
    {
        switch (request.Op)
        {
            case Ops.Ping:
                return Ok(request, null);

            case Ops.Status:
                return Ok(request, JsonSerializer.SerializeToElement(BuildStatus(), ZentwikJson.Default.ServiceStatusDto));

            case Ops.CapabilitiesList:
            {
                var capabilities = _server.Capabilities.Get().Select(Mapping.ToDto).ToArray();
                return Ok(request, JsonSerializer.SerializeToElement(capabilities, ZentwikJson.Default.CapabilityDtoArray));
            }

            case Ops.PlansList:
            {
                var plans = _server.Store.Current.Plans.ToArray();
                return Ok(request, JsonSerializer.SerializeToElement(plans, ZentwikJson.Default.PlanArray));
            }

            case Ops.PlansGet:
            {
                var plan = FindPlan(RequirePayload(request, ZentwikJson.Default.IdRequest).Id);
                return Ok(request, JsonSerializer.SerializeToElement(plan, ZentwikJson.Default.Plan));
            }

            case Ops.PlansSave:
                return await SavePlanAsync(request, ct).ConfigureAwait(false);

            case Ops.PlansDelete:
                return await DeletePlanAsync(request, ct).ConfigureAwait(false);

            case Ops.PlansApply:
            {
                var body = RequirePayload(request, ZentwikJson.Default.PlanApplyRequest);
                var outcome = await _server.Plans
                    .ApplyAsync(body.Id, $"plan:{body.Id}", ct, body.AllowRaise)
                    .ConfigureAwait(false);
                return Ok(request, JsonSerializer.SerializeToElement(ToDto(outcome), ZentwikJson.Default.PlanApplyResultDto));
            }

            case Ops.PlansRevert:
            {
                var id = RequirePayload(request, ZentwikJson.Default.IdRequest).Id;
                var targets = await _server.Plans.RevertPlanAsync(id, ct).ConfigureAwait(false);
                var plan = FindPlan(id);
                return Ok(request, JsonSerializer.SerializeToElement(
                    new PlanApplyResultDto(
                        id,
                        "reverted",
                        plan.LastApply?.AppliedAt,
                        plan.LastApply?.PersistsAcrossReboot ?? true,
                        "已回退",
                        [.. targets.Select(ToDto)]),
                    ZentwikJson.Default.PlanApplyResultDto));
            }

            case Ops.ScenesList:
            {
                var scenes = _server.Store.Current.Scenes
                    .OrderByDescending(static scene => scene.Priority)
                    .ThenBy(static scene => scene.Name, StringComparer.Ordinal)
                    .Select(scene => Mapping.ToSummary(scene, _server.Scenes.ActiveSceneId))
                    .ToArray();
                return Ok(request, JsonSerializer.SerializeToElement(scenes, ZentwikJson.Default.SceneSummaryDtoArray));
            }

            case Ops.ScenesGet:
            {
                var scene = FindScene(RequirePayload(request, ZentwikJson.Default.IdRequest).Id);
                return Ok(request, JsonSerializer.SerializeToElement(scene, ZentwikJson.Default.Scene));
            }

            case Ops.ScenesSave:
                return await SaveSceneAsync(request, ct).ConfigureAwait(false);

            case Ops.ScenesDelete:
                return await DeleteSceneAsync(request, ct).ConfigureAwait(false);

            case Ops.ScenesActivate:
            {
                var id = RequirePayload(request, ZentwikJson.Default.IdRequest).Id;
                var activation = await _server.Scenes.ActivateAsync(id, ct).ConfigureAwait(false);
                return Ok(request, JsonSerializer.SerializeToElement(ToDto(activation), ZentwikJson.Default.SceneActivationDto));
            }

            case Ops.ScenesDeactivate:
            {
                var activation = await _server.Scenes.DeactivateAsync(ct).ConfigureAwait(false)
                                 ?? new SceneActivation(string.Empty, false, "没有活动场景。", []);
                return Ok(request, JsonSerializer.SerializeToElement(ToDto(activation), ZentwikJson.Default.SceneActivationDto));
            }

            case Ops.LedgerList:
            {
                var entries = _server.Plans.Entries.ToArray();
                return Ok(request, JsonSerializer.SerializeToElement(entries, ZentwikJson.Default.LedgerEntryArray));
            }

            case Ops.LedgerRelease:
            {
                var target = RequirePayload(request, ZentwikJson.Default.IdRequest).Id;
                var released = await _server.Plans.ReleaseTakeoverAsync(target, ct).ConfigureAwait(false);
                return Ok(request, JsonSerializer.SerializeToElement(released, ZentwikJson.Default.Boolean));
            }

            case Ops.PowerSchemesList:
            {
                var schemes = PowerSchemes().List().Select(ToDto).ToArray();
                return Ok(request, JsonSerializer.SerializeToElement(schemes, ZentwikJson.Default.PowerSchemeDtoArray));
            }

            case Ops.PowerSchemeCreate:
            {
                var payload = RequirePayload(request, ZentwikJson.Default.PowerSchemeCreateRequest);
                var created = PowerSchemes().Create(payload.Template, payload.Name);
                return Ok(request, JsonSerializer.SerializeToElement(ToDto(created), ZentwikJson.Default.PowerSchemeDto));
            }

            case Ops.PowerSchemeActivate:
            {
                var payload = RequirePayload(request, ZentwikJson.Default.PowerSchemeTarget);
                var activated = PowerSchemes().Activate(payload.Guid);
                return Ok(request, JsonSerializer.SerializeToElement(ToDto(activated), ZentwikJson.Default.PowerSchemeDto));
            }

            case Ops.PowerSchemeRename:
            {
                var payload = RequirePayload(request, ZentwikJson.Default.PowerSchemeNameRequest);
                var renamed = PowerSchemes().Rename(payload.Guid, payload.Name);
                return Ok(request, JsonSerializer.SerializeToElement(ToDto(renamed), ZentwikJson.Default.PowerSchemeDto));
            }

            case Ops.PowerSchemeDelete:
            {
                var payload = RequirePayload(request, ZentwikJson.Default.PowerSchemeDeleteRequest);
                var result = PowerSchemes().Delete(payload.Guid, keepBackup: !payload.NoBackup);
                var dto = new PowerSchemeDeleteResultDto(result.Guid, true, result.Backup is null ? null : ToDto(result.Backup));
                return Ok(request, JsonSerializer.SerializeToElement(dto, ZentwikJson.Default.PowerSchemeDeleteResultDto));
            }

            case Ops.PowerSchemeBackup:
            {
                var payload = RequirePayload(request, ZentwikJson.Default.PowerSchemeTarget);
                var backup = PowerSchemes().Backup(payload.Guid);
                return Ok(request, JsonSerializer.SerializeToElement(ToDto(backup), ZentwikJson.Default.PowerSchemeBackupDto));
            }

            case Ops.PowerSchemeBackups:
            {
                var list = PowerSchemes().ListBackups().Select(ToDto).ToArray();
                return Ok(request, JsonSerializer.SerializeToElement(list, ZentwikJson.Default.PowerSchemeBackupDtoArray));
            }

            case Ops.PowerSchemeRestore:
            {
                var payload = RequirePayload(request, ZentwikJson.Default.PowerSchemeRestoreRequest);
                var restored = PowerSchemes().Restore(payload.Backup);
                var dto = new PowerSchemeRestoreResultDto(
                    ToDto(restored.Scheme),
                    restored.Applied,
                    restored.Failed,
                    restored.Failures.ToArray(),
                    restored.SourceVisible);
                return Ok(request, JsonSerializer.SerializeToElement(dto, ZentwikJson.Default.PowerSchemeRestoreResultDto));
            }

            case Ops.PowerPolicyRead:
                return Ok(request, JsonSerializer.SerializeToElement(
                    RequirePowerPolicy().Read(),
                    ZentwikJson.Default.PowerPolicyDto));

            case Ops.PowerPolicyApply:
            {
                var body = RequirePayload(request, ZentwikJson.Default.PowerPolicyApplyRequest);
                var result = RequirePowerPolicy().Apply(body);
                return Ok(request, JsonSerializer.SerializeToElement(result, ZentwikJson.Default.PowerPolicyApplyDto));
            }

            case Ops.ScenesEnabledSet:
                return await SetScenesEnabledAsync(request, ct).ConfigureAwait(false);

            case Ops.SettingsGet:
                return Ok(request, JsonSerializer.SerializeToElement(
                    Mapping.ToDto(_server.Store.Current.Settings),
                    ZentwikJson.Default.SettingsDto));

            case Ops.SettingsSet:
                return await ApplySettingsAsync(request, ct).ConfigureAwait(false);

            case Ops.ProcessApply:
            {
                var body = RequirePayload(request, ZentwikJson.Default.ProcessApplyRequest);
                var applied = await _server.Plans.ApplyProcessOnceAsync(body, ct).ConfigureAwait(false);
                return Ok(request, JsonSerializer.SerializeToElement(applied, ZentwikJson.Default.ProcessApplyResultDto));
            }

            case Ops.CoWrite:
            {
                var body = RequirePayload(request, ZentwikJson.Default.CoWriteRequest);
                var result = await _server.Plans.WriteCoOnceAsync(body, ct).ConfigureAwait(false);
                return Ok(request, JsonSerializer.SerializeToElement(result, ZentwikJson.Default.CoWriteResultDto));
            }

            case Ops.FMaxWrite:
            {
                var body = RequirePayload(request, ZentwikJson.Default.FMaxWriteRequest);
                var result = await _server.Plans.WriteFMaxOnceAsync(body.Mhz, ct).ConfigureAwait(false);
                return Ok(request, JsonSerializer.SerializeToElement(result, ZentwikJson.Default.FMaxWriteResultDto));
            }

            case Ops.IntelWrite:
            {
                var body = RequirePayload(request, ZentwikJson.Default.IntelWriteRequest);
                var result = await _server.Plans.WriteIntelOnceAsync(body, ct).ConfigureAwait(false);
                return Ok(request, JsonSerializer.SerializeToElement(result, ZentwikJson.Default.IntelWriteResultDto));
            }

            case Ops.OcProbe:
            {
                // 不缓存：BIOS 里开关 OC 后能力位会变，每次问硬件。
                OcProbeDto ocDto;
                if (_server.Tuning is not IAmdOcProvider ocProvider)
                {
                    ocDto = new OcProbeDto(false, 0, "当前调校通道不支持运行时 OC。");
                }
                else if (ocProvider.TryProbeOc(out var rawCaps, out var ocError))
                {
                    var caps = (OcCapability)rawCaps;
                    var items = new List<string>();
                    if (caps.HasFlag(OcCapability.PboAvailable)) items.Add("PBO");
                    if (caps.HasFlag(OcCapability.PowerLimitsAvailable)) items.Add("功耗墙");
                    if (caps.HasFlag(OcCapability.GfxOverclockingAvailable)) items.Add("核显超频");

                    // OverclockingEnabled=0 是固件给出的「运行时不允许超频」，
                    // 与 Curve Shaper 返回 0xFD 是同一个根因（BIOS/APCB 门控），必须在提示里说清。
                    ocDto = new OcProbeDto(
                        caps.HasFlag(OcCapability.OverclockingEnabled),
                        rawCaps,
                        caps.HasFlag(OcCapability.OverclockingEnabled)
                            ? $"SMU 报告运行时允许超频（0x{rawCaps:X}）{(items.Count == 0 ? string.Empty : "：" + string.Join(" / ", items))}。"
                            : $"SMU 能力位 0x{rawCaps:X}，OverclockingEnabled=0：运行时 OC 被固件关闭，需在 BIOS 中启用{(items.Count == 0 ? string.Empty : $"（仍报告 {string.Join(" / ", items)}）")}。");
                }
                else
                {
                    ocDto = new OcProbeDto(false, 0, ocError ?? "OC 能力探测失败。");
                }

                return Ok(request, JsonSerializer.SerializeToElement(ocDto, ZentwikJson.Default.OcProbeDto));
            }

            case Ops.OcWrite:
            {
                var body = RequirePayload(request, ZentwikJson.Default.OcWriteRequest);
                var result = await _server.Plans.WriteOcOnceAsync(body, ct).ConfigureAwait(false);
                return Ok(request, JsonSerializer.SerializeToElement(result, ZentwikJson.Default.OcWriteResultDto));
            }

            case Ops.ProcessList:
            {
                // 载荷可选：不传就只查账本内的 PID，不把「没选中任何行」当成请求错误。
                var selection = request.Payload is { } element
                    ? element.Deserialize(ZentwikJson.Default.ProcessListRequest)
                    : null;

                var rows = _server.Processes?.List(selection?.SelectedPid) ?? [];
                var dtos = rows
                    .Select(static row => new ProcessEntryDto(
                        row.Pid,
                        row.Name,
                        row.Path,
                        row.Priority,
                        row.Affinity,
                        row.CpuSets,
                        row.CpuPercent,
                        row.Rule,
                        row.StartTicks))
                    .ToArray();

                return Ok(request, JsonSerializer.SerializeToElement(dtos, ZentwikJson.Default.ProcessEntryDtoArray));
            }

            case Ops.TuningRead:
            {
                var snapshot = ReadTuning();
                return Ok(request, JsonSerializer.SerializeToElement(snapshot, ZentwikJson.Default.TuningSnapshotDto));
            }

            case Ops.IntelTuningRead:
            {
                var snapshot = ReadIntelTuning();
                return Ok(request, JsonSerializer.SerializeToElement(snapshot, ZentwikJson.Default.IntelTuningSnapshotDto));
            }

            case Ops.PowerLimitRead:
            {
                RequirePowerLimits();
                var state = ReadPowerLimits(PowerLimits());
                return Ok(request, JsonSerializer.SerializeToElement(state, ZentwikJson.Default.PowerLimitStateDto));
            }

            case Ops.CurveShaperProbe:
            {
                if (_curveShaper is { } cachedCs)
                {
                    return Ok(request, JsonSerializer.SerializeToElement(cachedCs, ZentwikJson.Default.CurveShaperDto));
                }

                CurveShaperDto csDto;
                if (_server.Tuning is not ICurveShaperProvider csProvider)
                {
                    csDto = new CurveShaperDto(false, null, "当前调校通道不支持 Curve Shaper。");
                }
                else if (csProvider.TryProbeCurveShaper(out var csValues, out var csError))
                {
                    csDto = new CurveShaperDto(true, [.. csValues.Values], null);
                }
                else
                {
                    csDto = new CurveShaperDto(false, null, csError);
                }

                _curveShaper = csDto;
                return Ok(request, JsonSerializer.SerializeToElement(csDto, ZentwikJson.Default.CurveShaperDto));
            }

            case Ops.FMaxRange:
            {
                if (_fmaxRange is { } cached)
                {
                    return Ok(request, JsonSerializer.SerializeToElement(cached, ZentwikJson.Default.FMaxRangeDto));
                }

                FMaxRangeDto dto;
                if (_server.Tuning is not IFMaxTuningProvider fmax)
                {
                    dto = new FMaxRangeDto(false, null, null, null, "当前调校通道不支持 FMax。");
                }
                else if (fmax.TryProbeRange(out var range, out var probeError))
                {
                    dto = new FMaxRangeDto(true, range.FloorMhz, range.CeilingMhz, range.CurrentMhz, null);
                }
                else
                {
                    dto = new FMaxRangeDto(false, null, null, null, probeError);
                }

                _fmaxRange = dto;
                return Ok(request, JsonSerializer.SerializeToElement(dto, ZentwikJson.Default.FMaxRangeDto));
            }

            case Ops.PowerLimitBaseline:
            {
                RequirePowerLimits();
                var body = RequirePayload(request, ZentwikJson.Default.PowerLimitBaselineRequest);

                if (body.TdcAmps is int tdcBaseline && tdcBaseline is < PowerLimitBounds.MinAmps or > PowerLimitBounds.MaxAmps)
                {
                    throw new CoreException(
                        ErrorCodes.PowerLimitInvalid,
                        $"TDC 基线 {tdcBaseline} A 超出 [{PowerLimitBounds.MinAmps}, {PowerLimitBounds.MaxAmps}]。");
                }

                if (body.EdcAmps is int edcBaseline && edcBaseline is < PowerLimitBounds.MinAmps or > PowerLimitBounds.MaxAmps)
                {
                    throw new CoreException(
                        ErrorCodes.PowerLimitInvalid,
                        $"EDC 基线 {edcBaseline} A 超出 [{PowerLimitBounds.MinAmps}, {PowerLimitBounds.MaxAmps}]。");
                }

                await _server.Plans.DeclarePowerBaselineAsync(body.TdcAmps, body.EdcAmps, ct).ConfigureAwait(false);
                var state = ReadPowerLimits(PowerLimits());
                return Ok(request, JsonSerializer.SerializeToElement(state, ZentwikJson.Default.PowerLimitStateDto));
            }

            case Ops.PowerLimitApply:
            {
                RequirePowerLimits();
                var body = RequirePayload(request, ZentwikJson.Default.PowerLimitApplyRequest);
                var limits = new PowerLimitRequest(body.FastWatts, body.SlowWatts, body.TdcAmps, body.EdcAmps);

                if (PowerLimitBounds.Validate(limits) is { } invalid)
                {
                    throw new CoreException(ErrorCodes.PowerLimitInvalid, invalid);
                }

                // 拉高 TDC/EDC 必须显式确认：整条请求拒绝，不是只跳过某一项。
                var raise = _server.Plans.CheckPowerLimitRaise(limits);
                if (!raise.Allowed && !body.AllowRaise)
                {
                    throw new CoreException(
                        ErrorCodes.PowerLimitRaiseConfirm,
                        raise.Reason ?? "拉高电流墙需要显式确认。");
                }

                var provider = PowerLimits();
                var applied = provider.ApplyPowerLimits(limits);
                if (applied.RejectedReason is { } reason)
                {
                    var (availability, _) = provider.ProbePowerLimit();
                    throw new CoreException(
                        availability == HardwareAvailability.NotSupported
                            ? ErrorCodes.PowerLimitUnsupported
                            : ErrorCodes.PowerLimitRejected,
                        reason);
                }

                var dto = new PowerLimitApplyDto(
                    [.. applied.Items.Select(static item => new PowerLimitWriteDto(
                        item.Item,
                        item.Requested,
                        item.Actual,
                        item.State switch
                        {
                            PowerLimitWriteState.Applied => "applied",
                            PowerLimitWriteState.Diverged => "diverged",
                            PowerLimitWriteState.Accepted => "accepted",
                            _ => "rejected",
                        },
                        item.Detail))],
                    applied.Before?.FastWatts,
                    applied.Before?.SlowWatts,
                    applied.After?.FastWatts,
                    applied.After?.SlowWatts,
                    null,
                    applied.Simulated,
                    PowerLimitReadBack.DescribeFirmwareScaling(applied.Items));

                return Ok(request, JsonSerializer.SerializeToElement(dto, ZentwikJson.Default.PowerLimitApplyDto));
            }

            case Ops.TuningReset:
            {
                var result = await _server.Plans.ResetTuningAsync(ct).ConfigureAwait(false);
                return Ok(request, JsonSerializer.SerializeToElement(result, ZentwikJson.Default.ResetTuningResultDto));
            }

            case Ops.StateReset:
            {
                await _server.Plans.ResetStateAsync(ct).ConfigureAwait(false);
                return Ok(request, JsonSerializer.SerializeToElement(true, ZentwikJson.Default.Boolean));
            }

            case Ops.DiagnosticsDoctor:
                return Ok(request, JsonSerializer.SerializeToElement(_server.Doctor.Build(), ZentwikJson.Default.DoctorDto));

            case Ops.DiagnosticsLog:
            {
                var body = RequirePayload(request, ZentwikJson.Default.LogRequest);
                var entries = _server.Log.Recent(body.Limit, body.Level).ToArray();
                return Ok(request, JsonSerializer.SerializeToElement(entries, ZentwikJson.Default.LogEntryDtoArray));
            }

            case Ops.DiagnosticsLogExport:
            {
                var body = RequirePayload(request, ZentwikJson.Default.LogExportRequest);
                var path = string.IsNullOrWhiteSpace(body.Path) ? DefaultLogExportPath() : body.Path;
                if (!Path.IsPathFullyQualified(path))
                {
                    throw new CoreException(ErrorCodes.PayloadInvalid, "导出路径必须是绝对路径。");
                }

                var (lines, bytes) = _server.Log.Export(path, body.Level, body.Limit);
                _log.Info($"日志已导出到 {path}（{lines} 行，{bytes} 字节）。");
                return Ok(request, JsonSerializer.SerializeToElement(
                    new LogExportResultDto(path, lines, bytes),
                    ZentwikJson.Default.LogExportResultDto));
            }

            case Ops.MasksList:
                return Ok(request, JsonSerializer.SerializeToElement(
                    Mapping.ToDto(_server.Masks.All),
                    ZentwikJson.Default.CpuMaskDtoArray));

            case Ops.MasksSave:
            {
                var body = RequirePayload(request, ZentwikJson.Default.CpuMaskSaveRequest);
                var saved = await _server.Masks.UpsertAsync(body.Id, body.Name, body.Mask, body.Type, ct).ConfigureAwait(false);
                return Ok(request, JsonSerializer.SerializeToElement(
                    Mapping.ToDto(saved),
                    ZentwikJson.Default.CpuMaskDtoArray));
            }

            case Ops.MasksDelete:
            {
                var id = RequirePayload(request, ZentwikJson.Default.IdRequest).Id;
                var remaining = await _server.Masks.DeleteAsync(id, ct).ConfigureAwait(false);
                return Ok(request, JsonSerializer.SerializeToElement(
                    Mapping.ToDto(remaining),
                    ZentwikJson.Default.CpuMaskDtoArray));
            }

            case Ops.BootGuardStatus:
                return Ok(request, JsonSerializer.SerializeToElement(BootGuardDto(), ZentwikJson.Default.BootGuardStatusDto));

            case Ops.TuningApplySaved:
            {
                // 用户显式点「应用」：绕过「启动时自动应用调校」开关，成功后护栏计数清零。
                var settings = _server.Store.Current.Settings with { AutoApplyTuning = true };
                await _server.StartupTuning.ApplyAsync(settings, ct).ConfigureAwait(false);
                return Ok(request, JsonSerializer.SerializeToElement(BootGuardDto(), ZentwikJson.Default.BootGuardStatusDto));
            }

            case Ops.LegacyImport:
            {
                var body = RequirePayload(request, ZentwikJson.Default.LegacyImportRequest);
                var result = await _server.LegacyImport.RunAsync(body.Directory, body.DryRun, ct).ConfigureAwait(false);
                return Ok(request, JsonSerializer.SerializeToElement(result, ZentwikJson.Default.LegacyImportResultDto));
            }

            case Ops.TelemetrySubscribe:
                return StartTelemetry(request);

            case Ops.TelemetryUnsubscribe:
                StopTelemetry();
                return Ok(request, null);

            default:
                return ResponseEnvelope.Failure(
                    request.Id,
                    request.Op,
                    ErrorCodes.UnknownOperation,
                    $"未知命令：{request.Op}");
        }
    }

    private async Task<ResponseEnvelope> SavePlanAsync(RequestEnvelope request, CancellationToken ct)
    {
        var incoming = RequirePayload(request, ZentwikJson.Default.Plan);
        ValidatePlan(incoming);

        var existing = _server.Store.Current.Plans.FirstOrDefault(plan =>
            string.Equals(plan.Id, incoming.Id, StringComparison.Ordinal));

        var now = DateTimeOffset.Now;
        var saved = existing is null
            ? incoming with { Revision = 1, CreatedAt = now, UpdatedAt = now, LastApply = null }
            : incoming with
            {
                Revision = existing.Revision + 1,
                CreatedAt = existing.CreatedAt,
                UpdatedAt = now,
                LastApply = existing.LastApply,
            };

        await _server.Store.UpdateAsync(
            document => document with
            {
                Plans = existing is null
                    ? [.. document.Plans, saved]
                    : document.Plans.Select(plan => plan.Id == saved.Id ? saved : plan).ToArray(),
            },
            ct).ConfigureAwait(false);

        _server.Watcher.NotifyConfigChanged();
        await _server.Scenes.ReapplyIfActiveAsync(saved.Id, ct).ConfigureAwait(false);
        _log.Info($"方案已保存：{saved.Id} rev {saved.Revision}");
        return Ok(request, JsonSerializer.SerializeToElement(saved, ZentwikJson.Default.Plan));
    }

    private async Task<ResponseEnvelope> DeletePlanAsync(RequestEnvelope request, CancellationToken ct)
    {
        var id = RequirePayload(request, ZentwikJson.Default.IdRequest).Id;
        var plan = FindPlan(id);

        var usedBy = _server.Store.Current.Scenes
            .Where(scene => scene.Actions.Any(action => string.Equals(action.PlanId, id, StringComparison.Ordinal)))
            .Select(static scene => scene.Id)
            .ToArray();

        if (usedBy.Length > 0)
        {
            throw new CoreException(ErrorCodes.PlanInvalid, $"方案被场景引用：{string.Join(",", usedBy)}。");
        }

        // 账本仍持有该方案的写入时，删除会让条目失去回退依据，必须先回退。
        var held = _server.Plans.Ledger.Entries
            .Where(entry => string.Equals(entry.PlanId, id, StringComparison.Ordinal) && AppliedState.IsHeld(entry))
            .Select(static entry => entry.Target)
            .ToArray();

        if (held.Length > 0)
        {
            throw new CoreException(ErrorCodes.PlanInvalid, $"方案仍持有目标写入：{string.Join(",", held)}，请先回退。");
        }

        await _server.Store.UpdateAsync(
            document => document with
            {
                Plans = document.Plans.Where(candidate => candidate.Id != plan.Id).ToArray(),
            },
            ct).ConfigureAwait(false);

        _server.Watcher.NotifyConfigChanged();
        _log.Info($"方案已删除：{plan.Id}");
        return Ok(request, JsonSerializer.SerializeToElement(true, ZentwikJson.Default.Boolean));
    }

    private async Task<ResponseEnvelope> SaveSceneAsync(RequestEnvelope request, CancellationToken ct)
    {
        var incoming = RequirePayload(request, ZentwikJson.Default.Scene);
        ValidateScene(incoming);

        var existing = _server.Store.Current.Scenes.FirstOrDefault(scene =>
            string.Equals(scene.Id, incoming.Id, StringComparison.Ordinal));

        var saved = existing is null
            ? incoming
            : incoming with { LastActivatedAt = existing.LastActivatedAt, LastOutcome = existing.LastOutcome };

        await _server.Store.UpdateAsync(
            document => document with
            {
                Scenes = existing is null
                    ? [.. document.Scenes, saved]
                    : document.Scenes.Select(scene => scene.Id == saved.Id ? saved : scene).ToArray(),
            },
            ct).ConfigureAwait(false);

        _server.Watcher.NotifyConfigChanged();
        _log.Info($"场景已保存：{saved.Id}");
        return Ok(request, JsonSerializer.SerializeToElement(saved, ZentwikJson.Default.Scene));
    }

    private async Task<ResponseEnvelope> DeleteSceneAsync(RequestEnvelope request, CancellationToken ct)
    {
        var id = RequirePayload(request, ZentwikJson.Default.IdRequest).Id;
        var scene = FindScene(id);

        if (string.Equals(_server.Scenes.ActiveSceneId, id, StringComparison.Ordinal))
        {
            await _server.Scenes.DeactivateAsync(ct).ConfigureAwait(false);
        }

        await _server.Store.UpdateAsync(
            document => document with
            {
                Scenes = document.Scenes.Where(candidate => candidate.Id != scene.Id).ToArray(),
            },
            ct).ConfigureAwait(false);

        _server.Watcher.NotifyConfigChanged();
        _log.Info($"场景已删除：{scene.Id}");
        return Ok(request, JsonSerializer.SerializeToElement(true, ZentwikJson.Default.Boolean));
    }

    private async Task<ResponseEnvelope> ApplySettingsAsync(RequestEnvelope request, CancellationToken ct)
    {
        var patch = RequirePayload(request, ZentwikJson.Default.SettingsPatch);
        var current = _server.Store.Current.Settings;

        if (!UserSettingsRules.TryApply(current, patch.Language, patch.Theme, patch.Accent, patch.UiScale, out var updated, out var error, patch.MonitorIntervalMs, patch.SensorIntervalMs))
        {
            throw new CoreException(ErrorCodes.PayloadInvalid, error ?? "设置非法。");
        }

        if (!UserSettingsRules.TryApplyBehavior(
                updated,
                patch.Startup,
                patch.CloseBehavior,
                patch.AutoApplyTuning,
                patch.SmartAntiBrick,
                patch.SmartHibernateAware,
                patch.WatchProcesses,
                patch.PowerLimitsEnabled,
                patch.ErrorBubble,
                patch.NotifyOnTraySuccess,
                patch.ShowHintText,
                out updated,
                out error,
                patch.ToastDurationSeconds,
                patch.ScenesEnabled))
        {
            throw new CoreException(ErrorCodes.PayloadInvalid, error ?? "设置非法。");
        }

        var saved = await _server.Store.UpdateSettingsAsync(updated, ct).ConfigureAwait(false);
        var effective = saved?.Settings ?? updated;

        // 走设置接口关掉场景时，已生效的那一个必须同样退掉，否则两条入口的行为不一致。
        if (patch.ScenesEnabled is false)
        {
            await _server.Scenes.DeactivateAsync(ct).ConfigureAwait(false);
        }
        _log.Info(
            $"设置已更新：语言={effective.Language} 主题={effective.Theme} 强调色={effective.Accent} 缩放={effective.UiScale} "
            + $"推送={effective.MonitorIntervalMs}ms 传感器={effective.SensorIntervalMs}ms "
            + $"自启={effective.Startup} 关闭={effective.CloseBehavior} 开机调校={effective.AutoApplyTuning}");

        return Ok(request, JsonSerializer.SerializeToElement(Mapping.ToDto(effective), ZentwikJson.Default.SettingsDto));
    }

    /// <summary>
    /// 场景总开关。关闭时立即把已生效的场景退掉：只改一个布尔值而不回退，
    /// 机器会停在场景压上去的那套值上，用户关掉开关却看不到任何变化。
    /// </summary>
    private async Task<ResponseEnvelope> SetScenesEnabledAsync(RequestEnvelope request, CancellationToken ct)
    {
        var body = RequirePayload(request, ZentwikJson.Default.ScenesEnabledRequest);

        if (!UserSettingsRules.TryApplyBehavior(
                _server.Store.Current.Settings,
                startup: null,
                closeBehavior: null,
                autoApplyTuning: null,
                smartAntiBrick: null,
                smartHibernateAware: null,
                watchProcesses: null,
                powerLimitsEnabled: null,
                errorBubble: null,
                notifyOnTraySuccess: null,
                showHintText: null,
                out var updated,
                out var error,
                scenesEnabled: body.Enabled))
        {
            throw new CoreException(ErrorCodes.PayloadInvalid, error ?? "设置非法。");
        }

        await _server.Store.UpdateSettingsAsync(updated, ct).ConfigureAwait(false);

        if (!body.Enabled)
        {
            await _server.Scenes.DeactivateAsync(ct).ConfigureAwait(false);
        }

        _log.Info($"场景总开关：{(body.Enabled ? "开启" : "关闭")}");
        return Ok(request, JsonSerializer.SerializeToElement(body.Enabled, ZentwikJson.Default.Boolean));
    }

    private PowerPolicyService RequirePowerPolicy() =>
        _server.PowerPolicy
        ?? throw new CoreException(ErrorCodes.HardwareUnavailable, "电源策略服务未装配。");

    private string DefaultLogExportPath() =>
        Path.Combine(_server.Log.DirectoryPath, "exports", $"zentwik-{DateTime.Now:yyyyMMdd-HHmmss}.log");

    private BootGuardStatusDto BootGuardDto()
    {
        var status = _server.BootGuard.Read();
        var settings = _server.Store.Current.Settings;
        var last = _server.StartupTuning.LastOutcome;
        return new BootGuardStatusDto(
            status.Failures,
            status.MaxFailures,
            status.Blocked,
            status.LastAttemptAt,
            status.BlockedAt,
            settings.AutoApplyTuning,
            settings.SmartAntiBrick,
            last?.Executed ?? false,
            last?.Reason,
            last?.Plans ?? []);
    }

    private ResponseEnvelope StartTelemetry(RequestEnvelope request)
    {
        // 没在请求里指定的间隔取用户设置：这是「多久读一次」的唯一持久化入口。
        var settings = _server.Store.Current.Settings;
        var interval = Math.Clamp(
            settings.MonitorIntervalMs,
            UserSettingsRules.MinMonitorIntervalMs,
            UserSettingsRules.MaxMonitorIntervalMs);
        var sensorInterval = ClampSensorInterval(settings.SensorIntervalMs);

        if (request.Payload is { } payload)
        {
            try
            {
                var subscription = payload.Deserialize(ZentwikJson.Default.SubscriptionRequest);
                if (subscription is not null)
                {
                    // 0 表示「未指定」，回落设置值：客户端不传时不应把间隔压到下限。
                    if (subscription.IntervalMs > 0)
                    {
                        interval = Math.Clamp(
                            subscription.IntervalMs,
                            UserSettingsRules.MinMonitorIntervalMs,
                            UserSettingsRules.MaxMonitorIntervalMs);
                    }

                    if (subscription.SensorIntervalMs is { } requested)
                    {
                        sensorInterval = ClampSensorInterval(requested);
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        StopTelemetry();

        var cts = new CancellationTokenSource();
        _telemetryCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await _server.Hub.RunSubscriptionAsync(
                    interval,
                    sensorInterval,
                    sample =>
                    {
                        if (Volatile.Read(ref _backlog) > BacklogThreshold)
                        {
                            Interlocked.Increment(ref _droppedSamples);
                            return true;
                        }

                        var dto = ToDto(sample);

                        Enqueue(ResponseEnvelope.Event(
                            Events.TelemetrySample,
                            JsonSerializer.SerializeToElement(dto, ZentwikJson.Default.TelemetryDto)));
                        return true;
                    },
                    cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _log.Error($"遥测推流结束：{ex}");
            }
        }, CancellationToken.None);

        return Ok(request, JsonSerializer.SerializeToElement(new SubscriptionAck(interval, sensorInterval), ZentwikJson.Default.SubscriptionAck));
    }

    /// <summary>按上下限夹取，避免请求值把硬件读取频率抬到失控。</summary>
    private static int ClampSensorInterval(int value) =>
        Math.Clamp(value, UserSettingsRules.MinSensorIntervalMs, UserSettingsRules.MaxSensorIntervalMs);

    private void StopTelemetry()
    {
        var cts = Interlocked.Exchange(ref _telemetryCts, null);
        if (cts is null)
        {
            return;
        }

        cts.Cancel();
        cts.Dispose();
    }

    /// <summary>历史是采样期间积累的环形缓冲快照：无订阅时为空，这正是「不常驻采样」的取舍。</summary>
    private static TelemetryDto ToDto(TelemetrySample sample) => new(
        sample.Timestamp,
        sample.CpuTotalPercent,
        sample.MemoryTotalBytes,
        sample.MemoryAvailableBytes,
        sample.ProcessCount,
        sample.ProcessorCount,
        sample.TemperatureCelsius,
        sample.PackagePowerWatts,
        sample.SensorDetail,
        sample.CoreClocks?.Select(static clock => new TelemetryCoreClockDto(
            clock.Ccd,
            clock.Core,
            Math.Round(clock.Megahertz))).ToArray(),
        sample.ProcessorUtilization?.ToArray());

    private TuningSnapshotDto ReadTuning()
    {
        var status = _server.Tuning.Query();
        var readable = _server.Tuning.TryReadOffsets(out var offsets, out var readError);
        // 逐核带上 CCD 归属：界面按 CCD 分组显示，缺失时留 null 由界面兜底。
        var topology = _server.Tuning as ICpuCcdTopologyProvider;
        var cores = readable
            ? offsets
                .Select(offset => new CoreOffsetDto(
                    offset.Core,
                    offset.Offset,
                    topology is not null && topology.TryGetCoreCcd(offset.Core, out var ccd) ? ccd : null))
                .ToArray()
            : [];

        var availability = status.Availability switch
        {
            HardwareAvailability.Available => readable ? "available" : "rejected",
            HardwareAvailability.NotSupported => "notSupported",
            HardwareAvailability.DriverUnavailable => "driverUnavailable",
            HardwareAvailability.ModuleMissing => "moduleMissing",
            HardwareAvailability.PrivilegeMissing => "privilegeMissing",
            HardwareAvailability.Rejected => "rejected",
            _ => "probeFailed",
        };

        // FMax 用纯 0x6E 读，不依赖会写哨兵值的窗口探测。
        int? fmaxMhz = _server.Tuning is IFMaxTuningProvider fmax && fmax.TryReadFMax(out var currentFMax, out _)
            ? currentFMax
            : null;

        return new TuningSnapshotDto(
            availability,
            readError ?? status.Detail,
            status.Vendor,
            status.Platform,
            status.PersistsAcrossReboot,
            status.Simulated,
            cores,
            fmaxMhz);
    }

    private IntelTuningSnapshotDto ReadIntelTuning()
    {
        var status = _server.Intel.Query();
        var readable = _server.Intel.TryRead(out var state, out var readError);

        var availability = status.Availability switch
        {
            HardwareAvailability.Available => readable ? "available" : "rejected",
            HardwareAvailability.NotSupported => "notSupported",
            HardwareAvailability.DriverUnavailable => "driverUnavailable",
            HardwareAvailability.ModuleMissing => "moduleMissing",
            HardwareAvailability.PrivilegeMissing => "privilegeMissing",
            HardwareAvailability.Rejected => "rejected",
            _ => "probeFailed",
        };

        return new IntelTuningSnapshotDto(
            availability,
            readError ?? status.Detail,
            status.Vendor,
            status.Platform,
            status.PersistsAcrossReboot,
            status.Simulated,
            readable ? state.VoltageOffsetMillivolts : null,
            readable ? state.TurboRatio1Core : null,
            readable ? state.TurboRatio8Cores : null);
    }

    private ServiceStatusDto BuildStatus() => new(
        Version: typeof(ServiceServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
        ProtocolVersion: ProtocolInfo.Version,
        MachineName: _server.System.MachineName,
        Elevated: _server.System.IsElevated,
        RunningAsService: _server.Options.RunAsService,
        Simulated: _server.Options.UseFake,
        ProcessorCount: _server.System.ProcessorCount,
        PhysicalCoreCount: _server.System.PhysicalCoreCount,
        ProcessorGroups: _server.System.ProcessorGroups,
        StartedAt: _server.StartedAt,
        UptimeSeconds: (long)(DateTimeOffset.UtcNow - _server.StartedAt.ToUniversalTime()).TotalSeconds,
        DataDirectory: _server.Options.DataDirectory,
        ActiveSceneId: _server.Scenes.ActiveSceneId,
        PlanCount: _server.Store.Current.Plans.Count,
        SceneCount: _server.Store.Current.Scenes.Count,
        LedgerEntryCount: _server.Store.Current.Ledger.Count);

    private Plan FindPlan(string id) =>
        _server.Store.Current.Plans.FirstOrDefault(plan => string.Equals(plan.Id, id, StringComparison.Ordinal))
        ?? throw new CoreException(ErrorCodes.PlanNotFound, $"方案 {id} 不存在。");

    private Scene FindScene(string id) =>
        _server.Store.Current.Scenes.FirstOrDefault(scene => string.Equals(scene.Id, id, StringComparison.Ordinal))
        ?? throw new CoreException(ErrorCodes.SceneNotFound, $"场景 {id} 不存在。");

    private static void ValidatePlan(Plan plan)
    {
        if (string.IsNullOrWhiteSpace(plan.Id))
        {
            throw new CoreException(ErrorCodes.PlanInvalid, "方案 ID 不能为空。");
        }

        if (string.IsNullOrWhiteSpace(plan.Name))
        {
            throw new CoreException(ErrorCodes.PlanInvalid, "方案名称不能为空。");
        }

        switch (plan)
        {
            case CpuTuningPlan cpu:
            {
                var duplicated = cpu.Cores
                    .GroupBy(static core => core.CoreIndex)
                    .FirstOrDefault(static group => group.Count() > 1);
                if (duplicated is not null)
                {
                    throw new CoreException(ErrorCodes.PlanInvalid, $"核 {duplicated.Key} 重复配置。");
                }

                if (cpu.DefaultOffset is { } defaultCo && !CurveOptimizerBounds.IsWithinL2(defaultCo))
                {
                    throw new CoreException(ErrorCodes.PlanInvalid, $"默认 CO 值的 {CurveOptimizerBounds.FormatL2Rejection(defaultCo)}");
                }

                if (cpu.CcdOffsets is not null)
                {
                    foreach (var pair in cpu.CcdOffsets)
                    {
                        if (pair.Key < 0)
                        {
                            throw new CoreException(ErrorCodes.PlanInvalid, $"CCD 编号 {pair.Key} 不能为负数。");
                        }

                        if (!CurveOptimizerBounds.IsWithinL2(pair.Value))
                        {
                            throw new CoreException(ErrorCodes.PlanInvalid, $"CCD {pair.Key} 的 {CurveOptimizerBounds.FormatL2Rejection(pair.Value)}");
                        }
                    }
                }

                foreach (var core in cpu.Cores)
                {
                    if (core.Auto && core.Offset is not null)
                    {
                        throw new CoreException(ErrorCodes.PlanInvalid, $"核 {core.CoreIndex} 不能同时设置 CO 偏移值与 auto。");
                    }

                    if (core.Offset is { } offset && !CurveOptimizerBounds.IsWithinL2(offset))
                    {
                        throw new CoreException(ErrorCodes.PlanInvalid, $"核 {core.CoreIndex} 的 {CurveOptimizerBounds.FormatL2Rejection(offset)}");
                    }
                }

                if (cpu.CurveShaper is { } cs)
                {
                    if (cs.Values.Count != CurveShaperConfig.ValueCount)
                    {
                        throw new CoreException(
                            ErrorCodes.PlanInvalid,
                            $"Curve Shaper 需要 {CurveShaperConfig.ValueCount} 个值（5 频段 × 3 温段），收到 {cs.Values.Count} 个。");
                    }

                    for (var index = 0; index < cs.Values.Count; index++)
                    {
                        if (!CurveOptimizerBounds.IsWithinL2(cs.Values[index]))
                        {
                            throw new CoreException(
                                ErrorCodes.PlanInvalid,
                                $"Curve Shaper 第 {index + 1} 项的 {CurveOptimizerBounds.FormatL2Rejection(cs.Values[index])}");
                        }
                    }

                    // CO 与 CS 是两种互斥的调校方式：同一方案里同时配置，应用时必然互相覆盖。
                    if (cpu.DefaultOffset is not null || cpu.CcdOffsets is { Count: > 0 } || cpu.Cores.Count > 0)
                    {
                        throw new CoreException(
                            ErrorCodes.PlanInvalid,
                            "同一方案不能同时配置 Curve Optimizer 与 Curve Shaper，请二选一。");
                    }
                }

                // FMax 是用户指定的绝对频率：只拒绝非正值，正数一律放行（不替固件猜上限），
                // 写入结果由 0x6E 回读给出。
                if (cpu.FMaxLimitMhz is { } fmaxMhz && fmaxMhz <= 0)
                {
                    throw new CoreException(ErrorCodes.PlanInvalid, $"FMax 必须是正整数（MHz），收到 {fmaxMhz}。");
                }

                if (cpu.IntelVoltageOffsetMillivolts is { } mv && !IntelVoltageOffsetBounds.IsWithinRange(mv))
                {
                    throw new CoreException(ErrorCodes.PlanInvalid, IntelVoltageOffsetBounds.FormatRejection(mv));
                }

                // 功耗墙只校验取值范围；模块是否启用、平台是否支持延后到应用时按 Skipped 处理，
                // 否则模块停用时用户连方案都保存不了。
                if (cpu.PowerLimits is { } limits && PowerLimitBounds.Validate(limits) is { } invalidLimits)
                {
                    throw new CoreException(ErrorCodes.PlanInvalid, invalidLimits);
                }

                break;
            }

            case PowerPlan power:
            {
                foreach (var setting in power.Settings)
                {
                    if (!Guid.TryParse(setting.SettingId, out _))
                    {
                        throw new CoreException(ErrorCodes.PlanInvalid, $"设置项 {setting.SettingId} 不是 GUID。");
                    }

                    if (setting.SubGroupId is not null && !Guid.TryParse(setting.SubGroupId, out _))
                    {
                        throw new CoreException(ErrorCodes.PlanInvalid, $"子组 {setting.SubGroupId} 不是 GUID。");
                    }
                }

                break;
            }

            case SchedulingPlan scheduling:
            {
                foreach (var rule in scheduling.Rules)
                {
                    if (string.IsNullOrWhiteSpace(rule.ProcessMatch))
                    {
                        throw new CoreException(ErrorCodes.PlanInvalid, "调度规则缺少进程名。");
                    }

                    if (rule.CpuSets is not null && !CpuSetSpec.TryParse(rule.CpuSets, out _, out var csError))
                    {
                        throw new CoreException(ErrorCodes.PlanInvalid, csError ?? "CPU Sets 格式非法。");
                    }
                }

                break;
            }
        }
    }

    private void ValidateScene(Scene scene)
    {
        if (string.IsNullOrWhiteSpace(scene.Id) || string.IsNullOrWhiteSpace(scene.Name))
        {
            throw new CoreException(ErrorCodes.SceneInvalid, "场景 ID 与名称不能为空。");
        }

        foreach (var trigger in scene.Triggers)
        {
            if (trigger.Kind is not (SceneTriggerKinds.Manual
                or SceneTriggerKinds.Process
                or SceneTriggerKinds.ProcessExited
                or SceneTriggerKinds.PowerSource))
            {
                throw new CoreException(ErrorCodes.SceneInvalid, $"未知触发类型：{trigger.Kind}。");
            }

            if (trigger.Kind == SceneTriggerKinds.PowerSource && trigger.Argument is not ("ac" or "dc"))
            {
                throw new CoreException(ErrorCodes.SceneInvalid, "电源触发参数必须是 ac 或 dc。");
            }

            if (trigger.Kind is SceneTriggerKinds.Process or SceneTriggerKinds.ProcessExited
                && string.IsNullOrWhiteSpace(trigger.Argument))
            {
                throw new CoreException(ErrorCodes.SceneInvalid, $"{trigger.Kind} 触发必须指定进程名。");
            }
        }

        foreach (var action in scene.Actions)
        {
            if (_server.Store.Current.Plans.All(plan => !string.Equals(plan.Id, action.PlanId, StringComparison.Ordinal)))
            {
                throw new CoreException(ErrorCodes.SceneInvalid, $"场景引用的方案 {action.PlanId} 不存在。");
            }
        }

        foreach (var action in scene.ExitActions)
        {
            if (_server.Store.Current.Plans.All(plan => !string.Equals(plan.Id, action.PlanId, StringComparison.Ordinal)))
            {
                throw new CoreException(ErrorCodes.SceneInvalid, $"场景退出方案 {action.PlanId} 不存在。");
            }
        }

        // 同一个方案同时做进入与退出等于什么都没做，还会在退出时把进入态又压回去。
        foreach (var action in scene.ExitActions)
        {
            if (scene.Actions.Any(enter => string.Equals(enter.PlanId, action.PlanId, StringComparison.Ordinal)))
            {
                throw new CoreException(
                    ErrorCodes.SceneInvalid,
                    $"方案 {action.PlanId} 不能同时作为进入方案与退出方案。");
            }
        }
    }

    private static T RequirePayload<T>(RequestEnvelope request, JsonTypeInfo<T> info)
    {
        if (request.Payload is not { } element)
        {
            throw new CoreException(ErrorCodes.PayloadInvalid, "缺少载荷。");
        }

        return element.Deserialize(info) ?? throw new CoreException(ErrorCodes.PayloadInvalid, "载荷为空。");
    }

    private static ResponseEnvelope Ok(RequestEnvelope request, JsonElement? data) =>
        ResponseEnvelope.Success(request.Id, request.Op, data);

    /// <summary>「硬件功耗墙」是设置里的一个开关，不再是可选模块。</summary>
    private void RequirePowerLimits()
    {
        if (!_server.Store.Current.Settings.PowerLimitsEnabled)
        {
            throw new CoreException(ErrorCodes.HardwareUnavailable, "设置里「硬件功耗墙」开关未开启。");
        }
    }

    private PowerSchemeService PowerSchemes() =>
        _server.PowerSchemes
        ?? throw new CoreException(ErrorCodes.HardwareUnavailable, "电源方案服务未装配。");


    private IPowerLimitProvider PowerLimits() =>
        _server.PowerLimits
        ?? throw new CoreException(ErrorCodes.HardwareUnavailable, "功耗墙服务未装配。");

    /// <summary>成功路径只读一次功耗表；失败时才探测，用于区分平台不支持与通道异常。</summary>
    private PowerLimitStateDto ReadPowerLimits(IPowerLimitProvider provider)
    {
        PowerLimitCurrent? current = null;
        var supported = true;
        string? error = null;

        if (provider.TryReadCurrentPowerLimits(out var read, out var readError))
        {
            current = read;
        }
        else
        {
            var (availability, detail) = provider.ProbePowerLimit();
            supported = availability != HardwareAvailability.NotSupported;
            error = readError ?? detail;
        }

        FusedPowerLimits? fused = provider.TryReadFusedPowerLimits(out var fusedRead, out var fusedError)
            ? fusedRead
            : null;

        // TDC/EDC 没有硬件回读通道：这里给的是用户声明的基线（请求值），不是观测值。
        var baseline = _server.Plans.PowerBaseline;

        return new PowerLimitStateDto(
            supported,
            current?.HasAny == true,
            error ?? fusedError,
            current?.StapmWatts,
            current?.FastWatts,
            current?.SlowWatts,
            fused?.FastWatts,
            fused?.SlowWatts,
            fused?.TdcAmps,
            fused?.Detail,
            _server.Options.UseFake,
            baseline?.TdcAmps,
            baseline?.EdcAmps);
    }

    private static PowerSchemeDto ToDto(PowerSchemeState state) =>
        new(state.Guid, state.Name, state.Active, state.BuiltIn, state.Visible);

    private static PowerSchemeBackupDto ToDto(PowerSchemeBackup backup) => new(
        backup.Id,
        backup.Path,
        backup.SourceGuid,
        backup.Name,
        backup.Visible,
        backup.CreatedAt,
        backup.SettingCount,
        backup.UnreadableCount,
        backup.PortablePath);

    private static PlanApplyResultDto ToDto(PlanApplyOutcome outcome) => new(
        outcome.Plan.Id,
        outcome.State switch
        {
            PlanApplyState.Applied => "applied",
            PlanApplyState.Partial => "partial",
            PlanApplyState.Failed => "failed",
            PlanApplyState.Unknown => "unknown",
            _ => "notApplied",
        },
        outcome.Plan.LastApply?.AppliedAt,
        outcome.Plan.LastApply?.PersistsAcrossReboot ?? true,
        outcome.Error ?? outcome.Plan.LastApply?.Outcome,
        [.. outcome.Targets.Select(ToDto)]);

    private static TargetOutcomeDto ToDto(TargetOutcome target) => new(
        target.Target,
        target.Previous,
        target.Desired,
        target.Actual,
        target.Status switch
        {
            LedgerStatus.Applied => "applied",
            LedgerStatus.Reverted => "reverted",
            LedgerStatus.Failed => "failed",
            // 结果未知不能并入 skipped：那是「没写」，这是「写了但确认不了」。
            LedgerStatus.Unknown => "unknown",
            _ => "skipped",
        },
        target.Failure);

    private static SceneActivationDto ToDto(SceneActivation activation) => new(
        activation.SceneId,
        activation.Active,
        activation.Outcome,
        activation.PlanIds);

    private void OnSceneChanged(SceneActivation activation) =>
        Enqueue(ResponseEnvelope.Event(
            Events.SceneChanged,
            JsonSerializer.SerializeToElement(ToDto(activation), ZentwikJson.Default.SceneActivationDto)));

    /// <summary>自行维护积压计数：无界通道的 Reader.Count 会抛 NotSupportedException。</summary>
    private void Enqueue(ResponseEnvelope envelope)
    {
        Interlocked.Increment(ref _backlog);
        if (!_outbound.Writer.TryWrite(envelope))
        {
            Interlocked.Decrement(ref _backlog);
        }
    }

    private async Task WriteLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var envelope in _outbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    var body = JsonSerializer.SerializeToUtf8Bytes(envelope, ZentwikJson.Default.ResponseEnvelope);
                    await Frames.WriteAsync(_pipe, body, ct).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref _backlog);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _server.SceneChanged -= OnSceneChanged;
        StopTelemetry();
        _outbound.Writer.TryComplete();
        await _pipe.DisposeAsync().ConfigureAwait(false);
    }
}