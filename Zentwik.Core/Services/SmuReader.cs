using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Zentwik.Core.Helpers;
using Zentwik.Core.Smu;

namespace Zentwik.Core.Services
{
    /// <summary>AMD SMU 通道：只读探测 + 受控写入。</summary>
    public sealed class SmuReader : IAmdTuningChannel
    {
        private readonly ILogService _log;

        /// <summary>接管前值。null 时只是界面不显示系统值，不影响读写。</summary>
        private readonly PowerLimitBaselineStore? _baseline;

        private SmuSession? _session;

        private uint _coresPerCcd;
        private int _coreCount;

        /// <summary>SMU 邮箱是进程级硬件资源，锁不随实例走。</summary>
        private static readonly object _syncRoot = new();

        /// <summary>首次访问才打开设备：解析容器不等于碰硬件。</summary>
        private readonly Lazy<bool> _initialized;

        private bool _available;
        private TuningChannelStatus _status = TuningChannelStatus.Unknown;

        /// <summary>初始化或读取失败的原因。</summary>
        public string? LastError { get; private set; }

        /// <summary>探测到的物理核心数（未探测时为 0）。</summary>
        public int CoreCount => _coreCount;

        /// <summary>每 CCD 的核心数（未探测时回退为 8，安全默认值）。</summary>
        public uint CoresPerCcd => _coresPerCcd == 0 ? 8u : _coresPerCcd;

        /// <summary>本进程累计创建的会话数，正常为 1。</summary>
        private static int _createdCount;

        internal static int CreatedCount => Volatile.Read(ref _createdCount);

        public CpuVendor Vendor => CpuVendor.Amd;

        public TuningChannelStatus Status
        {
            get
            {
                EnsureInitialized();
                return _status;
            }
        }

        /// <summary>PawnIO 驱动与管理员权限是否就绪。首次读取触发一次探测。</summary>
        public bool IsAvailable
        {
            get
            {
                EnsureInitialized();
                return _available;
            }
        }

        /// <summary>只读取已探测到的每 CCD 核心数，不触发探测。</summary>
        public uint PeekCoresPerCcdRaw() => _coresPerCcd;

