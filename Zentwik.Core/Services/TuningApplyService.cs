using System;
using System.Collections.Generic;
using System.Linq;
using Zentwik.Core.Helpers;

namespace Zentwik.Core.Services
{
    /// <summary>把已保存的调校写回 SMU 的结果。</summary>
    public sealed class TuningApplyOutcome
    {
        /// <summary>没有执行写入（开关关闭，或根本没有保存过配置）。</summary>
        public bool Skipped { get; init; }

        /// <summary>跳过的原因。Skipped 为 true 时有值。</summary>
        public string SkipReason { get; init; } = string.Empty;

        public bool CurveOptimizerApplied { get; set; }
        public bool FMaxApplied { get; set; }
        public bool PowerLimitApplied { get; set; }
        public bool IntelApplied { get; set; }

        /// <summary>执行了写入且没有任何失败项。</summary>
        public bool AnythingApplied =>
            CurveOptimizerApplied || FMaxApplied || PowerLimitApplied || IntelApplied;

        public bool Success => !Skipped && Errors.Count == 0 && AnythingApplied;

        public List<string> Errors { get; } = new();

        /// <summary>一句话摘要，用于界面状态行。</summary>
        public string Summary => Skipped
            ? SkipReason
            : (Errors.Count == 0
                ? string.Empty
                : string.Join("；", Errors));
    }

    /// <summary>
    /// 「把上次保存的调校重新写进 SMU」这一件事的唯一实现。
    ///
    /// 以前这段逻辑只长在 <see cref="SilentModeRunner"/> 里，也就是只有
    /// 开机计划任务拉起的 <c>-silent</c> 进程会执行。用户双击图标正常启动 GUI 时
    /// 走到的是另一条分支，只 Load 不写入 —— 于是设置页里的
    /// 「启动时自动应用调校」开关在最常见的启动方式下完全不起作用。
    /// 两条路径现在共用本类。
    /// </summary>
    public class TuningApplyService
    {
        private readonly ILogService _log;
        private readonly IUiSettingsStore _settings;
        private readonly ITuningStore _tuning;
        private readonly IAmdTuningChannel _smu;
        private readonly IIntelTuningChannel? _intel;
        private readonly IBootGuard? _bootGuard;

        public TuningApplyService(
            ILogService log,
            IUiSettingsStore settings,
            ITuningStore tuning,
            IAmdTuningChannel smu,
            IBootGuard? bootGuard = null,
            IIntelTuningChannel? intel = null)
        {
            ArgumentNullException.ThrowIfNull(log);
            _log = log;
            ArgumentNullException.ThrowIfNull(settings);
            _settings = settings;
            ArgumentNullException.ThrowIfNull(tuning);
            _tuning = tuning;
            ArgumentNullException.ThrowIfNull(smu);
            _smu = smu;

            // 可选：单测直接 new 这个服务时不需要为了护栏去搭一套路径。
            _bootGuard = bootGuard;
            _intel = intel;
        }

        /// <summary>最近一次执行结果，供调校页在加载后显示。</summary>
        public TuningApplyOutcome? LastOutcome { get; private set; }

        /// <summary>
        /// 读取 tuning.json 并写回 SMU。全程可抛异常已内部兜住，返回值里带失败明细。
        /// 调用方决定要不要弹窗（静默模式不弹，GUI 模式弹）。
        /// </summary>
        /// <param name="ignoreStartupGate">
        /// true 表示忽略「启动时自动应用调校」开关。启动流程用默认值 false（尊重用户开关）；
        /// 用户在调校页点「应用」属于**显式操作**，传 true —— 否则关掉那个开关的用户
        /// 会发现按钮点了没反应，而界面只显示一句「已关闭，本次未写入」。
        /// </param>
        public TuningApplyOutcome ApplyFromStore(bool ignoreStartupGate = false)
        {
            _tuning.Load();
            _settings.Load();

            TuningProfile profile = _tuning.Profile;
            int[] margins = profile.CurveOptimizer ?? Array.Empty<int>();
            uint fMax = profile.FMaxMHz;
            PowerLimitRequest? powerLimit = profile.PowerLimit;
            IntelTuningBlock? intel = profile.Intel;

            bool hasCo = margins.Length > 0 && margins.Any(v => v != int.MinValue);
            bool hasFMax = fMax > 0;
            bool hasPowerLimit = powerLimit is { IsEmpty: false };
            bool hasIntel = intel is { IsEmpty: false };

            // 平台不匹配不是失败，也不是「没配置」；单独给出原因，避免日志把 Intel 机器报成写入失败。
            if ((hasCo || hasFMax || hasPowerLimit) && _smu.Status == TuningChannelStatus.NotSupported)
                return Skip(_smu.LastError ?? "当前平台的调校通道不适用");

            if (hasIntel && (_intel is null || _intel.Status == TuningChannelStatus.NotSupported))
                return Skip(_intel?.LastError ?? "当前平台的 Intel 调校通道不适用");

            // 跳过也算一次结果：调校页要靠它显示「本次启动未应用 + 原因」，
            // 否则用户无从区别「应用失败」和「压根没尝试」。
            if (!ignoreStartupGate && !_settings.Settings.ApplyTuningOnStartup)
                return Skip("「启动时自动应用调校」已关闭，本次未写入 SMU");

            if (!hasCo && !hasFMax && !hasPowerLimit && !hasIntel)
                return Skip("没有已保存的调校，本次未写入 SMU");

            TuningApplyOutcome outcome = new();
            Write(margins, fMax, powerLimit, intel, hasCo, hasFMax, hasPowerLimit, hasIntel, outcome);
            return Record(outcome);
        }

