using System.Globalization;
using Zentwik.Contracts.Dto;
using Zentwik.Domain.Ownership;
using Zentwik.Domain.Plans;
using Zentwik.Platform;

namespace Zentwik.Core.Plans;

/// <summary>
/// 界面直写硬件（路径 A）：不建方案、不进场景，回读一致即记 Owner=User。
/// 与方案应用共用 <see cref="TargetWriter"/> 的裁决与记账，区别只在所有权与可回退性。
/// </summary>
internal sealed class DirectHardwareWriter(PlanContext ctx, TargetWriter writer)
{
    /// <summary>
    /// 界面直接写 CO：写前 0xD5 读基线做前值，写后逐核回读，一致才记 Owner=User（不可回退）。
    /// 全核同值且平台支持 0x07 时走全核快速路径；0x07 不可用则回落逐核 0x06。
    /// </summary>
    public async Task<CoWriteResultDto> WriteCoOnceAsync(CoWriteRequest request, CancellationToken ct = default)
    {
        var wanted = new Dictionary<int, int>();
        foreach (var core in request.Cores)
        {
            if (!CurveOptimizerBounds.IsWithinL2(core.Offset))
            {
                return new CoWriteResultDto(false, $"核 {core.Core} 的 {CurveOptimizerBounds.FormatL2Rejection(core.Offset)}", []);
            }

            wanted[core.Core] = core.Offset;
        }

        if (wanted.Count == 0)
        {
            return new CoWriteResultDto(false, "没有指定要写入的核。", []);
        }

        if (!ctx.Tuning.TryReadOffsets(out var baseline, out var readError))
        {
            return new CoWriteResultDto(false, readError ?? "读取当前偏移失败，未写入。", []);
        }

        var previous = baseline.ToDictionary(static offset => offset.Core, static offset => offset.Offset);
        foreach (var core in wanted.Keys)
        {
            if (!previous.ContainsKey(core))
            {
                return new CoWriteResultDto(false, $"当前平台没有核 {core}，未写入。", []);
            }
        }

        var distinct = wanted.Values.Distinct().ToArray();
        var usedAllCore = false;
        if (distinct.Length == 1
            && wanted.Count == previous.Count
            && ctx.Tuning is IAmdAllCoreCoProvider allCore)
        {
            // 全核同值：先试 0x07。失败不当作错误，直接回落逐核 0x06 —— 结果一律由 0xD5 回读裁决。
            usedAllCore = allCore.TryWriteAllCoreOffset(distinct[0], out _);
        }

        if (!usedAllCore)
        {
            foreach (var pair in wanted.OrderBy(static item => item.Key))
            {
                ctx.Tuning.TryWriteOffset(pair.Key, pair.Value, out _);
            }
        }

        // 无论走哪条路，都以回读为准：0x07 没有回读，固件也可能钳回。
        if (!ctx.Tuning.TryReadOffsets(out var after, out var afterError))
        {
            foreach (var core in wanted.Keys)
            {
                var prev = previous[core].ToString(CultureInfo.InvariantCulture);
                writer.CommitDirect($"cpu.co.{core}", prev, wanted[core].ToString(CultureInfo.InvariantCulture), null);
            }

            await PersistAsync(ct).ConfigureAwait(false);
            return new CoWriteResultDto(false, afterError ?? "写入后读不到回读，无法确认是否生效。", []);
        }

        var actual = after.ToDictionary(static offset => offset.Core, static offset => offset.Offset);
        var failed = 0;
        string? firstError = null;
        foreach (var pair in wanted.OrderBy(static item => item.Key))
        {
            var target = $"cpu.co.{pair.Key}";
            var prev = previous[pair.Key].ToString(CultureInfo.InvariantCulture);
            var desired = pair.Value.ToString(CultureInfo.InvariantCulture);
            var outcome = actual.TryGetValue(pair.Key, out var got)
                ? writer.CommitDirect(target, prev, desired, got.ToString(CultureInfo.InvariantCulture))
                : writer.CommitDirect(target, prev, desired, null);

            if (outcome.Status != LedgerStatus.Applied)
            {
                failed++;
                firstError ??= outcome.Failure;
            }
        }

        await PersistAsync(ct).ConfigureAwait(false);

        var cores = actual
            .Where(item => wanted.ContainsKey(item.Key))
            .OrderBy(static item => item.Key)
            .Select(item => new CoreOffsetDto(
                item.Key,
                item.Value,
                ctx.Tuning is ICpuCcdTopologyProvider topology && topology.TryGetCoreCcd(item.Key, out var ccd) ? ccd : null))
            .ToArray();

        return new CoWriteResultDto(failed == 0, firstError, cores);
    }

