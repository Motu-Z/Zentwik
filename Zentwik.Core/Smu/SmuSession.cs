namespace Zentwik.Core.Smu;

/// <summary>功耗墙的四条写入命令。功率吃 mW、电流吃 mA，换算在调用方做。</summary>
internal enum PowerLimitKind
{
    Fast,
    Slow,
    Tdc,
    Edc,
}

/// <summary>PM 表前六项解出来的当前上限（W）。null = 该字段没填，不是 0。</summary>
internal readonly record struct PowerTableValues(int? StapmWatts, int? FastWatts, int? SlowWatts, uint Version);

/// <summary>
/// SMU 门面：测试消息、CO 读写、FMax 读写、功耗墙读写。所有命令串行执行。
/// </summary>
internal sealed class SmuSession : IDisposable
{
    private const uint MessageTest = 0x1;
    private const int MaxArgs = 6;

    /// <summary>PM 表在 DRAM 里，须先请求固件传一份；不传读到的是上一次的残留内容。</summary>
    private const uint MessageTransferTableToDram = 0x03;

    // Zen4/Zen5 的 DPTC 在 RSMU；MP1 侧的 STAPM（0x4F/0x3E/0x5F）本通道发不出去，故不提供。
    private const uint MessageSetFastLimit = 0x56;
    private const uint MessageSetSlowLimit = 0xCB;
    private const uint MessageSetTdcLimit = 0x57;
    private const uint MessageSetEdcLimit = 0x58;
    private const uint MessageGetFusedPpt = 0xDC;
    private const uint MessageGetFusedSlow = 0xDA;
    private const uint MessageGetFusedVddTdc = 0xDB;

    /// <summary>与 HWiNFO / Ryzen Master 共用的 PCI 互斥名，读 PM 表期间必须持有。</summary>
    private const string PciMutexName = @"Global\Access_PCI";

    private static readonly TimeSpan PciMutexTimeout = TimeSpan.FromMilliseconds(500);

    private readonly object _gate = new();
    private readonly PawnIoDevice _device;
    private readonly SmuChannel _channel;
    private readonly SmuMessages _messages;

    private Mutex? _pci;
    private bool _pciHeld;
    private bool _tableReady;
    private uint _tableVersion;

    private SmuSession(PawnIoDevice device, CpuIdentity cpu)
    {
        _device = device;
        _channel = new SmuChannel(device);
        _messages = SmuMessages.For(cpu.Family);
        Cpu = cpu;
    }

    public CpuIdentity Cpu { get; }

    public bool IsSupported => _messages.SetMargin != 0;

    /// <summary>RSMU 上只有 Zen4（Raphael）与 Zen5 有 DPTC，更早的世代只在 MP1 邮箱。</summary>
    public bool SupportsPowerLimits => Cpu.FamilyId switch
    {
        0x1A => true,
        0x19 => Cpu.ModelId == 0x61,
        _ => false,
    };

    public static SmuSession? TryOpen(string modulePath)
    {
        CpuIdentity cpu = CpuIdentity.Read();
        if (cpu.Family == SmuFamily.Unsupported)
            return null;

        PawnIoDevice? device = PawnIoDevice.TryLoad(modulePath);
        return device is null ? null : new SmuSession(device, cpu);
    }

    /// <summary>固件收到 arg 后回写 arg+1，据此判定邮箱真正应答。</summary>
    public bool TryTestMessage()
    {
        lock (_gate)
        {
            long[] args = [1, 0, 0, 0, 0, 0];
            return _channel.TrySend(MessageTest, args, args) && args[0] == 2;
        }
    }

    public bool TryGetVersion(out uint version)
    {
        lock (_gate)
            return _channel.TryGetVersion(out version);
    }

    public uint MakeCoreAddress(uint core, uint ccd, uint ccx) => CoreAddress.Encode(core, ccd, ccx, Cpu.FamilyId);

