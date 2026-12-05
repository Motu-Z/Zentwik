using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Zentwik.Contracts.Protocol;

public static class ProtocolInfo
{
    public const int Version = 2;

    public const string PipeName = "zentwik-service";

    public const int MaxFrameBytes = 4 * 1024 * 1024;

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);
}

public static class Ops
{
    public const string Ping = "service.ping";
    public const string Status = "service.status";
    public const string CapabilitiesList = "capabilities.list";
    public const string TelemetrySubscribe = "telemetry.subscribe";
    public const string TelemetryUnsubscribe = "telemetry.unsubscribe";

    public const string PlansList = "plans.list";
    public const string PlansGet = "plans.get";
    public const string PlansSave = "plans.save";
    public const string PlansDelete = "plans.delete";
    public const string PlansApply = "plans.apply";
    public const string PlansRevert = "plans.revert";

    public const string ScenesList = "scenes.list";
    public const string ScenesGet = "scenes.get";
    public const string ScenesSave = "scenes.save";
    public const string ScenesDelete = "scenes.delete";
    public const string ScenesActivate = "scenes.activate";
    public const string ScenesDeactivate = "scenes.deactivate";

    public const string LedgerList = "ledger.list";
    public const string LedgerRelease = "ledger.release";

    /// <summary>场景全局总开关。关闭后自动评估停止，已生效的场景当场回退。</summary>
    public const string ScenesEnabledSet = "scenes.enabled.set";

    public const string PowerSchemesList = "power.scheme.list";
    public const string PowerSchemeCreate = "power.scheme.create";
    public const string PowerSchemeRename = "power.scheme.rename";
    public const string PowerSchemeDelete = "power.scheme.delete";
    public const string PowerSchemeBackup = "power.scheme.backup";
    public const string PowerSchemeBackups = "power.scheme.backups";
    public const string PowerSchemeRestore = "power.scheme.restore";

    /// <summary>切换系统活动电源方案。用户主动操作，不写账本、不涉及方案所有权。</summary>
    public const string PowerSchemeActivate = "power.scheme.activate";

    /// <summary>读 AC/DC 详细电源策略（EPP、Boost、处理器状态、散热、停泊、C-State、ASPM）。</summary>
    public const string PowerPolicyRead = "power.policy.read";

    /// <summary>批量写电源策略。写完整份请求只重新激活一次方案，让值真正生效。</summary>
    public const string PowerPolicyApply = "power.policy.apply";

    public const string SettingsGet = "settings.get";
    public const string SettingsSet = "settings.set";

    /// <summary>自定义核心掩码库：列表 / 新增或覆盖 / 删除。三个都返回整份列表。</summary>
    public const string MasksList = "masks.list";
    public const string MasksSave = "masks.save";
    public const string MasksDelete = "masks.delete";

    /// <summary>启动护栏状态（连续失败次数、是否已拦截、最近一次开机重放的结论）。</summary>
    public const string BootGuardStatus = "boot.guard.status";

    /// <summary>手动重放已保存的调校，不受「启动时自动应用调校」开关约束；成功后清空护栏计数。</summary>
    public const string TuningApplySaved = "tuning.apply";

    /// <summary>导入旧版（main 分支）留在用户目录下的 plans/scenarios/masks/schedules 配置。</summary>
    public const string LegacyImport = "legacy.import";

    /// <summary>只读进程枚举：全表 PID/名字/优先级，路径与 CPU% 只对账本内与选中的 PID 单查。</summary>
    public const string ProcessList = "process.list";

    /// <summary>对单个进程做一次即时下发（掩码/优先级/CPU Sets），记为用户接管，不建临时方案。</summary>
    public const string ProcessApply = "process.apply";

    public const string TuningRead = "hardware.tuning.read";
    public const string IntelTuningRead = "hardware.tuning.intel";
    public const string PowerLimitRead = "hardware.power.limit.read";
    public const string PowerLimitApply = "hardware.power.limit.apply";