    public async Task<FMaxWriteResultDto> WriteFMaxOnceAsync(int mhz, CancellationToken ct = default)
    {
        if (mhz <= 0)
        {
            return new FMaxWriteResultDto(false, "FMax 必须是正整数频率。", null);
        }

        if (ctx.Tuning is not IFMaxTuningProvider fmax)
        {
            return new FMaxWriteResultDto(false, "当前调校通道不支持 FMax 读写。", null);
        }

        if (!fmax.TryReadFMax(out var previous, out var readError))
        {
            return new FMaxWriteResultDto(false, readError ?? "读取当前 FMax 失败，未写入。", null);
        }

        var writeResult = fmax.TryWriteFMax(mhz, out var writeError);
        if (writeResult == FMaxWriteResult.Unsupported)
        {
            return new FMaxWriteResultDto(false, writeError ?? "平台未实现 Boost Limit 消息。", previous);
        }

        if (!fmax.TryReadFMax(out var actual, out _))
        {
            ctx.Ledger.MarkUnknown("cpu.fmax", "写入后读不到回读，无法确认是否生效。");
            await PersistAsync(ct).ConfigureAwait(false);
            return new FMaxWriteResultDto(false, "写入后读不到回读，无法确认是否生效。", null);
        }

        var previousText = previous.ToString(CultureInfo.InvariantCulture);
        var actualText = actual.ToString(CultureInfo.InvariantCulture);
        ctx.Ledger.MarkUserDirectWrite("cpu.fmax", previousText, actualText);

        var ok = writeResult == FMaxWriteResult.Applied
            && FMaxTolerance.Within(actualText, mhz.ToString(CultureInfo.InvariantCulture));
        if (!ok)
        {
            var reason = writeError
                ?? $"回读 {actualText} MHz 与写入 {mhz} MHz 不一致（固件钳回或拒绝）。";
            ctx.Ledger.Fail("cpu.fmax", reason);
            await PersistAsync(ct).ConfigureAwait(false);
            return new FMaxWriteResultDto(false, reason, actual);
        }

        await PersistAsync(ct).ConfigureAwait(false);
        return new FMaxWriteResultDto(true, null, actual);
    
    }

    public async Task<IntelWriteResultDto> WriteIntelOnceAsync(IntelWriteRequest request, CancellationToken ct = default)
    {
        if (ctx.Intel is null)
        {
            return new IntelWriteResultDto(false, "未装配 Intel MSR 调校通道。", null, null, null, null);
        }

        if (request.CoreMillivolts is null
            && request.GraphicsMillivolts is null
            && request.CacheMillivolts is null
            && request.TurboRatios is null)
        {
            return new IntelWriteResultDto(false, "没有指定要写入的项。", null, null, null, null);
        }

        var errors = new List<string>();

        // Intel 电压平面位（0x150 低 8 位）：与 IntelMsrBits 的 CorePlane/GraphicsPlane/CachePlane 同值，
        // 这里写常量是为了不让 Core 依赖 Windows 专用命名空间。
        const int corePlane = 0;
        const int graphicsPlane = 1 << 8;
        const int cachePlane = 1 << 9;

        var planes = new (int Plane, int? Value, string Target)[]
        {
            (corePlane, request.CoreMillivolts, "cpu.intel.voltage"),
            (graphicsPlane, request.GraphicsMillivolts, "cpu.intel.gt"),
            (cachePlane, request.CacheMillivolts, "cpu.intel.cache"),
        };

        if (request.TurboRatios is { } ratios && ratios.Length is < 1 or > 8)
        {
            errors.Add($"睿频倍频需要 1..8 档，收到 {ratios.Length} 档。");
        }

        foreach (var (plane, value, target) in planes)
        {
            if (value is not { } millivolts)
            {
                continue;
            }

            if (!ctx.Intel.TryWriteVoltagePlane(plane, millivolts, out var planeError))
            {
                errors.Add(planeError ?? $"平面 0x{plane:X} 写入失败。");
                continue;
            }

            ctx.Ledger.MarkUserDirectWrite(target, null, millivolts.ToString(CultureInfo.InvariantCulture));
        }

        if (request.TurboRatios is { Length: > 0 } turbo && turbo.Length <= 8)
        {
            if (!ctx.Intel.TryWriteTurboRatios(turbo, out var turboError))
            {
                errors.Add(turboError ?? "睿频倍频写入失败。");
            }
            else
            {
                ctx.Ledger.MarkUserDirectWrite(
                    "cpu.intel.turbo",
                    null,
                    string.Join(",", turbo.Select(static r => r.ToString(CultureInfo.InvariantCulture))));
            }
        }

        // 回读是唯一可信来源：写入方法内部已校验，这里再把当前值整体带回界面。
        if (!ctx.Intel.TryRead(out var state, out var readError))
        {
            errors.Add(readError ?? "写入后读不到回读。");
            await PersistAsync(ct).ConfigureAwait(false);
            return new IntelWriteResultDto(false, string.Join("；", errors), null, null, null, null);
        }

        await PersistAsync(ct).ConfigureAwait(false);

        return new IntelWriteResultDto(
            errors.Count == 0,
            errors.Count == 0 ? null : string.Join("；", errors),
            state.VoltageOffsetMillivolts,
            state.GraphicsVoltageOffsetMillivolts,
            state.CacheVoltageOffsetMillivolts,
            state.TurboRatios is { } readRatios ? [.. readRatios] : null);
    
    }