    public uint? GetMargin(uint core, uint ccd, uint ccx)
    {
        if (_messages.GetMargin == 0)
            return null;

        lock (_gate)
        {
            long[] args = [CoreAddress.Encode(core, ccd, ccx, Cpu.FamilyId), 0, 0, 0, 0, 0];
            return _channel.TrySend(_messages.GetMargin, args, args) ? (uint)args[0] : null;
        }
    }

    public bool SetMargin(uint core, uint ccd, uint ccx, int margin)
    {
        if (_messages.SetMargin == 0)
            return false;

        lock (_gate)
        {
            uint mask = CoreAddress.Encode(core, ccd, ccx, Cpu.FamilyId);
            long[] args = [CoreAddress.WithMargin(mask, margin), 0, 0, 0, 0, 0];
            return _channel.TrySend(_messages.SetMargin, args, args);
        }
    }

    public uint GetFMax()
    {
        if (_messages.GetBoostLimit == 0)
            return 0;

        lock (_gate)
        {
            long[] args = new long[MaxArgs];
            return _channel.TrySend(_messages.GetBoostLimit, args, args) ? (uint)args[0] : 0;
        }
    }

    public bool SetFMax(uint mhz)
    {
        if (_messages.SetBoostLimit == 0)
            return false;

        lock (_gate)
        {
            long[] args = new long[MaxArgs];
            args[0] = mhz & 0xFFFFF;
            return _channel.TrySend(_messages.SetBoostLimit, args, args);
        }
    }

    // ==================== 功耗墙 ====================

    /// <summary>
    /// 读 PM 表前六项（STAPM / FAST / SLOW 的 limit 与 value 交替）。
    /// <paramref name="forceTransfer"/> 为真先发 0x03 重传，否则拿到的是写前旧内容。
    /// </summary>
    public bool TryReadPowerTable(bool forceTransfer, out PowerTableValues values, out string? error)
    {
        values = default;

        lock (_gate)
        {
            if (!TryEnterPci(out error))
                return false;

            try
            {
                if (!_tableReady)
                {
                    if (!_channel.TryResolvePmTable(out uint version, out ulong address, out int resolveHr))
                    {
                        error = resolveHr == 0
                            ? "驱动返回的功耗表地址为 0"
                            : $"解析功耗表地址失败（0x{resolveHr:X8}）";
                        return false;
                    }

                    _tableVersion = version;
                    _tableReady = true;
                }

                if (!TryReadTable(out float[] table, out error))
                    return false;

                if (forceTransfer || !HasLimits(table))
                {
                    if (!TryTransferTable(out error))
                        return false;

                    // 固件在传输完成后才刷新 DRAM，立刻读会拿到旧内容。
                    Thread.Sleep(20);

                    if (!TryReadTable(out table, out error))
                        return false;
                }

                if (!HasLimits(table))
                {
                    error = $"功耗表 v0x{_tableVersion:X8} 的上限字段全为 0，无法作为基线";
                    return false;
                }

                values = new PowerTableValues(
                    ToWatts(table[0]),
                    ToWatts(table[2]),
                    ToWatts(table[4]),
                    _tableVersion);

                return true;
            }
            finally
            {
                ReleasePci();
            }
        }
    }

    /// <summary>下发一条功耗墙命令。<paramref name="wireValue"/> 已是 mW / mA。</summary>
    public bool TrySetPowerLimit(PowerLimitKind kind, int wireValue, out string? error)
    {
        uint message = MessageOf(kind);

        lock (_gate)
        {
            long[] args = [wireValue, 0, 0, 0, 0, 0];
            int hr = _channel.Send(message, args, args);
            if (hr == 0)
            {
                error = null;
                return true;
            }

            error = $"命令 0x{message:X2} 被拒（0x{hr:X8}）";
            return false;
        }
    }