        /// <summary>创建实例。构造不碰硬件：PawnIO 驱动缺失或未提权时， 首次访问 IsAvailable 以 false 返回，原因在 LastError。</summary>
        public SmuReader(ILogService log, PowerLimitBaselineStore? baseline = null)
        {
            ArgumentNullException.ThrowIfNull(log);

            _log = log;
            _baseline = baseline;
            _initialized = new Lazy<bool>(Initialize, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        private static string ModulePath => Path.Combine(AppContext.BaseDirectory, "PawnIO", "RyzenSMU.bin");

        private void EnsureInitialized()
        {
            _ = _initialized.Value;
        }

        /// <summary>打开设备并验证 SMU 应答。返回值无含义，用 <see cref="Lazy{T}"/> 保证只跑一次。</summary>
        private bool Initialize()
        {
            try
            {
                if (!File.Exists(ModulePath))
                {
                    _available = false;
                    _status = TuningChannelStatus.DriverUnavailable;
                    LastError = "RyzenSMU 模块文件缺失（PawnIO\\RyzenSMU.bin）";
                    _log.Warn(LastError);
                    return false;
                }

                _session = SmuSession.TryOpen(ModulePath);
                Interlocked.Increment(ref _createdCount);

                if (_session is null)
                {
                    _available = false;
                    _status = TuningChannelStatus.DriverUnavailable;
                    LastError = "PawnIO 设备不可用（驱动未安装或无管理员权限）";
                    return false;
                }

                bool responding;
                try
                {
                    responding = _session.TryTestMessage();
                }
                catch (Exception ex)
                {
                    responding = false;
                    LastError = ex.Message;
                }

                if (!responding)
                {
                    _available = false;
                    _status = TuningChannelStatus.ProbeFailed;
                    LastError ??= "SMU 未应答测试消息（驱动可能尚未就绪）";
                    _log.Warn(LastError);
                    return false;
                }

                _available = true;
                _status = TuningChannelStatus.Ready;
                LastError = null;
                _log.Info($"SMU 初始化成功：{_session.Cpu.Name} ({_session.Cpu.CodeName})");
                return true;
            }
            catch (Exception ex)
            {
                _available = false;
                _status = TuningChannelStatus.ProbeFailed;
                LastError = ex.Message;
                _log.Error($"SMU 初始化失败：{ex}");
                return false;
            }
        }

        /// <summary>等待 PawnIO 驱动就绪（自启 / 静默场景专用）。</summary>
        /// <param name="maxSeconds">最长等待秒数（默认 60）。</param>
        /// <param name="token">取消令牌：关机或用户放弃时可中断等待，不拖住后台线程。</param>
        public bool WaitForAvailability(int maxSeconds = 60, CancellationToken token = default)
        {
            if (IsAvailable)
                return true;

            // 通道不适用或模块文件缺失时重试没有意义，直接返回。
            if (_status == TuningChannelStatus.NotSupported)
                return false;

            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < maxSeconds)
            {
                if (token.IsCancellationRequested)
                    return false;

                // 只是重新探测，不重建 Cpu、不 Dispose 任何东西。
                RetryAvailabilityProbe();

                if (IsAvailable)
                    return true;

                // 用可取消的等待代替 Thread.Sleep：驱动常在几十毫秒内就绪，
                // 固定睡满 1 秒会让首次写入白白延后。250ms 轮询兼顾响应与开销。
                if (token.WaitHandle.WaitOne(250))
                    return false;
            }

            _log.Error($"PawnIO 未加载（{maxSeconds} 秒内未就绪）");
            return false;
        }

        /// <summary>重新探测可用性。</summary>
        private void RetryAvailabilityProbe()
        {
            if (_session is null)
            {
                _session = SmuSession.TryOpen(ModulePath);
                Interlocked.Increment(ref _createdCount);

                if (_session is null)
                {
                    _status = TuningChannelStatus.DriverUnavailable;
                    LastError = "PawnIO 设备不可用";
                    return;
                }
            }

            try
            {
                if (_session.TryTestMessage())
                {
                    _available = true;
                    _status = TuningChannelStatus.Ready;
                    LastError = null;
                    return;
                }

                _status = TuningChannelStatus.ProbeFailed;
                LastError = "SMU 未应答测试消息";
            }
            catch (Exception ex)
            {
                _status = TuningChannelStatus.ProbeFailed;
                LastError = ex.Message;
            }
        }

        /// <summary>执行一次完整的只读探测。</summary>
        public SmuSnapshot ReadSnapshot()
        {
            SmuSnapshot snapshot = new();
            if (_session is null || !IsAvailable)
            {
                snapshot.Success = false;
                snapshot.Error = LastError ?? "SMU 未初始化";
                return snapshot;
            }

            // 与遥测刷新 / 写入串行化，避免争抢 PCI 总线
            lock (_syncRoot)
            {
                return ReadSnapshotCore(snapshot);
            }
        }

        private SmuSnapshot ReadSnapshotCore(SmuSnapshot snapshot)
        {
            try
            {
                SmuSession session = _session!;
                CpuIdentity info = session.Cpu;

                snapshot.CpuName = info.Name;
                snapshot.CodeName = info.CodeName;
                snapshot.Family = $"0x{info.FamilyId:X2}";
                snapshot.SmuType = info.Family.ToString();
                snapshot.Ccds = (uint)info.Ccds;
                snapshot.Cores = (uint)info.LogicalCores;
                snapshot.PhysicalCores = (uint)info.PhysicalCores;
                snapshot.ThreadsPerCore = (uint)info.ThreadsPerCore;

                snapshot.SmuVersion = SmuVersionString();

                uint coresPerCcd = (uint)info.CoresPerCcd;
                if (coresPerCcd == 0)
                    coresPerCcd = 8;

                _log.Info(
                    $"CPU：{snapshot.CpuName}（{snapshot.CodeName} · {snapshot.SmuType} · SMU {snapshot.SmuVersion}）· " +
                    $"{snapshot.PhysicalCores} 个物理核心 · {snapshot.Cores} 个逻辑处理器 · {snapshot.Ccds} 个 CCD");

                int coreCount = info.PhysicalCores;
                snapshot.CoreMargins = new int[coreCount];
                int okCount = 0;
                for (int i = 0; i < coreCount; i++)
                {
                    (uint core, uint ccd, uint ccx) = SplitCore(i);
                    uint? margin = session.GetMargin(core, ccd, ccx);
                    if (margin.HasValue)
                    {
                        // SMU 返回无符号计数，取负视角即为 CO 值（负数 = 降压）
                        snapshot.CoreMargins[i] = unchecked((int)margin.Value);
                        okCount++;
                    }
                    else
                    {
                        snapshot.CoreMargins[i] = int.MinValue; // 读取失败或被熔断禁用
                    }
                }

                _coresPerCcd = coresPerCcd;
                _coreCount = coreCount;
                snapshot.CoresPerCcd = coresPerCcd;

                snapshot.FMaxMHz = session.GetFMax();
                _log.Info($"调校现状：CO {okCount}/{coreCount} 核有效 · FMax 上限 {snapshot.FMaxMHz} MHz");

                snapshot.Success = true;
            }
            catch (Exception ex)
            {
                snapshot.Success = false;
                snapshot.Error = ex.Message;
                _log.Error($"SMU 只读探测失败：{ex}");
            }

            return snapshot;
        }

        // 受控写入

        /// <summary>CO 允许范围：[-50, +50]。</summary>
        public const int CoMin = -50;
        public const int CoMax = 50;

        /// <summary>FMax 允许范围（MHz）。硬件步进约 25 MHz，范围取 [4450, 5650]。</summary>
        public const uint FMaxMin = 4450;
        public const uint FMaxMax = 5650;

        /// <summary>FMax 回读容差（MHz）。</summary>
        public const int FMaxReadTolerance = 10;

        /// <summary>写入每核 Curve Optimizer（负压偏移）。</summary>
        public SmuWriteResult WriteCurveOptimizer(IReadOnlyList<int> margins)
        {
            SmuWriteResult result = new();
            if (_session is null || !IsAvailable)
            {
                result.Fatal = LastError ?? "SMU 未初始化";
                return result;
            }

            // 写入期间独占总线：绝不能让 2 秒遥测定时器插进来读寄存器，
            // 否则可能读到写了一半的状态，也与回读校验互相干扰。
            lock (_syncRoot)
            {
                return WriteCurveOptimizerCore(margins, result);
            }
        }

        private SmuWriteResult WriteCurveOptimizerCore(IReadOnlyList<int> margins, SmuWriteResult result)
        {
            SmuSession session = _session!;
            int count = _coreCount > 0 ? Math.Min(margins.Count, _coreCount) : margins.Count;

            for (int i = 0; i < count; i++)
            {
                int value = margins[i];

                // int.MinValue 表示“跳过该核心”（熔断 / 读取失败 / 不存在），不下发
                if (value == int.MinValue)
                    continue;

                // 输入合法性边界：[-50, +50]（含正值加压）。仅拦截明显的输入错误，
                // 不再限制在固定的“安全降压区间”，用户对自己的硬件负全责。
                if (value < CoMin || value > CoMax)
                {
                    result.WriteFailed.Add(i);
                    result.RejectedReasons[i] = $"越界({value})";
                    _log.Error($"核心 {i} CO 值 {value} 越界，已拒绝下发");
                    continue;
                }

                (uint core, uint ccd, uint ccx) = SplitCore(i);
                bool accepted = false;
                uint coreMask = 0;
                try
                {
                    coreMask = session.MakeCoreAddress(core, ccd, ccx);
                    accepted = session.SetMargin(core, ccd, ccx, value);
                }
                catch (Exception ex)
                {
                    _log.Error($"SetMargin 核心 {i} 异常：{ex}");
                }

                _log.Debug(
                    $"  核 {i,2} → core={core} ccd={ccd} ccx={ccx} mask=0x{coreMask:X8} " +
                    $"值={value} 接受={accepted}");

                if (!accepted)
                {
                    result.WriteFailed.Add(i);
                    _log.Error($"核心 {i} CO 写入被 SMU 拒绝（值 {value}）");
                    continue;
                }

                // 回读校验：SMU 返回无符号计数，按 2 补码解释为负值视角
                int readBack = int.MinValue;
                try
                {
                    uint? rb = session.GetMargin(core, ccd, ccx);
                    if (rb.HasValue)
                        readBack = unchecked((int)rb.Value);
                }
                catch (Exception ex)
                {
                    _log.Warn($"GetMargin 回读核心 {i} 异常：{ex.Message}");
                }

                if (readBack != value)
                {
                    result.VerifyFailed.Add(i);
                    result.VerifiedValue[i] = readBack;
                    _log.Error($"核心 {i} CO 回读不一致：写入 {value}，回读 {readBack}");
                }
                else
                {
                    result.Applied[i] = value;
                }
            }

            result.AllSucceeded = result.WriteFailed.Count == 0 && result.VerifyFailed.Count == 0;
            return result;
        }

        /// <summary>
        /// 写入 FMax 频率上限（MHz）。写入后立即回读校验。
        /// </summary>
        public SmuFMaxResult WriteFMax(uint mhz)
        {
            SmuFMaxResult result = new() { Requested = mhz };
            if (_session is null || !IsAvailable)
            {
                result.Fatal = LastError ?? "SMU 未初始化";
                return result;
            }

            // 二次安全断言：越界值绝不下发
            if (mhz < FMaxMin || mhz > FMaxMax)
            {
                result.Fatal = $"FMax 越界 {mhz}（允许 {FMaxMin}-{FMaxMax}）";
                _log.Error(result.Fatal);
                return result;
            }

            try
            {
                SmuSession session = _session;
                lock (_syncRoot)
                {
                    // 写入前先读一次基线：如果基线本身就是 0，说明这台机器的
                    // FMax 读取通道不可用（部分移动平台 SMU 不实现该消息），
                    // 那么「写入后回读 0」不能当作写入失败 —— 要能区分这两件事。
                    uint before = session.GetFMax();

                    result.SmuAccepted = session.SetFMax(mhz);
                    result.ReadBack = session.GetFMax();

                    _log.Info(
                        $"FMax 写入：请求 {mhz}，SMU 接受 {result.SmuAccepted}，" +
                        $"回读 {result.ReadBack}（基线 {before}）");
                }

                // 回读容差：SMU 按硬件步进量化，允许 ≤ FMaxReadTolerance MHz 的偏差；
                // 偏差过大视为实际未写进去，仍判失败（防止误判成功）。
                result.AllSucceeded = result.SmuAccepted &&
                    Math.Abs((long)result.ReadBack - (long)mhz) <= FMaxReadTolerance;
                if (!result.AllSucceeded)
                    _log.Error($"FMax 回读不一致：请求 {mhz}，SMU 接受 {result.SmuAccepted}，回读 {result.ReadBack}");
            }
            catch (Exception ex)
            {
                result.Fatal = ex.Message;
                _log.Error($"SetFMax 异常：{ex}");
            }

            return result;
        }

        // ==================== 功耗墙 ====================

        /// <summary>读当前生效的功耗上限（PM 表）与厂商熔断值。</summary>
        public PowerLimitSnapshot ReadPowerLimits()
        {
            PowerLimitSnapshot snapshot = new();

            if (_session is null || !IsAvailable)
            {
                snapshot.Error = LastError ?? "SMU 未初始化";
                return snapshot;
            }

            if (!_session.SupportsPowerLimits)
            {
                snapshot.Error = "该平台的功耗墙命令位于 MP1 邮箱，本通道无法送达";
                return snapshot;
            }

            try
            {
                SmuSession session = _session;
                lock (_syncRoot)
                {
                    if (!session.TryReadPowerTable(forceTransfer: false, out PowerTableValues values, out string? error))
                    {
                        snapshot.Error = error;
                        return snapshot;
                    }

                    snapshot = BuildSnapshot(session, values);
                }
            }
            catch (Exception ex)
            {
                snapshot.Error = ex.Message;
                _log.Error($"读取功耗墙异常：{ex}");
            }

            return snapshot;
        }

        /// <summary>先读基线再写，写完强制重传 PM 表逐项核对；没有对应回读字段的项只能算「已接受」。</summary>
        public PowerLimitResult ApplyPowerLimits(PowerLimitRequest request)
        {
            PowerLimitResult result = new();

            if (_session is null || !IsAvailable)
            {
                result.Fatal = LastError ?? "SMU 未初始化";
                return result;
            }

            if (!_session.SupportsPowerLimits)
            {
                result.Fatal = "该平台的功耗墙命令位于 MP1 邮箱，本通道无法送达";
                return result;
            }

            if (PowerLimits.Validate(request) is { } invalid)
            {
                result.Fatal = invalid;
                return result;
            }

            try
            {
                SmuSession session = _session;
                lock (_syncRoot)
                {
                    // 没有写前基线就不写：写完无法判断是「没落地」还是「本来就这个值」。
                    if (!session.TryReadPowerTable(forceTransfer: false, out PowerTableValues before, out string? error))
                    {
                        result.Fatal = $"写前读功耗表失败：{error}";
                        return result;
                    }

                    if (request.FastWatts is int fast)
                    {
                        CaptureOrigin("fast", before.FastWatts, fast);
                        WriteOne(session, PowerLimitKind.Fast, "fast", fast, result);
                    }

                    if (request.SlowWatts is int slow)
                    {
                        CaptureOrigin("slow", before.SlowWatts, slow);
                        WriteOne(session, PowerLimitKind.Slow, "slow", slow, result);
                    }

                    if (request.TdcAmps is int tdc)
                    {
                        CaptureOrigin("tdc", before.TdcAmps, tdc);
                        WriteOne(session, PowerLimitKind.Tdc, "tdc", tdc, result);
                    }

                    if (request.EdcAmps is int edc)
                    {
                        CaptureOrigin("edc", before.EdcAmps, edc);
                        WriteOne(session, PowerLimitKind.Edc, "edc", edc, result);
                    }

                    if (!session.TryReadPowerTable(forceTransfer: true, out PowerTableValues after, out string? readError, changedFrom: before))
                    {
                        _log.Warn($"写后读功耗表失败，无法核对：{readError}");
                        return result;
                    }

                    Verify(result, before, after);
                    ReleaseRestoredOrigins(result);
                    result.Snapshot = BuildSnapshot(session, after);
                }
            }
            catch (Exception ex)
            {
                result.Fatal = ex.Message;
                _log.Error($"写入功耗墙异常：{ex}");
            }

            return result;
        }

        private void WriteOne(
            SmuSession session,
            PowerLimitKind kind,
            string key,
            int value,
            PowerLimitResult result)
        {
            bool accepted = session.TrySetPowerLimit(kind, PowerLimits.ToWire(value), out string? error);
            string label = PowerLimits.LabelOf(key);

            result.Items.Add(new PowerLimitItem
            {
                Item = key,
                Requested = value,
                State = accepted ? PowerLimitState.Accepted : PowerLimitState.Rejected,
                Detail = accepted ? $"{label}命令已接受" : $"{label}写入失败：{error}",
            });

            _log.Info($"功耗墙 {key}：请求 {value}，SMU 接受 {accepted}");
        }

        /// <summary>接管前值只记第一次：后面再改，系统值仍是最初那一个。</summary>
        private void CaptureOrigin(string item, int? before, int requested)
        {
            if (_baseline is null || before is not int current || current == requested)
                return;

            if (_baseline.Get(item) is null)
                _baseline.Set(item, current);
        }

        /// <summary>写的值就是记下的原值且已落地：该项等于交回系统，删掉记录。</summary>
        private void ReleaseRestoredOrigins(PowerLimitResult result)
        {
            if (_baseline is null)
                return;

            foreach (PowerLimitItem item in result.Items)
            {
                if (item.State == PowerLimitState.Applied && _baseline.Get(item.Item) == item.Requested)
                    _baseline.Set(item.Item, null);
            }
        }

        /// <summary>把回读值落到对应项上；该表版本没有这项的字段时留给 Classify 判成「已接受」。</summary>
        private static void Verify(PowerLimitResult result, PowerTableValues before, PowerTableValues after)
        {
            foreach (PowerLimitItem item in result.Items)
            {
                if (item.State == PowerLimitState.Rejected)
                    continue;

                int? actual;
                int? previous;

                switch (item.Item)
                {
                    case "fast":
                        actual = after.FastWatts;
                        previous = before.FastWatts;
                        break;
                    case "slow":
                        actual = after.SlowWatts;
                        previous = before.SlowWatts;
                        break;
                    case "tdc":
                        actual = after.TdcAmps;
                        previous = before.TdcAmps;
                        break;
                    case "edc":
                        actual = after.EdcAmps;
                        previous = before.EdcAmps;
                        break;
                    default:
                        item.Detail = $"{PowerLimits.LabelOf(item.Item)}没有回读通道";
                        continue;
                }

                item.Actual = actual;
                item.State = PowerLimits.Classify(item.Requested, actual, previous);

                string readBack = actual is int value ? $"{value} {PowerLimits.UnitOf(item.Item)}" : "读不到";

                // 带上回读值：两项撞上同一个问题时，提示里也不会是同一句话抄两遍。
                item.Detail = item.State switch
                {
                    PowerLimitState.Applied => $"回读 {readBack}，与请求一致",
                    PowerLimitState.Diverged => $"回读 {readBack}，固件按自身比例折算",
                    PowerLimitState.Rejected => $"回读仍是 {readBack}，值没有落地",
                    _ => "回读不到，无法确认",
                };
            }
        }

        private PowerLimitSnapshot BuildSnapshot(SmuSession session, PowerTableValues values)
        {
            PowerLimitBaseline? origin = _baseline?.Load();

            return new PowerLimitSnapshot
            {
                Supported = true,
                StapmWatts = values.StapmWatts,
                FastWatts = values.FastWatts,
                SlowWatts = values.SlowWatts,
                TdcAmps = values.TdcAmps,
                EdcAmps = values.EdcAmps,
                FusedFastWatts = ToUserUnit(session.GetFusedLimit(PowerLimitKind.Fast)),
                FusedSlowWatts = ToUserUnit(session.GetFusedLimit(PowerLimitKind.Slow)),
                FusedTdcAmps = ToUserUnit(session.GetFusedLimit(PowerLimitKind.Tdc)),
                OriginFastWatts = origin?.FastWatts,
                OriginSlowWatts = origin?.SlowWatts,
                OriginTdcAmps = origin?.TdcAmps,
                OriginEdcAmps = origin?.EdcAmps,
            };
        }

        /// <summary>熔断值按 mW / mA 回，换算成 W / A；不足一个整单位视为没读到。</summary>
        private static int? ToUserUnit(int? raw)
            => raw is int value && value >= PowerLimits.WireScale ? value / PowerLimits.WireScale : null;

        /// <summary>把「线性核序号」拆成库要求的 (core, ccd, ccx) 三元组。核地址编码必须交给库的 MakeCoreAddress —— 它按 SMU 型号区分 APU / 桌面 / EPYC 的分支，自己按「标准公式」手搓会漏掉这些分支，导致 SMU 直接拒收。</summary>
        private (uint Core, uint Ccd, uint Ccx) SplitCore(int coreIndex)
        {
            int perCcd = CoresPerCcd > 0 ? (int)CoresPerCcd : 8;
            uint ccd = (uint)(coreIndex / perCcd);
            uint local = (uint)(coreIndex % perCcd);
            return (local, ccd, 0);
        }

        private string SmuVersionString()
            => _session is not null && _session.TryGetVersion(out uint version) && version != 0
                ? $"0x{version:X}"
                : "未知";

        /// <summary>DI 单例，实例生命周期等于进程；退出期不关闭设备，避免并发访问抛异常。</summary>
        public void Dispose()
        {
        }
    }

