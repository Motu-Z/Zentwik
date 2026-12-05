using Zentwik.Contracts.Model;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Zentwik.Contracts.Dto;
using Zentwik.Contracts.Json;

namespace Zentwik.Contracts.Protocol;

/// <summary>客户端侧连接。一个连接一个读循环，响应按 Id 配对，事件按 Op 分发。</summary>
public sealed class ServiceConnection : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<ResponseEnvelope>> _pending = new();

    /// <summary>
    /// 帧写入必须串行：Frames.WriteAsync 分「4 字节长度 + 正文」两次写，
    /// 并发请求不加锁会让两帧的头与正文交错，服务端解出的正文首字节变成另一帧的长度头
    /// （实测表现为「'/' is an invalid start of a value」+「invalid frame length」）。
    /// </summary>
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _reader;
    private long _nextId;
    private int _disposed;

    private ServiceConnection(NamedPipeClientStream pipe)
    {
        _pipe = pipe;
        _reader = Task.Run(ReadLoopAsync);
    }

    /// <summary>收到推送事件。事件可能在任意线程回调，UI 侧需自行切回同步上下文。</summary>
    public event Action<ResponseEnvelope>? EventReceived;

    public event Action<Exception?>? Closed;

    public bool IsConnected => _pipe.IsConnected && _disposed == 0;

    public static async Task<ServiceConnection> ConnectAsync(
        string pipeName,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            await pipe.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new TimeoutException($"连接 {pipeName} 超时（{timeout.TotalSeconds:0.#}s）。");
        }
        catch (IOException ex) when (ex.InnerException is not null)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new IpcTransportException($"连接 {pipeName} 失败：{ex.InnerException.Message}", ex);
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        var serverSid = PipeIdentity.ReadServerSid(pipe.SafePipeHandle.DangerousGetHandle());
        if (!PipeIdentity.IsTrustedServer(serverSid, PipeIdentity.ReadCurrentSid()))
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new UnauthorizedAccessException(
                $"管道 {pipeName} 的创建者是 {serverSid ?? "未知账户"}，既不是 SYSTEM 也不是当前用户，已拒绝连接。");
        }

        return new ServiceConnection(pipe);
    }

    public async Task<ResponseEnvelope> RequestAsync<TPayload>(
        string op,
        TPayload payload,
        JsonTypeInfo<TPayload> payloadInfo,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);

        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new IpcTransportException("连接已关闭。");
        }

        var request = new RequestEnvelope
        {
            V = ProtocolInfo.Version,
            Id = id,
            Op = op,
            Payload = payload is null ? null : JsonSerializer.SerializeToElement(payload, payloadInfo),
        };

        var body = JsonSerializer.SerializeToUtf8Bytes(request, ZentwikJson.Default.RequestEnvelope);

        var tcs = new TaskCompletionSource<ResponseEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        try
        {
            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await Frames.WriteAsync(_pipe, body, ct).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }
        catch (Exception ex)
        {
            _pending.TryRemove(id, out _);
            throw new IpcTransportException("发送请求失败。", ex);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? ProtocolInfo.DefaultTimeout);

        try
        {
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"命令 {op} 响应超时。");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public Task<ResponseEnvelope> RequestAsync(string op, CancellationToken ct = default) =>
        RequestAsync(op, new EmptyPayload(), ZentwikJson.Default.EmptyPayload, null, ct);

    public async Task<JsonElement> InvokeAsync(string op, CancellationToken ct = default)
    {
        var response = await RequestAsync(op, ct).ConfigureAwait(false);
        return Unwrap(op, response);
    }

    public async Task<ServiceStatusDto> GetStatusAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.Status, ZentwikJson.Default.ServiceStatusDto, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<CapabilityDto>> ListCapabilitiesAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.CapabilitiesList, ZentwikJson.Default.CapabilityDtoArray, ct).ConfigureAwait(false);

    public async Task<PowerLimitStateDto> ReadPowerLimitsAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.PowerLimitRead, ZentwikJson.Default.PowerLimitStateDto, ct).ConfigureAwait(false);

    public async Task<CurveShaperDto> ProbeCurveShaperAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.CurveShaperProbe, ZentwikJson.Default.CurveShaperDto, ct).ConfigureAwait(false);

    public async Task<FMaxRangeDto> ProbeFMaxRangeAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.FMaxRange, ZentwikJson.Default.FMaxRangeDto, ct).ConfigureAwait(false);

    public async Task<CoWriteResultDto> WriteCoAsync(CoWriteRequest request, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.CoWrite,
                request,
                ZentwikJson.Default.CoWriteRequest,
                ZentwikJson.Default.CoWriteResultDto,
                ct)
            .ConfigureAwait(false);

    public async Task<FMaxWriteResultDto> WriteFMaxAsync(FMaxWriteRequest request, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.FMaxWrite,
                request,
                ZentwikJson.Default.FMaxWriteRequest,
                ZentwikJson.Default.FMaxWriteResultDto,
                ct)
            .ConfigureAwait(false);

    public async Task<IntelWriteResultDto> WriteIntelAsync(IntelWriteRequest request, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.IntelWrite,
                request,
                ZentwikJson.Default.IntelWriteRequest,
                ZentwikJson.Default.IntelWriteResultDto,
                ct)
            .ConfigureAwait(false);

    public async Task<OcProbeDto> ProbeOcAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.OcProbe, ZentwikJson.Default.OcProbeDto, ct).ConfigureAwait(false);

    public async Task<OcWriteResultDto> WriteOcAsync(OcWriteRequest request, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.OcWrite,
                request,
                ZentwikJson.Default.OcWriteRequest,
                ZentwikJson.Default.OcWriteResultDto,
                ct)
            .ConfigureAwait(false);

    public async Task<PowerLimitStateDto> DeclarePowerLimitBaselineAsync(
        PowerLimitBaselineRequest request,
        CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.PowerLimitBaseline,
                request,
                ZentwikJson.Default.PowerLimitBaselineRequest,
                ZentwikJson.Default.PowerLimitStateDto,
                ct)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<ProcessEntryDto>> ListProcessesAsync(int? selectedPid = null, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.ProcessList,
                new ProcessListRequest(selectedPid),
                ZentwikJson.Default.ProcessListRequest,
                ZentwikJson.Default.ProcessEntryDtoArray,
                ct)
            .ConfigureAwait(false);

    public async Task<PowerLimitApplyDto> ApplyPowerLimitsAsync(
        PowerLimitApplyRequest request,
        CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.PowerLimitApply,
                request,
                ZentwikJson.Default.PowerLimitApplyRequest,
                ZentwikJson.Default.PowerLimitApplyDto,
                ct)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<Plan>> ListPlansAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.PlansList, ZentwikJson.Default.PlanArray, ct).ConfigureAwait(false);

    public async Task<Plan> GetPlanAsync(string id, CancellationToken ct = default) =>
        await InvokeAsync(Ops.PlansGet, new IdRequest(id), ZentwikJson.Default.IdRequest, ZentwikJson.Default.Plan, ct)
            .ConfigureAwait(false);

    public async Task<Plan> SavePlanAsync(Plan plan, CancellationToken ct = default) =>
        await InvokeAsync(Ops.PlansSave, plan, ZentwikJson.Default.Plan, ZentwikJson.Default.Plan, ct)
            .ConfigureAwait(false);

    public async Task<bool> DeletePlanAsync(string id, CancellationToken ct = default) =>
        await InvokeAsync(Ops.PlansDelete, new IdRequest(id), ZentwikJson.Default.IdRequest, ZentwikJson.Default.Boolean, ct)
            .ConfigureAwait(false);

    public async Task<PlanApplyResultDto> ApplyPlanAsync(string id, bool allowRaise = false, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.PlansApply,
                new PlanApplyRequest(id, allowRaise),
                ZentwikJson.Default.PlanApplyRequest,
                ZentwikJson.Default.PlanApplyResultDto,
                ct)
            .ConfigureAwait(false);

    public async Task<PlanApplyResultDto> RevertPlanAsync(string id, CancellationToken ct = default) =>
        await InvokeAsync(Ops.PlansRevert, new IdRequest(id), ZentwikJson.Default.IdRequest, ZentwikJson.Default.PlanApplyResultDto, ct)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<SceneSummaryDto>> ListScenesAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.ScenesList, ZentwikJson.Default.SceneSummaryDtoArray, ct).ConfigureAwait(false);

    public async Task<Scene> GetSceneAsync(string id, CancellationToken ct = default) =>
        await InvokeAsync(Ops.ScenesGet, new IdRequest(id), ZentwikJson.Default.IdRequest, ZentwikJson.Default.Scene, ct)
            .ConfigureAwait(false);

    public async Task<Scene> SaveSceneAsync(Scene scene, CancellationToken ct = default) =>
        await InvokeAsync(Ops.ScenesSave, scene, ZentwikJson.Default.Scene, ZentwikJson.Default.Scene, ct)
            .ConfigureAwait(false);

    public async Task<bool> DeleteSceneAsync(string id, CancellationToken ct = default) =>
        await InvokeAsync(Ops.ScenesDelete, new IdRequest(id), ZentwikJson.Default.IdRequest, ZentwikJson.Default.Boolean, ct)
            .ConfigureAwait(false);

    public async Task<SceneActivationDto> ActivateSceneAsync(string id, CancellationToken ct = default) =>
        await InvokeAsync(Ops.ScenesActivate, new IdRequest(id), ZentwikJson.Default.IdRequest, ZentwikJson.Default.SceneActivationDto, ct)
            .ConfigureAwait(false);

    public async Task<SceneActivationDto> DeactivateSceneAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.ScenesDeactivate, ZentwikJson.Default.SceneActivationDto, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<LedgerEntry>> ListLedgerAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.LedgerList, ZentwikJson.Default.LedgerEntryArray, ct).ConfigureAwait(false);

    public async Task<bool> ReleaseLedgerAsync(string target, CancellationToken ct = default) =>
        await InvokeAsync(Ops.LedgerRelease, new IdRequest(target), ZentwikJson.Default.IdRequest, ZentwikJson.Default.Boolean, ct)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<PowerSchemeDto>> ListPowerSchemesAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.PowerSchemesList, ZentwikJson.Default.PowerSchemeDtoArray, ct).ConfigureAwait(false);

    public async Task<PowerSchemeDto> CreatePowerSchemeAsync(Guid template, string name, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.PowerSchemeCreate,
                new PowerSchemeCreateRequest(template, name),
                ZentwikJson.Default.PowerSchemeCreateRequest,
                ZentwikJson.Default.PowerSchemeDto,
                ct)
            .ConfigureAwait(false);

    public async Task<ProcessApplyResultDto> ApplyProcessAsync(ProcessApplyRequest request, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.ProcessApply,
                request,
                ZentwikJson.Default.ProcessApplyRequest,
                ZentwikJson.Default.ProcessApplyResultDto,
                ct)
            .ConfigureAwait(false);

    public async Task<PowerSchemeDto> ActivatePowerSchemeAsync(Guid scheme, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.PowerSchemeActivate,
                new PowerSchemeTarget(scheme),
                ZentwikJson.Default.PowerSchemeTarget,
                ZentwikJson.Default.PowerSchemeDto,
                ct)
            .ConfigureAwait(false);

    public async Task<PowerSchemeDto> RenamePowerSchemeAsync(Guid scheme, string name, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.PowerSchemeRename,
                new PowerSchemeNameRequest(scheme, name),
                ZentwikJson.Default.PowerSchemeNameRequest,
                ZentwikJson.Default.PowerSchemeDto,
                ct)
            .ConfigureAwait(false);

    public async Task<PowerSchemeDeleteResultDto> DeletePowerSchemeAsync(
        Guid scheme,
        bool keepBackup = true,
        CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.PowerSchemeDelete,
                new PowerSchemeDeleteRequest(scheme, !keepBackup),
                ZentwikJson.Default.PowerSchemeDeleteRequest,
                ZentwikJson.Default.PowerSchemeDeleteResultDto,
                ct)
            .ConfigureAwait(false);

    public async Task<PowerSchemeBackupDto> BackupPowerSchemeAsync(Guid scheme, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.PowerSchemeBackup,
                new PowerSchemeTarget(scheme),
                ZentwikJson.Default.PowerSchemeTarget,
                ZentwikJson.Default.PowerSchemeBackupDto,
                ct)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<PowerSchemeBackupDto>> ListPowerSchemeBackupsAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.PowerSchemeBackups, ZentwikJson.Default.PowerSchemeBackupDtoArray, ct).ConfigureAwait(false);

    public async Task<PowerSchemeRestoreResultDto> RestorePowerSchemeAsync(string backup, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.PowerSchemeRestore,
                new PowerSchemeRestoreRequest(backup),
                ZentwikJson.Default.PowerSchemeRestoreRequest,
                ZentwikJson.Default.PowerSchemeRestoreResultDto,
                ct)
            .ConfigureAwait(false);

    public async Task<SettingsDto> GetSettingsAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.SettingsGet, ZentwikJson.Default.SettingsDto, ct).ConfigureAwait(false);

    /// <summary>读 AC/DC 详细电源策略。取不到活动方案时各项带错误，不抛异常。</summary>
    public async Task<PowerPolicyDto> ReadPowerPolicyAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.PowerPolicyRead, ZentwikJson.Default.PowerPolicyDto, ct).ConfigureAwait(false);

    /// <summary>批量写电源策略；写完整份请求服务端只重新激活一次方案。</summary>
    public async Task<PowerPolicyApplyDto> ApplyPowerPolicyAsync(
        IReadOnlyList<PowerPolicyChange> changes,
        CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.PowerPolicyApply,
                new PowerPolicyApplyRequest(changes),
                ZentwikJson.Default.PowerPolicyApplyRequest,
                ZentwikJson.Default.PowerPolicyApplyDto,
                ct)
            .ConfigureAwait(false);

    /// <summary>场景全局总开关。关闭时服务端会把已生效的场景当场回退。</summary>
    public async Task<bool> SetScenesEnabledAsync(bool enabled, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.ScenesEnabledSet,
                new ScenesEnabledRequest(enabled),
                ZentwikJson.Default.ScenesEnabledRequest,
                ZentwikJson.Default.Boolean,
                ct)
            .ConfigureAwait(false);

    /// <summary>安全清零：所有核 CO 归 0、FMax 归 0。</summary>
    public async Task<ResetTuningResultDto> ResetTuningAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.TuningReset, ZentwikJson.Default.ResetTuningResultDto, ct).ConfigureAwait(false);

    /// <summary>出厂重置：清空方案、场景、账本、掩码与功耗墙基线，保留设置。</summary>
    public async Task<bool> ResetStateAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.StateReset, ZentwikJson.Default.Boolean, ct).ConfigureAwait(false);

    public async Task<SettingsDto> SetSettingsAsync(SettingsPatch patch, CancellationToken ct = default) =>
        await InvokeAsync(Ops.SettingsSet, patch, ZentwikJson.Default.SettingsPatch, ZentwikJson.Default.SettingsDto, ct)
            .ConfigureAwait(false);

    public async Task<TuningSnapshotDto> ReadTuningAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.TuningRead, ZentwikJson.Default.TuningSnapshotDto, ct).ConfigureAwait(false);

    public async Task<IntelTuningSnapshotDto> ReadIntelTuningAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.IntelTuningRead, ZentwikJson.Default.IntelTuningSnapshotDto, ct).ConfigureAwait(false);

    public async Task<DoctorDto> GetDoctorAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.DiagnosticsDoctor, ZentwikJson.Default.DoctorDto, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<LogEntryDto>> GetLogAsync(int limit, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.DiagnosticsLog,
                new LogRequest(limit),
                ZentwikJson.Default.LogRequest,
                ZentwikJson.Default.LogEntryDtoArray,
                ct)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<LogEntryDto>> GetLogAsync(int limit, string? level, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.DiagnosticsLog,
                new LogRequest(limit, level),
                ZentwikJson.Default.LogRequest,
                ZentwikJson.Default.LogEntryDtoArray,
                ct)
            .ConfigureAwait(false);

    public async Task<LogExportResultDto> ExportLogAsync(LogExportRequest request, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.DiagnosticsLogExport,
                request,
                ZentwikJson.Default.LogExportRequest,
                ZentwikJson.Default.LogExportResultDto,
                ct)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<CpuMaskDto>> ListMasksAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.MasksList, ZentwikJson.Default.CpuMaskDtoArray, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<CpuMaskDto>> SaveMaskAsync(CpuMaskSaveRequest request, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.MasksSave,
                request,
                ZentwikJson.Default.CpuMaskSaveRequest,
                ZentwikJson.Default.CpuMaskDtoArray,
                ct)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<CpuMaskDto>> DeleteMaskAsync(string id, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.MasksDelete,
                new IdRequest(id),
                ZentwikJson.Default.IdRequest,
                ZentwikJson.Default.CpuMaskDtoArray,
                ct)
            .ConfigureAwait(false);

    public async Task<BootGuardStatusDto> GetBootGuardStatusAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.BootGuardStatus, ZentwikJson.Default.BootGuardStatusDto, ct).ConfigureAwait(false);

    public async Task<BootGuardStatusDto> ApplySavedTuningAsync(CancellationToken ct = default) =>
        await InvokeAsync(Ops.TuningApplySaved, ZentwikJson.Default.BootGuardStatusDto, ct).ConfigureAwait(false);

    public async Task<LegacyImportResultDto> ImportLegacyAsync(LegacyImportRequest request, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.LegacyImport,
                request,
                ZentwikJson.Default.LegacyImportRequest,
                ZentwikJson.Default.LegacyImportResultDto,
                ct)
            .ConfigureAwait(false);

    public async Task<SubscriptionAck> SubscribeTelemetryAsync(int? intervalMs, int? sensorIntervalMs = null, CancellationToken ct = default) =>
        await InvokeAsync(
                Ops.TelemetrySubscribe,
                new SubscriptionRequest(intervalMs ?? 0, sensorIntervalMs),
                ZentwikJson.Default.SubscriptionRequest,
                ZentwikJson.Default.SubscriptionAck,
                ct)
            .ConfigureAwait(false);

    private async Task<T> InvokeAsync<T>(string op, JsonTypeInfo<T> resultInfo, CancellationToken ct)
    {
        var data = await InvokeAsync(op, ct).ConfigureAwait(false);
        return data.Deserialize(resultInfo) ?? throw new ServiceRequestException(op, "response.empty", null);
    }

    private async Task<TResult> InvokeAsync<TPayload, TResult>(
        string op,
        TPayload payload,
        JsonTypeInfo<TPayload> payloadInfo,
        JsonTypeInfo<TResult> resultInfo,
        CancellationToken ct)
    {
        var response = await RequestAsync(op, payload, payloadInfo, null, ct).ConfigureAwait(false);
        var data = Unwrap(op, response);
        return data.Deserialize(resultInfo) ?? throw new ServiceRequestException(op, "response.empty", null);
    }

    private static JsonElement Unwrap(string op, ResponseEnvelope response)
    {
        if (!response.Ok)
        {
            throw new ServiceRequestException(op, response.Error ?? "unknown", response.Detail);
        }

        return response.Data ?? default;
    }

    private async Task ReadLoopAsync()
    {
        Exception? failure = null;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var body = await Frames.ReadAsync(_pipe, _cts.Token).ConfigureAwait(false);
                if (body is null)
                {
                    break;
                }

                var envelope = JsonSerializer.Deserialize(body, ZentwikJson.Default.ResponseEnvelope);
                if (envelope is null)
                {
                    continue;
                }

                if (envelope.IsEvent)
                {
                    EventReceived?.Invoke(envelope);
                    continue;
                }

                if (_pending.TryRemove(envelope.Id, out var tcs))
                {
                    tcs.TrySetResult(envelope);
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            foreach (var key in _pending.Keys)
            {
                if (_pending.TryRemove(key, out var tcs))
                {
                    tcs.TrySetException(new IpcTransportException("连接已断开。", failure));
                }
            }

            Closed?.Invoke(failure);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // 先等手上那一帧写完再收摊：Frames.WriteAsync 分「长度头 + 正文」两次写，
        // 写到一半就 dispose 管道，服务端只会读到半帧（truncated frame body）。
        // 拿不到锁（写卡死）就不等，2 秒后照旧拆。
        try
        {
            await _writeGate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _reader.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }

        await _pipe.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
        _writeGate.Dispose();
    }
}

public sealed class IpcTransportException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class ServiceRequestException(string op, string code, string? detail)
    : Exception($"{op} 失败：{code}{(detail is null ? string.Empty : " / " + detail)}")
{
    public string Operation { get; } = op;
    public string Code { get; } = code;
    public string? Detail { get; } = detail;
}