    /// <summary>厂商熔断值：功率返回 mW、电流返回 mA。读不到返回 null。</summary>
    public int? GetFusedLimit(PowerLimitKind kind)
    {
        uint message = kind switch
        {
            PowerLimitKind.Fast => MessageGetFusedPpt,
            PowerLimitKind.Slow => MessageGetFusedSlow,
            PowerLimitKind.Tdc => MessageGetFusedVddTdc,
            _ => 0,
        };

        if (message == 0)
            return null;

        lock (_gate)
        {
            long[] args = new long[MaxArgs];
            if (!_channel.TrySend(message, args, args))
                return null;

            long raw = args[0] & 0xFFFF_FFFFL;
            return raw is > 0 and <= 1_000_000 ? (int)raw : null;
        }
    }

    private static uint MessageOf(PowerLimitKind kind) => kind switch
    {
        PowerLimitKind.Fast => MessageSetFastLimit,
        PowerLimitKind.Slow => MessageSetSlowLimit,
        PowerLimitKind.Tdc => MessageSetTdcLimit,
        _ => MessageSetEdcLimit,
    };

    /// <summary>1-1000 W 之外视为没填，返回 null 而不是 0。</summary>
    internal static int? ToWatts(float raw)
        => float.IsFinite(raw) && raw >= 1 && raw <= 1000 ? (int)Math.Round(raw) : null;

    /// <summary>未传输的残留位模式是 1e-23 这类极小正数，必须靠 ToWatts 的区间挡掉。</summary>
    private static bool HasLimits(float[] table)
        => ToWatts(table[2]).HasValue || ToWatts(table[4]).HasValue;

    /// <summary>一行 long 装两个 float：低 32 位在前。</summary>
    private static float FloatAt(long row, int index)
        => BitConverter.Int32BitsToSingle((int)((row >> (index * 32)) & 0xFFFF_FFFFL));

    private bool TryReadTable(out float[] table, out string? error)
    {
        table = [];

        long[] rows = new long[3];
        if (!_channel.TryReadPmTable(rows, out int hr))
        {
            // 地址可能因固件重载失效，下次重新解析。
            _tableReady = false;
            error = hr == 0 ? "功耗表返回的数据不足三项" : $"读取功耗表失败（0x{hr:X8}）";
            return false;
        }

        error = null;
        table =
        [
            FloatAt(rows[0], 0), FloatAt(rows[0], 1),
            FloatAt(rows[1], 0), FloatAt(rows[1], 1),
            FloatAt(rows[2], 0), FloatAt(rows[2], 1),
        ];

        return true;
    }

    /// <summary>0x03 偶发判「已有在途」（1359），隔一会儿重发；传输幂等，重试无副作用。</summary>
    private bool TryTransferTable(out string? error)
    {
        long[] args = new long[MaxArgs];
        int hr = _channel.Send(MessageTransferTableToDram, args, args);
        if (hr == 0)
        {
            error = null;
            return true;
        }

        Thread.Sleep(100);

        args = new long[MaxArgs];
        hr = _channel.Send(MessageTransferTableToDram, args, args);
        if (hr == 0)
        {
            error = null;
            return true;
        }

        error = $"功耗表传输失败（0x{hr:X8}）";
        return false;
    }

    private bool TryEnterPci(out string? error)
    {
        if (_pci is null)
        {
            try
            {
                _pci = new Mutex(false, PciMutexName);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
            {
                error = $"无法创建 PCI 互斥锁 {PciMutexName}：{ex.Message}";
                return false;
            }
        }

        try
        {
            if (!_pci.WaitOne(PciMutexTimeout))
            {
                error = "PCI 访问被其他进程占用，未取得互斥锁";
                return false;
            }
        }
        catch (AbandonedMutexException)
        {
            // 上一个持有者退出，互斥锁归当前线程。
        }

        _pciHeld = true;
        error = null;
        return true;
    }

    private void ReleasePci()
    {
        if (_pci is null || !_pciHeld)
            return;

        _pciHeld = false;
        try
        {
            _pci.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // 非持有线程调用：忽略，避免掩盖真正的写入结果。
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _pci?.Dispose();
            _pci = null;
            _device.Dispose();
        }
    }
}