        /// <summary>跳过也要留下结果，让界面能区分「应用失败」和「压根没尝试」。</summary>
        private TuningApplyOutcome Skip(string reason) =>
            Record(new TuningApplyOutcome { Skipped = true, SkipReason = reason });

        private TuningApplyOutcome Record(TuningApplyOutcome outcome)
        {
            LastOutcome = outcome;
            return outcome;
        }

        /// <summary>执行 SMU 写入（CO / FMax / 功耗墙）。失败明细写进 outcome，不向外抛。</summary>
        private void Write(
            int[] margins,
            uint fMax,
            PowerLimitRequest? powerLimit,
            IntelTuningBlock? intel,
            bool hasCo,
            bool hasFMax,
            bool hasPowerLimit,
            bool hasIntel,
            TuningApplyOutcome outcome)
        {
            // Intel 平台上 AMD 通道就不适用，不为它等 60 秒。
            bool amdWanted = hasCo || hasFMax || hasPowerLimit;
            bool amdReady = amdWanted
                && _smu.Status != TuningChannelStatus.NotSupported
                && _smu.WaitForAvailability(60);

            if (amdWanted && !amdReady)
            {
                string reason = _smu.LastError ?? "PawnIO 未加载（60 秒内未就绪）";
                outcome.Errors.Add($"{reason}，跳过调校写入");
                _log.Error($"应用调校：{reason}，跳过写入");

                if (!hasIntel)
                    return;
            }

            IAmdTuningChannel reader = _smu;

            if (amdReady)
            {
                _log.Info(
                    $"启动应用调校：读取到已保存配置，CO {margins.Length} 核" +
                    (hasFMax ? $"，FMax {fMax} MHz" : "，未设置 FMax"));

                // ReadSnapshot 会填充写入所需的拓扑（核心数 / 每 CCD 核数）
                try
                {
                    SmuSnapshot snapshot = reader.ReadSnapshot();
                    if (!snapshot.Success)
                    {
                        _log.Error(
                            $"启动应用调校：SMU 探测失败（{snapshot.Error}），继续尝试写入");
                    }
                }
                catch (Exception ex)
                {
                    _log.Warn($"启动应用调校：SMU 探测异常（继续尝试写入）：{ex.Message}");
                }
            }

            // ---------- 护栏：写硬件之前先落标记 ----------
            // 从这一行起真的会改硬件。标记必须在第一次写入之前就已落盘：
            // 之后机器若蓝屏 / 断电 / 卡在写入里，进程没机会写任何「我失败了」的记录，
            // 下次启动只能靠这个标记判断「上次没走完」。
            _bootGuard?.BeginWrite();

            // ---------- CO ----------
            if (amdReady && hasCo)
            {
                // 补齐到实际核心数：配置文件可能来自核心数不同的机器
                int coreCount = reader.CoreCount > 0 ? reader.CoreCount : margins.Length;
                int[] values = new int[coreCount];
                for (int i = 0; i < coreCount; i++)
                    values[i] = i < margins.Length ? margins[i] : 0;

                try
                {
                    SmuWriteResult co = reader.WriteCurveOptimizer(values);

                    if (co.AllSucceeded)
                    {
                        outcome.CurveOptimizerApplied = true;
                        _log.Info($"启动应用调校：CO {co.Applied.Count} 核写入并回读一致");
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(co.Fatal))
                            outcome.Errors.Add($"CO 写入致命错误：{co.Fatal}");
                        if (co.WriteFailed.Count > 0)
                            outcome.Errors.Add($"CO 被拒核心：{string.Join(", ", co.WriteFailed)}");
                        if (co.VerifyFailed.Count > 0)
                            outcome.Errors.Add($"CO 回读不一致核心：{string.Join(", ", co.VerifyFailed)}");

                        _log.Error("启动应用调校：CO 写入未完全成功（详见上方明细）");
                    }
                }
                catch (Exception ex)
                {
                    outcome.Errors.Add($"CO 写入异常：{ex.Message}");
                    _log.Error($"启动应用调校：CO 写入异常：{ex.Message}");
                }
            }