    /// <summary>只读探测 Curve Shaper（0x84）是否可用，以及当前 15 个点。</summary>
    public const string CurveShaperProbe = "hardware.cs.probe";

    /// <summary>界面直接写 CO（不建方案）：写前读基线、写后 0xD5 回读，账本记 Owner=User。</summary>
    public const string CoWrite = "hardware.co.write";

    /// <summary>界面直接写 FMax：0x70 写、0x6E 回读，账本记 Owner=User。</summary>
    public const string FMaxWrite = "hardware.fmax.write";

    /// <summary>界面直接写 Intel 三平面电压与 8 档睿频，账本记 Owner=User。</summary>
    public const string IntelWrite = "hardware.intel.write";

    /// <summary>只读探测 AMD 运行时 OC 能力（RSMU 0x6F，返回能力位）。</summary>
    public const string OcProbe = "hardware.oc.probe";

    /// <summary>界面直接写运行时 OC（0x5D/0x5E/0x5F/0x60/0x61/0x5B），账本记 Owner=User。</summary>
    public const string OcWrite = "hardware.oc.write";

    /// <summary>探测固件允许的 FMax 绝对频率窗口（写哨兵值→回读→还原）。</summary>
    public const string FMaxRange = "hardware.fmax.range";

    /// <summary>声明 TDC/EDC 的基线（请求值）。无回读通道，只能由用户声明当前值。</summary>
    public const string PowerLimitBaseline = "hardware.power.limit.baseline";

    /// <summary>安全清零：所有核 CO 归 0、FMax 归 0，并丢掉账本里的对应记录。</summary>
    public const string TuningReset = "hardware.tuning.reset";

    /// <summary>出厂重置：清空方案、场景、账本、掩码与功耗墙基线，保留设置。</summary>
    public const string StateReset = "state.reset";

    public const string DiagnosticsDoctor = "diagnostics.doctor";
    public const string DiagnosticsLog = "diagnostics.log";

    /// <summary>把日志文件按级别与行数另存一份，路径由调用方给。</summary>
    public const string DiagnosticsLogExport = "diagnostics.log.export";
}

public static class Events
{
    public const string TelemetrySample = "telemetry.sample";
    public const string SceneChanged = "scene.changed";
}

public static class ErrorCodes
{
    public const string ProtocolVersionMismatch = "protocol.version_mismatch";
    public const string ProtocolMalformed = "protocol.malformed";
    public const string UnknownOperation = "request.unknown_operation";
    public const string PayloadInvalid = "request.payload_invalid";
    public const string Unauthorized = "request.unauthorized";
    public const string Internal = "service.internal";

    public const string PlanNotFound = "plan.not_found";
    public const string PlanInvalid = "plan.invalid";
    public const string SceneNotFound = "scene.not_found";
    public const string SceneInvalid = "scene.invalid";
    public const string LedgerEntryMissing = "ledger.entry_missing";

    public const string HardwareUnavailable = "hardware.unavailable";
    public const string HardwareWriteFailed = "hardware.write_failed";
    public const string HardwareVerifyFailed = "hardware.verify_failed";

    public const string PowerSchemeNotFound = "power.scheme_not_found";
    public const string PowerSchemeBuiltIn = "power.scheme_builtin";
    public const string PowerSchemeNameConflict = "power.scheme_name_conflict";
    public const string PowerSchemeCreateFailed = "power.scheme_create_failed";
    public const string PowerSchemeDeleteFailed = "power.scheme_delete_failed";
    public const string PowerSchemeBackupFailed = "power.scheme_backup_failed";
    public const string PowerSchemeBackupNotFound = "power.scheme_backup_not_found";
    public const string PowerSchemeRestoreFailed = "power.scheme_restore_failed";
    public const string PowerSchemeActivateFailed = "power.scheme_activate_failed";

    /// <summary>目标进程已退出或 PID 已被复用：请求针对的不是当初那个进程，拒绝写入。</summary>
    public const string ProcessStale = "process.stale";

