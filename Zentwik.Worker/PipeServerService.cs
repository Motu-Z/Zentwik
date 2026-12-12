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
        private readonly ILogService _log;
        private readonly IWorkerLifetime _lifetime;
        private readonly AutoStartService _autoStart;
        private readonly TuningApplyService _tuningApply;
        private readonly IAmdTuningChannel _amd;
        private readonly IIntelTuningChannel _intel;
        private readonly ICoreGroupHintProvider _coreGroupHint;
        private readonly ICapabilityCatalog _capabilities;
        private readonly ITuningStore _tuningStore;
        private readonly PlanService _plans;
        private readonly IProcessWatcher _watcher;
        private readonly ProcessRefresher _refresher;
        private readonly ISchedulingStore _scheduling;
        private readonly IMaskStore _masks;
        private readonly ICpuSetScheduler _cpuSets;
        private readonly ScenarioService _scenarios;
        private readonly PowerPolicyService _power;
        private readonly IUiSettingsStore _settings;
        private readonly SleepResumeWatcher _sleepWatcher;
        private readonly IBootGuard _bootGuard;

        private CancellationTokenSource? _stopToken;
        private Task? _acceptLoop;

        /// <summary>界面设置已保存。触发线程是 IPC 处理线程，订阅方自己封送到主线程。</summary>
        public event Action? SettingsSaved;

        public PipeServerService(
            ILogService log,
            IWorkerLifetime lifetime,
            AutoStartService autoStart,
            TuningApplyService tuningApply,
            IAmdTuningChannel amd,
            IIntelTuningChannel intel,
            ICoreGroupHintProvider coreGroupHint,
            ICapabilityCatalog capabilities,
            ITuningStore tuningStore,
            PlanService plans,
            IProcessWatcher watcher,
            ProcessRefresher refresher,
            ISchedulingStore bindings,
            IMaskStore masks,
            ICpuSetScheduler cpuSets,
            ScenarioService scenarios,
            PowerPolicyService power,
            IUiSettingsStore settings,
            SleepResumeWatcher sleepWatcher,
            IBootGuard bootGuard)
        {
            ArgumentNullException.ThrowIfNull(log);
            _log = log;

            ArgumentNullException.ThrowIfNull(lifetime);
            _lifetime = lifetime;

            ArgumentNullException.ThrowIfNull(autoStart);
            _autoStart = autoStart;

            ArgumentNullException.ThrowIfNull(tuningApply);
            _tuningApply = tuningApply;

            ArgumentNullException.ThrowIfNull(amd);
            _amd = amd;

            ArgumentNullException.ThrowIfNull(intel);
            _intel = intel;

            ArgumentNullException.ThrowIfNull(coreGroupHint);
            _coreGroupHint = coreGroupHint;

            ArgumentNullException.ThrowIfNull(capabilities);
            _capabilities = capabilities;

            ArgumentNullException.ThrowIfNull(tuningStore);
            _tuningStore = tuningStore;

            ArgumentNullException.ThrowIfNull(plans);
            _plans = plans;

            ArgumentNullException.ThrowIfNull(watcher);
            _watcher = watcher;

            ArgumentNullException.ThrowIfNull(refresher);
            _refresher = refresher;

            ArgumentNullException.ThrowIfNull(bindings);
            _scheduling = bindings;

            ArgumentNullException.ThrowIfNull(masks);
            _masks = masks;

            ArgumentNullException.ThrowIfNull(cpuSets);
            _cpuSets = cpuSets;

            ArgumentNullException.ThrowIfNull(scenarios);
            _scenarios = scenarios;

            ArgumentNullException.ThrowIfNull(power);
            _power = power;

            ArgumentNullException.ThrowIfNull(settings);
            _settings = settings;

            ArgumentNullException.ThrowIfNull(sleepWatcher);
            _sleepWatcher = sleepWatcher;

            ArgumentNullException.ThrowIfNull(bootGuard);
            _bootGuard = bootGuard;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _stopToken = new CancellationTokenSource();
            CancellationToken token = _stopToken.Token;

            SeedMaskPresets();
            MigrateLegacyCcdRules();

            _acceptLoop = Task.Run(() => AcceptLoopAsync(token), CancellationToken.None);

            // 观察任务异常：没人 await 这个循环，未观察异常会被静默丢弃。
            _ = _acceptLoop.ContinueWith(
                t => _log.Error($"管道接受循环异常退出：{t.Exception?.GetBaseException().Message}"),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);

            return Task.CompletedTask;
        }

        /// <summary>接受循环：建实例 → 等连接 → 读一行 → 回一行 → 关掉。</summary>
        private async Task AcceptLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                // 描述符必须在 Create 时传入：事后改会抛 WRITE_DAC 并打挂循环。
                using NamedPipeServerStream server = NamedPipeServerStreamAcl.Create(
                    WorkerPipeContract.PipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 0,
                    outBufferSize: 0,
                    pipeSecurity: CreatePipeSecurity(),
                    inheritability: HandleInheritability.None,
                    additionalAccessRights: default);

                try
                {
                    await server.WaitForConnectionAsync(token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                try
                {
                    string line = await ReadLineAsync(server, token);

                    PipeRequest? request;

                    try
                    {
                        request = JsonSerializer.Deserialize(
                            line,
                            IpcJsonContext.Default.PipeRequest);
                    }
                    catch (JsonException ex)
                    {
                        // 载荷里的值不合法（例如掩码串写坏）。回一句话给客户端，
                        // 不能只吞异常 —— 那边会表现为连接被断开，原因完全不可见。
                        _log.Warn($"请求格式不合法：{ex.Message}");
                        await WriteLineAsync(server, Fail($"请求格式不合法：{ex.Message}"), token);
                        continue;
                    }

                    PipeResponse response;

                    if (request is null)
                    {
                        response = new PipeResponse
                        {
                            Version = WorkerPipeContract.ProtocolVersion,
                            Success = false,
                            Message = "请求为空",
                            Payload = null
                        };
                    }
                    else if (!WorkerPipeContract.ValidateVersion(request.Version, out _))
                    {
                        response = WorkerPipeContract.VersionMismatchResponse();
                    }
                    else
                    {
                        try
                        {
                            response = await HandleAsync(request, token);
                        }
                        catch (Exception ex)
                        {
                            _log.Error($"命令 {request.Command} 执行失败：{ex.Message}");
                            response = Fail($"命令执行失败：{ex.Message}");
                        }
                    }

                    await WriteLineAsync(server, response, token);

                    // 先写 bye，再延迟 100 ms 停宿主；绝不用 Environment.Exit（跳过 StopAsync）。
                    if (request is not null && request.Command == WorkerPipeContract.CommandShutdown)
                    {
                        _ = Task.Run(
                            async () =>
                            {
                                await Task.Delay(100, CancellationToken.None);
                                _lifetime.Stop();
                            },
                            CancellationToken.None);
                    }
                }
                catch (OperationCanceledException)
                {
                    // 停机时正在读 / 写：正常收尾，不记异常。
                    break;
                }
                catch (IOException ex) when (IsPipeClosed(ex))
                {
                    // 界面关了或连接被重置：这条连接到此为止，接着收下一个。
                    // 这里是 continue 不是 break —— break 会把整个接受循环收掉，Worker 活着却再也连不上。
                    continue;
                }
                catch (Exception ex)
                {
                    // 单条命令的异常不能冲出循环：循环一停，Worker 活着却不再接受连接。
                    _log.Error($"管道命令处理异常：{ex.Message}");
                }
            }
        }

        /// <summary>连接已被客户端关掉。</summary>
        private static bool IsPipeClosed(IOException ex)
        {
            int code = ex.HResult & 0xFFFF;
            return code is 109 or 232 or 233;
        }

        /// <summary>管道 DACL：只给当前用户 SID 的 ReadWrite。显式 DACL 不带完整性标签，中完整性客户端才连得上。</summary>
        private static PipeSecurity CreatePipeSecurity()
        {
            PipeSecurity security = new();
            security.AddAccessRule(new PipeAccessRule(
                WindowsIdentity.GetCurrent().User!,
                PipeAccessRights.ReadWrite,
                AccessControlType.Allow));
            return security;
        }

        /// <summary>命令分派；未登记的命令回「未知命令」。耗时命令丢线程池，不占接受循环。</summary>
        private async Task<PipeResponse> HandleAsync(PipeRequest request, CancellationToken token)
        {
            switch (request.Command)
            {
                case WorkerPipeContract.CommandOpenUi:
                    return Program.LaunchUi(_log, null)
                        ? new PipeResponse
                        {
                            Version = WorkerPipeContract.ProtocolVersion,
                            Success = true,
                            Message = "已发起拉起 UI",
                            Payload = null
                        }
                        : Fail("拉起 UI 失败");

                case WorkerPipeContract.CommandPing:
                    return new PipeResponse
                    {
                        Version = WorkerPipeContract.ProtocolVersion,
                        Success = true,
                        Message = "pong",
                        Payload = null
                    };

                case WorkerPipeContract.CommandShutdown:
                    return new PipeResponse
                    {
                        Version = WorkerPipeContract.ProtocolVersion,
                        Success = true,
                        Message = "bye",
                        Payload = null
                    };

                case WorkerPipeContract.CommandRegisterAutoStart:
                    if (!TryParseAutoStartMode(request.Payload, out AutoStartMode mode))
                    {
                        return Fail(
                            $"Payload 必须是 AutoStartMode 名称（None / WorkerOnly / WorkerWithTray / WorkerWithUI），" +
                            $"收到：{request.Payload}");
                    }

                    return await RunAutoStartAsync(mode, token);

                case WorkerPipeContract.CommandUnregisterAutoStart:
                    return await RunAutoStartAsync(AutoStartMode.None, token);

                case WorkerPipeContract.CommandApplyTuning:
                    return await RunApplyTuningAsync(request.Payload, token);

                case WorkerPipeContract.CommandQuerySmuStatus:
                    return BuildSmuStatusResponse(_amd, _intel);

                case WorkerPipeContract.CommandQueryCapabilities:
                    return RunQueryCapabilities();

                case WorkerPipeContract.CommandQuerySmuSnapshot:
                    return await RunQuerySmuSnapshotAsync(token);

                case WorkerPipeContract.CommandQueryIntelTuning:
                    return await RunQueryIntelTuningAsync(token);

                case WorkerPipeContract.CommandApplyIntelTuning:
                    return await RunApplyIntelTuningAsync(request.Payload, token);

                case WorkerPipeContract.CommandQueryPowerLimit:
                    return RunQueryPowerLimit(_amd);

                case WorkerPipeContract.CommandApplyPowerLimit:
                    return RunApplyPowerLimit(_amd, request.Payload);

                case WorkerPipeContract.CommandQueryPlans:
                    return RunQueryPlans(request.Payload);

                case WorkerPipeContract.CommandQueryActivePlans:
                    return RunQueryActivePlans();

                case WorkerPipeContract.CommandSavePlan:
                    return await RunSavePlanAsync(request.Payload, token);

                case WorkerPipeContract.CommandDeletePlan:
                    return await RunDeletePlanAsync(request.Payload, token);

                case WorkerPipeContract.CommandRenamePlan:
                    return await RunRenamePlanAsync(request.Payload);

                case WorkerPipeContract.CommandApplyPlan:
                    return await RunApplyPlanAsync(request.Payload, token);

                case WorkerPipeContract.CommandQueryProcesses:
                    return await RunQueryProcessesAsync();

                case WorkerPipeContract.CommandClearAllSchedules:
                    return await RunClearAllSchedulesAsync(request.Payload, token);

                case WorkerPipeContract.CommandSnapshotLogs:
                    return RunSnapshotLogs();

                case WorkerPipeContract.CommandClearLogs:
                    return RunClearLogs();

                case WorkerPipeContract.CommandSaveSchedulingRule:
                    return await RunSaveScheduleRuleAsync(request.Payload, token);

                case WorkerPipeContract.CommandDeleteSchedulingRule:
                    return await RunDeleteScheduleRuleAsync(request.Payload, token);

                case WorkerPipeContract.CommandQuerySchedulingRules:
                    return RunQuerySchedulingRules();

                case WorkerPipeContract.CommandQueryMasks:
                    return RunQueryMasks();

                case WorkerPipeContract.CommandSaveMask:
                    return RunSaveMask(request.Payload);

                case WorkerPipeContract.CommandDeleteMask:
                    return RunDeleteMask(request.Payload);

                case WorkerPipeContract.CommandQueryMaskUsage:
                    return RunQueryMaskUsage(request.Payload);

                case WorkerPipeContract.CommandQueryCpuTopology:
                    return RunQueryCpuTopology();

                case WorkerPipeContract.CommandQueryScenarioRules:
                    return RunQueryScenarioRules();

                case WorkerPipeContract.CommandSaveScenarioRule:
                    return await RunSaveScenarioRuleAsync(request.Payload, token);

                case WorkerPipeContract.CommandDeleteScenarioRule:
                    return await RunDeleteScenarioRuleAsync(request.Payload, token);

                case WorkerPipeContract.CommandQueryScenarioState:
                    return RunQueryScenarioState();

                case WorkerPipeContract.CommandSetScenarioEnabled:
                    return RunSetScenarioEnabled(request.Payload);

                case WorkerPipeContract.CommandQueryPowerPolicy:
                    return RunQueryPowerPolicy(_power, request.Payload);

                case WorkerPipeContract.CommandApplyPowerPolicy:
                    return RunApplyPowerPolicy(_power, request.Payload, _watcher);

                case WorkerPipeContract.CommandRestorePowerDefaults:
                    return RunRestorePowerDefaults(_power, request.Payload);

                case WorkerPipeContract.CommandRestorePowerPrevious:
                    return RunRestorePowerPrevious(_power, request.Payload);

                case WorkerPipeContract.CommandImportPowerScheme:
                    return RunImportPowerScheme(_power, request.Payload);

                case WorkerPipeContract.CommandQueryPowerSchemes:
                    return RunQueryPowerSchemes(_power);

                case WorkerPipeContract.CommandSetActivePowerScheme:
                    return RunSetActivePowerScheme(_power, _plans, request.Payload);

                case WorkerPipeContract.CommandCreatePowerScheme:
                    return RunCreatePowerScheme(_power, request.Payload);

                case WorkerPipeContract.CommandRenamePowerScheme:
                    return RunRenamePowerScheme(_power, request.Payload);

                case WorkerPipeContract.CommandDeletePowerScheme:
                    return RunDeletePowerScheme(_power, request.Payload);

                case WorkerPipeContract.CommandQueryUiSettings:
                    return RunQueryUiSettings();

                case WorkerPipeContract.CommandSaveUiSettings:
                    return RunSaveUiSettings(request.Payload);

                case WorkerPipeContract.CommandQueryBootGuard:
                    return RunQueryBootGuard();

                case WorkerPipeContract.CommandResetTuningSafe:
                    return await RunResetTuningSafeAsync(token);

                case WorkerPipeContract.CommandFactoryReset:
                    return RunFactoryReset();

                default:
                    return new PipeResponse
                    {
                        Version = WorkerPipeContract.ProtocolVersion,
                        Success = false,
                        Message = $"未知命令：{request.Command}",
                        Payload = null
                    };
            }
        }

        private static PipeResponse Fail(string message) => new()
        {
            Version = WorkerPipeContract.ProtocolVersion,
            Success = false,
            Message = message,
            Payload = null
        };

        /// <summary>读一行，硬上限 MaxMessageBytes（512 KB）。</summary>
        private static async Task<string> ReadLineAsync(NamedPipeServerStream server, CancellationToken token)
        {
            byte[] buffer = new byte[4096];
            // 按需增长：ping 只有几十字节。
            using MemoryStream accumulated = new(4096);

            while (true)
            {
                int read = await server.ReadAsync(buffer, token);

                if (read == 0)
                    throw new IOException("对端在消息结束前关闭了管道");

                int newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
                int take = newline >= 0 ? newline : read;

                if (accumulated.Length + take > WorkerPipeContract.MaxMessageBytes)
                {
                    throw new IOException(
                        $"消息超过 {WorkerPipeContract.MaxMessageBytes} 字节上限");
                }

                accumulated.Write(buffer, 0, take);

                if (newline >= 0)
                {
                    // 一个连接只处理一条消息，换行后的字节丢弃。
                    return WorkerPipeContract.Utf8.GetString(
                        accumulated.GetBuffer(), 0, (int)accumulated.Length);
                }
            }
        }

        /// <summary>写一行并刷出；UTF-8 无 BOM。</summary>
        private static async Task WriteLineAsync(
            NamedPipeServerStream server,
            PipeResponse response,
            CancellationToken token)
        {
            string json = JsonSerializer.Serialize(response, IpcJsonContext.Default.PipeResponse);
            byte[] payload = WorkerPipeContract.Utf8.GetBytes(json + "\n");

            await server.WriteAsync(payload, token);
            await server.FlushAsync(token);
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            try
            {
                try
                {
                    _stopToken?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                Task? loop = _acceptLoop;
                if (loop is null)
                    return;

                // 5 秒上限；超时只记 Warn，不阻塞进程退出。
                Task finished = await Task.WhenAny(
                    loop,
                    Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None));

                if (!ReferenceEquals(finished, loop))
                {
                    _log.Warn("管道接受循环未在 5 秒内退出");
                    return;
                }

                try
                {
                    await loop;
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _log.Warn($"管道接受循环退出时异常：{ex.Message}");
                }
            }
            finally
            {
                _stopToken?.Dispose();
                _stopToken = null;
            }
        }
    }
}