    /// <summary>一次只读探测的结果快照。</summary>
    public sealed class SmuSnapshot
    {
        public bool Success { get; set; }
        public string? Error { get; set; }

        public string CpuName { get; set; } = string.Empty;
        public string CodeName { get; set; } = string.Empty;
        public string Family { get; set; } = string.Empty;
        public string SmuType { get; set; } = string.Empty;
        public string SmuVersion { get; set; } = string.Empty;
        public uint Ccds { get; set; }
        public uint Cores { get; set; }
        public uint PhysicalCores { get; set; }
        public uint ThreadsPerCore { get; set; }
        public uint CoresPerCcd { get; set; }

        /// <summary>每核 CO 值（int.MinValue = 读取失败/禁用）。</summary>
        public int[] CoreMargins { get; set; } = Array.Empty<int>();

        /// <summary>当前 FMax 上限（MHz，0 = 未知）。</summary>
        public uint FMaxMHz { get; set; }
    }

    /// <summary>Curve Optimizer 写入结果（含逐核回读校验）。</summary>
    public sealed class SmuWriteResult
    {
        /// <summary>全部核心均写入成功且回读一致。</summary>
        public bool AllSucceeded { get; set; }

        /// <summary>致命错误（如 SMU 未初始化），此时不会有任何核心被写入。</summary>
        public string? Fatal { get; set; }

        /// <summary>SMU 拒绝写入（SetPsmMarginSingleCore 返回 false）或越界被拦截的核心索引。</summary>
        public List<int> WriteFailed { get; } = new();

        /// <summary>写入成功但回读值与目标不一致的核心索引。</summary>
        public List<int> VerifyFailed { get; } = new();

        /// <summary>成功写入并回读一致的核心 → 值。</summary>
        public Dictionary<int, int> Applied { get; } = new();

        /// <summary>回读不一致的核心 → 实际回读值。</summary>
        public Dictionary<int, int> VerifiedValue { get; } = new();

        /// <summary>被拦截（越界等）的核心 → 原因。</summary>
        public Dictionary<int, string> RejectedReasons { get; } = new();
    }

    /// <summary>FMax 写入结果（含回读校验）。</summary>
    public sealed class SmuFMaxResult
    {
        public bool AllSucceeded { get; set; }
        public bool SmuAccepted { get; set; }
        public uint Requested { get; set; }
        public uint ReadBack { get; set; }
        public string? Fatal { get; set; }
    }
}