    public const string PowerLimitRejected = "power.limit_rejected";

    /// <summary>请求把 TDC/EDC 抬到基准之上（或没有基准）：需要调用方显式确认后重发。</summary>
    public const string PowerLimitRaiseConfirm = "power.limit_raise_confirm";
    public const string PowerLimitInvalid = "power.limit_invalid";
    public const string PowerLimitUnsupported = "power.limit_unsupported";

    /// <summary>请求里出现了不认识的策略项名（例如把 <c>epp</c> 写成 <c>eppp</c>）。</summary>
    public const string PowerPolicyUnknownItem = "power.policy_unknown_item";

    /// <summary>策略值超出该项允许范围，请求在本地就被拒绝，没有发生系统调用。</summary>
    public const string PowerPolicyInvalid = "power.policy_invalid";
}

public sealed class RequestEnvelope
{
    public int V { get; set; }
    public long Id { get; set; }
    public string Op { get; set; } = string.Empty;
    public JsonElement? Payload { get; set; }
}

public sealed class ResponseEnvelope
{
    public int V { get; set; }
    public long Id { get; set; }
    public string Op { get; set; } = string.Empty;
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string? Detail { get; set; }
    public JsonElement? Data { get; set; }

    /// <summary>事件帧 Id 恒为 0，与请求响应区分。</summary>
    public bool IsEvent => Id == 0 && Ok;

    public static ResponseEnvelope Event(string op, JsonElement? data) =>
        new() { V = ProtocolInfo.Version, Id = 0, Op = op, Ok = true, Data = data };

    public static ResponseEnvelope Failure(long id, string op, string error, string? detail = null) =>
        new() { V = ProtocolInfo.Version, Id = id, Op = op, Ok = false, Error = error, Detail = detail };

    public static ResponseEnvelope Success(long id, string op, JsonElement? data) =>
        new() { V = ProtocolInfo.Version, Id = id, Op = op, Ok = true, Data = data };
}

public class ProtocolException(string message) : Exception(message);

/// <summary>
/// 对端在一帧中途断开。这不是协议违规：客户端进程被关掉（正常退出、强杀、诊断进程
/// <c>Environment.Exit</c>）时，长度头已写出、正文还没写完，这里读到的就是 EOF。
/// 分开一个类型，服务端才能按「客户端断开」记 INFO，而不是每次都报协议错误。
/// </summary>
public sealed class FrameTruncatedException(string message) : ProtocolException(message);

/// <summary>
/// 4 字节小端长度 + UTF-8 正文。长度前缀让分帧不依赖正文内容，超限也能在读取正文前拒绝。
/// </summary>
public static class Frames
{
    public static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        if (body.Length > ProtocolInfo.MaxFrameBytes)
        {
            throw new ProtocolException($"frame too large: {body.Length}");
        }

        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);

        // 长度头已经出去了，正文就一定得写完：这里若跟着调用方取消，流上会留半帧，
        // 服务端只能读到 truncated，而且后面的帧全部错位。给正文单独一个上限，
        // 对端死掉时靠管道写失败退出，不靠取消。
        using var bodyCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await stream.WriteAsync(body, bodyCts.Token).ConfigureAwait(false);
        await stream.FlushAsync(bodyCts.Token).ConfigureAwait(false);
    }

    public static async Task<byte[]?> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        var read = await stream.ReadAtLeastAsync(header, 4, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        if (read != 4)
        {
            throw new FrameTruncatedException("truncated frame header");
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > ProtocolInfo.MaxFrameBytes)
        {
            throw new ProtocolException($"invalid frame length: {length}");
        }

        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var body = rented.AsMemory(0, length);
            var filled = await stream.ReadAtLeastAsync(body, length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
            if (filled != length)
            {
                throw new FrameTruncatedException("truncated frame body");
            }

            return body.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static byte[] Encode<T>(T value, JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);

    public static string Describe(ReadOnlySpan<byte> body) => Encoding.UTF8.GetString(body);
}