            // ---------- FMax ----------
            if (amdReady && hasFMax)
            {
                try
                {
                    SmuFMaxResult fm = reader.WriteFMax(fMax);
                    if (fm.AllSucceeded)
                    {
                        outcome.FMaxApplied = true;
                        _log.Info($"启动应用调校：FMax {fm.ReadBack} MHz 写入并回读一致");
                    }
                    else
                    {
                        outcome.Errors.Add(fm.Fatal != null
                            ? $"FMax 写入失败：{fm.Fatal}"
                            : $"FMax 回读不一致（请求 {fm.Requested}，回读 {fm.ReadBack}）");

                        _log.Error(
                            fm.Fatal != null
                                ? $"启动应用调校：FMax 写入失败：{fm.Fatal}"
                                : $"启动应用调校：FMax 回读不一致（请求 {fm.Requested}，回读 {fm.ReadBack}）");
                    }
                }
                catch (Exception ex)
                {
                    outcome.Errors.Add($"FMax 写入异常：{ex.Message}");
                    _log.Error($"启动应用调校：FMax 写入异常：{ex.Message}");
                }
            }

            // ---------- 功耗墙 ----------
            // DPTC 是会话级：固件重启就复位，所以每次开机都得重新下发一次，
            // 与 CO / FMax 一样靠这里「再来一遍」。
            if (amdReady && hasPowerLimit)
            {
                try
                {
                    PowerLimitResult limits = reader.ApplyPowerLimits(powerLimit!);

                    if (limits.Fatal is not null)
                    {
                        outcome.Errors.Add($"功耗墙写入失败：{limits.Fatal}");
                        _log.Error($"启动应用调校：功耗墙写入失败：{limits.Fatal}");
                    }
                    else
                    {
                        // 只有「没落地」算失败：固件折算过的项值确实变了，不能报失败。
                        List<string> rejected = limits.Items
                            .Where(i => i.State == PowerLimitState.Rejected)
                            .Select(i => i.Detail ?? i.Item)
                            .ToList();

                        if (rejected.Count > 0)
                        {
                            outcome.Errors.Add($"功耗墙：{string.Join("，", rejected)}");
                            _log.Error($"启动应用调校：功耗墙未完全落地（{string.Join("，", rejected)}）");
                        }
                        else
                        {
                            outcome.PowerLimitApplied = true;
                            _log.Info($"启动应用调校：功耗墙 {limits.Items.Count} 项写入");
                        }
                    }
                }
                catch (Exception ex)
                {
                    outcome.Errors.Add($"功耗墙写入异常：{ex.Message}");
                    _log.Error($"启动应用调校：功耗墙写入异常：{ex.Message}");
                }
            }

            // ---------- Intel 调校 ----------
            if (hasIntel)
            {
                try
                {
                    if (_intel is null || !_intel.WaitForAvailability(60))
                    {
                        string reason = _intel?.LastError ?? "Intel MSR 通道未就绪";
                        outcome.Errors.Add($"Intel 调校写入失败：{reason}");
                        _log.Error($"启动应用调校：{reason}");
                    }
                    else
                    {
                        IntelTuningResult result = _intel.ApplyIntelTuning(intel!.ToRequest());

                        if (result.Fatal is not null)
                        {
                            outcome.Errors.Add($"Intel 调校写入失败：{result.Fatal}");
                            _log.Error($"启动应用调校：Intel 调校写入失败：{result.Fatal}");
                        }
                        else if (result.Failures.Count > 0)
                        {
                            outcome.Errors.Add($"Intel 调校：{string.Join("，", result.Failures)}");
                            _log.Error($"启动应用调校：Intel 调校未完全落地（{string.Join("，", result.Failures)}）");
                        }
                        else
                        {
                            outcome.IntelApplied = true;
                            _log.Info("启动应用调校：Intel 调校写入并回读一致");
                        }
                    }
                }
                catch (Exception ex)
                {
                    outcome.Errors.Add($"Intel 调校写入异常：{ex.Message}");
                    _log.Error($"启动应用调校：Intel 调校写入异常：{ex.Message}");
                }
            }

            // 走到这里说明写入流程已经跑完（成功或失败都算安全落地）：
            // 失败不计数 —— 砖的定义是「机器起不来」，不是「参数被拒」。
            _bootGuard?.MarkHealthy();
        }
    }
}