    public async Task<OcWriteResultDto> WriteOcOnceAsync(OcWriteRequest request, CancellationToken ct = default)
    {
        if (ctx.Tuning is not IAmdOcProvider oc)
        {
            return new OcWriteResultDto(false, [], [], "当前调校通道不支持运行时 OC。");
        }

        if (request.OcMode is null
            && request.AllCoreMhz is null
            && request.PerCoreMhz is null
            && request.CpuMillivolts is null
            && request.PboScalar is null)
        {
            return new OcWriteResultDto(false, [], [], "没有指定要写入的项。");
        }

        var accepted = new List<string>();
        var failed = new List<string>();

        if (request.OcMode is { } mode)
        {
            if (oc.TrySetOcMode(mode, out var modeError))
            {
                accepted.Add(mode ? "OC 模式已开启" : "OC 模式已关闭");
                ctx.Ledger.MarkUserDirectWrite("cpu.oc.mode", null, mode ? "1" : "0");
            }
            else
            {
                failed.Add(modeError ?? "OC 模式切换失败。");
            }
        }

        if (request.AllCoreMhz is { } allMhz)
        {
            if (oc.TrySetAllCoreFrequency(allMhz, out var allError))
            {
                accepted.Add($"全核 {allMhz} MHz 已被 SMU 接受（无回读）");
                ctx.Ledger.MarkUserDirectWrite("cpu.oc.freq.all", null, allMhz.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                failed.Add(allError ?? "全核频率写入失败。");
            }
        }

        if (request.PerCoreMhz is { } coreMhz && request.PerCoreMask is { } coreMask)
        {
            if (oc.TrySetPerCoreFrequency(coreMask, coreMhz, out var perError))
            {
                accepted.Add($"核掩码 0x{coreMask:X} 的 {coreMhz} MHz 已被 SMU 接受（无回读）");
                ctx.Ledger.MarkUserDirectWrite(
                    "cpu.oc.freq.mask",
                    null,
                    string.Create(CultureInfo.InvariantCulture, $"0x{coreMask:X}:{coreMhz}"));
            }
            else
            {
                failed.Add(perError ?? "单核频率写入失败。");
            }
        }
        else if (request.PerCoreMhz is not null)
        {
            failed.Add("单核频率需要同时给核掩码。");
        }

        if (request.CpuMillivolts is { } millivolts)
        {
            if (oc.TrySetCpuVid(millivolts, out var voltError))
            {
                accepted.Add($"CPU 电压 {millivolts} mV 已被 SMU 接受（无回读）");
                ctx.Ledger.MarkUserDirectWrite("cpu.oc.vid", null, millivolts.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                failed.Add(voltError ?? "CPU 电压写入失败。");
            }
        }

        if (request.PboScalar is { } scalar)
        {
            if (oc.TrySetPboScalar(scalar, out var scalarError))
            {
                // 0x5B 之后用 0x6D 回读，这一项是唯一能确认的。
                if (oc.TryReadPboScalar(out var actual, out _))
                {
                    accepted.Add($"PBO Scalar 回读 {actual}");
                    ctx.Ledger.MarkUserDirectWrite("cpu.oc.pbscalar", null, actual.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    accepted.Add("PBO Scalar 已被 SMU 接受，但读不到回读值");
                }
            }
            else
            {
                failed.Add(scalarError ?? "PBO Scalar 写入失败。");
            }
        }

        await PersistAsync(ct).ConfigureAwait(false);

        return new OcWriteResultDto(
            failed.Count == 0,
            accepted,
            failed,
            failed.Count == 0 ? null : string.Join("；", failed));
    
    }
    private Task PersistAsync(CancellationToken ct) =>
        ctx.Store.UpdateAsync(document => document with { Ledger = [.. ctx.Ledger.Entries] }, ct);
}
