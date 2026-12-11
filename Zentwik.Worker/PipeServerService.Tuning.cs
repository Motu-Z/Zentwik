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
        /// <summary><c>reset-tuning-safe</c>：CO 归零、FMax 回基线并下发一次。</summary>
        internal async Task<PipeResponse> RunResetTuningSafeAsync(CancellationToken token)
        {
            try
            {
                TuningApplyOutcome outcome = await Task.Run(
                    () =>
                    {
                        _tuningStore.Load();
                        _tuningStore.ResetToFactory();
                        return _tuningApply.ApplyFromStore(ignoreStartupGate: true);
                    },
                    token).ConfigureAwait(false);

                return BuildApplyTuningResponse(outcome);
            }
            catch (Exception ex)
            {
                _log.Warn($"恢复默认安全参数异常：{ex.GetType().Name}: {ex.Message}");
                return Fail($"恢复默认安全参数失败：{ex.Message}");
            }
        }

        /// <summary><c>factory-reset</c>：清空方案 / 规则 / 掩码 / 场景 / 日志并重置设置。</summary>
        internal PipeResponse RunFactoryReset()
        {
            try
            {
                foreach (PlanKind kind in new[] { PlanKind.Tuning, PlanKind.Scheduling, PlanKind.Power })
                {
                    IReadOnlyList<PlanEntry> plans = _plans.Items(kind);

                    // 倒序删：正序删会让每次 Delete 后的索引与快照错位。
                    for (int i = plans.Count - 1; i >= 0; i--)
                        _plans.Delete(kind, plans[i].Id);
                }

                IReadOnlyList<ScenarioRule> rules = _scenarios.Rules;

                for (int i = rules.Count - 1; i >= 0; i--)
                    _scenarios.Delete(rules[i].Id);

                _masks.ResetToFactory();
                SeedMaskPresets();
                _scheduling.Save(Array.Empty<ScheduleRule>());
                _tuningStore.ResetToFactory();
                _settings.ResetToFactory();

                _watcher.Start();

                // 参数已重置为安全值，护栏计数要清零，否则界面仍显示「已拦截」。
                _bootGuard.MarkHealthy();

                if (_settings.Settings.SmartHibernateAware)
                    _sleepWatcher.Start();
                else
                    _sleepWatcher.Stop();

                try
                {
                    _tuningApply.ApplyFromStore(ignoreStartupGate: true);
                }
                catch (Exception ex)
                {
                    _log.Warn($"清除后下发安全参数失败：{ex.Message}");
                }

                RunClearLogs();

                return new PipeResponse
                {
                    Version = WorkerPipeContract.ProtocolVersion,
                    Success = true,
                    Message = "已清除全部用户数据",
                    Payload = null
                };
            }
            catch (Exception ex)
            {
                _log.Warn($"清除用户数据异常：{ex.GetType().Name}: {ex.Message}");
                return Fail($"清除全部用户数据失败：{ex.Message}");
            }
        }

        internal const string ApplyStatusApplied = "applied";
        internal const string ApplyStatusSkipped = "skipped";
        internal const string ApplyStatusFailed = "failed";

        /// <summary>save-profile-tuning 只写盘不下发时的状态字。</summary>
        internal const string SavedStatus = "saved";

        /// <summary>应用调校：空 Payload 按盘上 tuning.json 应用，非空为方案 Id。</summary>
        internal async Task<PipeResponse> RunApplyTuningAsync(string? payload, CancellationToken token)
        {
            if (!string.IsNullOrEmpty(payload))
                return await RunApplyTuningByIdAsync(payload, token);

            try
            {
                // ApplyFromStore 最长阻塞 60 秒，必须离开接受循环。
                TuningApplyOutcome outcome = await Task.Run(
                    () =>
                    {
                        _tuningStore.Load();
                        return _tuningApply.ApplyFromStore(ignoreStartupGate: true);
                    },
                    token).ConfigureAwait(false);

                return BuildApplyTuningResponse(outcome);
            }
            catch (Exception ex)
            {
                _log.Warn($"应用调校异常：{ex.GetType().Name}: {ex.Message}");

                return new PipeResponse
                {
                    Version = WorkerPipeContract.ProtocolVersion,
                    Success = false,
                    Message = $"应用调校异常：{ex.Message}",
                    Payload = ApplyStatusFailed
                };
            }
        }

        /// <summary>TuningApplyOutcome → 管道响应；三态靠状态字区分。</summary>
        internal static PipeResponse BuildApplyTuningResponse(TuningApplyOutcome outcome)
        {
            string status = outcome.Skipped
                ? ApplyStatusSkipped
                : outcome.Success ? ApplyStatusApplied : ApplyStatusFailed;

            string message;
            if (outcome.Skipped)
            {
                message = string.IsNullOrEmpty(outcome.SkipReason)
                    ? "本次未写入 SMU（未给出原因）"
                    : outcome.SkipReason;
            }
            else if (outcome.Success)
            {
                List<string> parts = new();
                if (outcome.CurveOptimizerApplied)
                    parts.Add("CO");
                if (outcome.FMaxApplied)
                    parts.Add("FMax");
                if (outcome.PowerLimitApplied)
                    parts.Add("功耗墙");
                if (outcome.IntelApplied)
                    parts.Add("Intel 调校");

                message = parts.Count > 0
                    ? $"已写入 SMU：{string.Join(" + ", parts)}"
                    : "已写入 SMU";
            }
            else
            {
                message = string.IsNullOrEmpty(outcome.Summary)
                    ? "SMU 写入未完成（无明细）"
                    : outcome.Summary;
            }

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = outcome.Success,
                Message = message,
                Payload = status
            };
        }

        private async Task<PipeResponse> RunQueryIntelTuningAsync(CancellationToken token)
        {
            try
            {
                IntelTuningSnapshot snapshot = await Task.Run(
                    () => _intel.ReadIntelTuning(),
                    token).ConfigureAwait(false);

                return BuildIntelTuningResponse(snapshot);
            }
            catch (Exception ex)
            {
                _log.Warn($"读取 Intel 调校异常：{ex.GetType().Name}: {ex.Message}");
                return Fail($"读取 Intel 调校失败：{ex.Message}");
            }
        }

        /// <summary>Intel 读数 → 管道响应。可用性走 Payload，不压平 Success。</summary>
        internal static PipeResponse BuildIntelTuningResponse(IntelTuningSnapshot snapshot)
        {
            IntelTuningPayload payload = new()
            {
                Available = snapshot.Success,
                Error = snapshot.Error,
                CoreMilliVolts = snapshot.CoreMilliVolts,
                GpuMilliVolts = snapshot.GpuMilliVolts,
                CacheMilliVolts = snapshot.CacheMilliVolts,
                Ratios = snapshot.Ratios.Length > 0 ? snapshot.Ratios : null,
                Pl1Watts = snapshot.Pl1Watts,
                Pl2Watts = snapshot.Pl2Watts,
                TauSeconds = snapshot.TauSeconds
            };

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = snapshot.Success,
                Message = snapshot.Success
                    ? "已读取 Intel 调校"
                    : snapshot.Error ?? "读取 Intel 调校失败",
                Payload = JsonSerializer.Serialize(payload, IpcJsonContext.Default.IntelTuningPayload)
            };
        }

        private async Task<PipeResponse> RunApplyIntelTuningAsync(string? payload, CancellationToken token)
        {
            ApplyIntelTuningPayload? request;
            try
            {
                request = string.IsNullOrWhiteSpace(payload)
                    ? new ApplyIntelTuningPayload()
                    : JsonSerializer.Deserialize(payload, IpcJsonContext.Default.ApplyIntelTuningPayload);
            }
            catch (JsonException)
            {
                return Fail("应用 Intel 调校失败：请求格式不合法");
            }

            if (request is null)
                return Fail("应用 Intel 调校失败：请求为空");

            try
            {
                IntelTuningResult result = await Task.Run(
                    () => _intel.ApplyIntelTuning(new IntelTuningRequest
                    {
                        CoreMilliVolts = request.CoreMilliVolts,
                        GpuMilliVolts = request.GpuMilliVolts,
                        CacheMilliVolts = request.CacheMilliVolts,
                        Ratios = request.Ratios,
                        Pl1Watts = request.Pl1Watts,
                        Pl2Watts = request.Pl2Watts,
                        TauSeconds = request.TauSeconds,
                        RestoreBaseline = request.Restore
                    }),
                    token).ConfigureAwait(false);

                IntelTuningSnapshot after = await Task.Run(
                    () => _intel.ReadIntelTuning(),
                    token).ConfigureAwait(false);

                PipeResponse response = BuildIntelTuningResponse(after);

                if (!result.AllSucceeded)
                {
                    string reason = result.Fatal ?? string.Join("；", result.Failures);
                    return new PipeResponse
                    {
                        Version = WorkerPipeContract.ProtocolVersion,
                        Success = false,
                        Message = $"应用 Intel 调校失败：{reason}",
                        Payload = response.Payload
                    };
                }

                return new PipeResponse
                {
                    Version = WorkerPipeContract.ProtocolVersion,
                    Success = true,
                    Message = "Intel 调校已写入",
                    Payload = response.Payload
                };
            }
            catch (Exception ex)
            {
                _log.Error($"应用 Intel 调校异常：{ex}");
                return Fail($"应用 Intel 调校失败：{ex.Message}");
            }
        }

        /// <summary>查询两条调校通道的就绪状态；查询成功与通道可用分开表达。</summary>
        internal static PipeResponse BuildSmuStatusResponse(IAmdTuningChannel amd, IIntelTuningChannel intel)
        {
            SmuStatusPayload status = new()
            {
                Available = amd.IsAvailable,
                Error = amd.IsAvailable ? null : amd.LastError,
                Vendor = CpuVendorNames.ToName(CpuVendorProbe.Detect()),
                IntelTuning = intel.IsAvailable,
                Elevated = ProcessElevation.IsElevated()
            };

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = status.Available ? "SMU 可用" : "SMU 不可用",
                // 必须走源生成上下文：反射重载会触发 IL2026 / IL3050（Core 开了 IsAotCompatible）。
                Payload = JsonSerializer.Serialize(status, IpcJsonContext.Default.SmuStatusPayload)
            };
        }

        /// <summary>query-capabilities：模块清单与能力快照。只读内存，不碰硬件。</summary>
        internal PipeResponse RunQueryCapabilities()
        {
            CapabilitySnapshotPayload payload = CapabilitySnapshotPayload.From(_capabilities.CreateSnapshot());

            int usable = 0;
            foreach (CapabilityInfoPayload capability in payload.Capabilities)
            {
                if (capability.Usable)
                    usable++;
            }

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = $"{payload.Modules.Count} 个模块，{usable} 项能力可用",
                Payload = JsonSerializer.Serialize(payload, IpcJsonContext.Default.CapabilitySnapshotPayload)
            };
        }

        /// <summary>从硬件读回当前调校值；只读，不写 SMU。</summary>
        private async Task<PipeResponse> RunQuerySmuSnapshotAsync(CancellationToken token)
        {
            try
            {
                SmuSnapshot snapshot = await Task.Run(
                    () => _amd.ReadSnapshot(),
                    token).ConfigureAwait(false);

                return BuildSmuSnapshotResponse(snapshot);
            }
            catch (Exception ex)
            {
                _log.Warn($"读取 SMU 快照异常：{ex.GetType().Name}: {ex.Message}");

                return new PipeResponse
                {
                    Version = WorkerPipeContract.ProtocolVersion,
                    Success = false,
                    Message = $"读取 SMU 快照异常：{ex.Message}",
                    Payload = null
                };
            }
        }

        /// <summary>query-power-limit：读当前生效的功耗上限，只读。</summary>
        internal static PipeResponse RunQueryPowerLimit(IAmdTuningChannel amd)
        {
            PowerLimitSnapshot snapshot = amd.ReadPowerLimits();

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,

                // 查询本身成功了：读不到上限是快照的内容，不是查询失败。
                Success = true,
                Message = snapshot.Supported
                    ? $"短时 {Watts(snapshot.FastWatts)}，长时 {Watts(snapshot.SlowWatts)}"
                    : snapshot.Error ?? "读不到功耗上限",
                Payload = JsonSerializer.Serialize(snapshot, IpcJsonContext.Default.PowerLimitSnapshot)
            };
        }

        /// <summary>apply-power-limit：逐项写、逐项报；FAST / SLOW 写后回读核对。</summary>
        internal static PipeResponse RunApplyPowerLimit(IAmdTuningChannel amd, string? payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return Fail(PowerLimitsEmptyMessage);

            PowerLimitRequest? request;
            try
            {
                request = JsonSerializer.Deserialize(payload, IpcJsonContext.Default.PowerLimitRequest);
            }
            catch (JsonException ex)
            {
                return Fail($"请求格式错误：{ex.Message}");
            }

            if (request is null || request.IsEmpty)
                return Fail(PowerLimitsEmptyMessage);

            PowerLimitResult result = amd.ApplyPowerLimits(request);

            if (result.Fatal is not null)
                return Fail(result.Fatal);

            // 只有「没落地」才算失败；固件折算过的项值确实变了，不能报成功也不能报失败。
            List<string> rejected = new();
            bool diverged = false;

            foreach (PowerLimitItem item in result.Items)
            {
                if (item.State == PowerLimitState.Rejected)
                    rejected.Add(item.Detail ?? item.Item);
                else if (item.State == PowerLimitState.Diverged)
                    diverged = true;
            }

            string message = rejected.Count > 0
                ? string.Join("，", rejected)
                : diverged
                    ? "已写入，固件按自身比例折算，以回读值为准"
                    : $"已写入 {result.Items.Count} 项功耗上限";

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = rejected.Count == 0,
                Message = message,
                Payload = JsonSerializer.Serialize(result, IpcJsonContext.Default.PowerLimitResult)
            };
        }

        private const string PowerLimitsEmptyMessage = "没有给出要修改的功耗上限";

        private static string Watts(int? value) => value is int watts ? $"{watts} W" : "读不到";

        /// <summary>SmuSnapshot → 管道响应。</summary>
        internal static PipeResponse BuildSmuSnapshotResponse(SmuSnapshot snapshot)
        {
            if (!snapshot.Success)
            {
                return new PipeResponse
                {
                    Version = WorkerPipeContract.ProtocolVersion,
                    Success = false,
                    Message = string.IsNullOrEmpty(snapshot.Error)
                        ? "读取 SMU 快照失败（未提供原因）"
                        : snapshot.Error,
                    Payload = null
                };
            }

            TuningSnapshotPayload payload = new()
            {
                CoreMargins = snapshot.CoreMargins,
                FMaxMHz = snapshot.FMaxMHz,

                // 可写范围随快照给出：滑块区间必须与驱动侧校验一致。
                FMaxMinMHz = SmuReader.FMaxMin,
                FMaxMaxMHz = SmuReader.FMaxMax,

                Error = snapshot.Error
            };

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = $"已读取 {payload.CoreMargins.Length} 核",
                Payload = JsonSerializer.Serialize(payload, IpcJsonContext.Default.TuningSnapshotPayload)
            };
        }
    }
}
