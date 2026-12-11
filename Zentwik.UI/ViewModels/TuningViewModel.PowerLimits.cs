using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Zentwik.Core.Services;
using Zentwik.UI.Services;

namespace Zentwik.UI.ViewModels;

/// <summary>
/// 功耗墙：RSMU DPTC 的四条上限。与 CO、FMax 同一条路 —— 进方案，应用时下发，
/// 开机由 <see cref="TuningApplyService"/> 重写（DPTC 会话级，固件重启即复位）。
/// </summary>
public partial class TuningViewModel
{
    private const int PowerFastIndex = 0;
    private const int PowerSlowIndex = 1;
    private const int PowerTdcIndex = 2;
    private const int PowerEdcIndex = 3;

    /// <summary>四个字段。顺序与 <see cref="BuildPowerLimitRequest"/> 一致。</summary>
    public ObservableCollection<TuningNumericField> PowerLimitFields { get; } = new();

    /// <summary>本平台能否经 RSMU 改功耗墙。为 false 时字段停用、状态行给原因。</summary>
    [ObservableProperty]
    private bool _powerLimitSupported;

    /// <summary>状态行：当前生效值、写入结果、或读不到的原因。</summary>
    [ObservableProperty]
    private string _powerLimitStatus = "尚未读取";

    private void InitPowerLimits()
    {
        PowerLimitFields.Add(new TuningNumericField(
            "短时功耗", "等待读取", "W", 0, PowerLimits.MinWatts, PowerLimits.MaxWatts, 1));

        PowerLimitFields.Add(new TuningNumericField(
            "长时功耗", "等待读取", "W", 0, PowerLimits.MinWatts, PowerLimits.MaxWatts, 1));

        PowerLimitFields.Add(new TuningNumericField(
            "持续电流", "无回读通道", "A", 0, PowerLimits.MinAmps, PowerLimits.MaxAmps, 1));

        PowerLimitFields.Add(new TuningNumericField(
            "峰值电流", "无回读通道", "A", 0, PowerLimits.MinAmps, PowerLimits.MaxAmps, 1));

        foreach (TuningNumericField field in PowerLimitFields)
        {
            field.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(TuningNumericField.Value))
                    MarkDirty();
            };
        }
    }

    /// <summary>四个字段的当前值。0 = 不改（TDC / EDC 没有回读通道，只能这样表达）。</summary>
    private (int Fast, int Slow, int Tdc, int Edc) PowerLimitValues() => (
        PowerLimitFields[PowerFastIndex].Value,
        PowerLimitFields[PowerSlowIndex].Value,
        PowerLimitFields[PowerTdcIndex].Value,
        PowerLimitFields[PowerEdcIndex].Value);

    /// <summary>界面上这套值 → 请求体。0 的项不发，其余原样带上。</summary>
    private PowerLimitRequest BuildPowerLimitRequest()
    {
        (int fast, int slow, int tdc, int edc) = PowerLimitValues();

        return new PowerLimitRequest
        {
            FastWatts = fast > 0 ? fast : null,
            SlowWatts = slow > 0 ? slow : null,
            TdcAmps = tdc > 0 ? tdc : null,
            EdcAmps = edc > 0 ? edc : null,
        };
    }

    private async Task LoadPowerLimitsAsync()
    {
        IpcOutcome<PowerLimitSnapshot> outcome = await WorkerBridge.Instance
            .QueryPowerLimitsAsync(SnapshotTimeoutMs)
            .ConfigureAwait(true);

        _suppressDirty = true;

        try
        {
            if (outcome.TransportFailed || !outcome.Success || outcome.Value is null)
                MarkPowerLimitsUnavailable(outcome.Message);
            else
                ApplyPowerLimitsSnapshot(outcome.Value);

            // 硬件此刻的值就是基线：回读之后页面不该显示「未保存」。
            _baselinePowerLimit = PowerLimitValues();
        }
        finally
        {
            _suppressDirty = false;
        }

        MarkDirty();
    }

    /// <summary>把方案里存的功耗墙叠到界面上；没记的项回到 0（= 不碰）。</summary>
    private void ApplyPowerLimitFromPlan(PowerLimitRequest limit)
    {
        PowerLimitFields[PowerFastIndex].SetSilently(limit.FastWatts ?? 0);
        PowerLimitFields[PowerSlowIndex].SetSilently(limit.SlowWatts ?? 0);
        PowerLimitFields[PowerTdcIndex].SetSilently(limit.TdcAmps ?? 0);
        PowerLimitFields[PowerEdcIndex].SetSilently(limit.EdcAmps ?? 0);
    }

    /// <summary>方案没记功耗墙就不比，否则每份方案都会显示「未保存」。</summary>
    private bool PowerLimitDiffers(PlanItem item)
    {
        if (item.PowerLimit is not { IsEmpty: false } plan)
            return false;

        (int fast, int slow, int tdc, int edc) = PowerLimitValues();

        return (plan.FastWatts ?? 0) != fast
            || (plan.SlowWatts ?? 0) != slow
            || (plan.TdcAmps ?? 0) != tdc
            || (plan.EdcAmps ?? 0) != edc;
    }

    private void ApplyPowerLimitsSnapshot(PowerLimitSnapshot snapshot)
    {
        if (!snapshot.Supported)
        {
            MarkPowerLimitsUnavailable(snapshot.Error);
            return;
        }

        PowerLimitSupported = true;

        SetPowerField(PowerFastIndex, snapshot.FastWatts, snapshot.FusedFastWatts, "W");
        SetPowerField(PowerSlowIndex, snapshot.SlowWatts, snapshot.FusedSlowWatts, "W");
        SetPowerField(PowerTdcIndex, null, snapshot.FusedTdcAmps, "A");
        SetPowerField(PowerEdcIndex, null, null, "A");

        PowerLimitStatus = snapshot.StapmWatts is int stapm
            ? $"STAPM 参考 {stapm} W（只读）"
            : "已读取";
    }

    /// <summary>有回读值就填进去，熔断值当滑块上限；<paramref name="current"/> 为 null 时不动用户填的数。</summary>
    private void SetPowerField(int index, int? current, int? ceiling, string unit)
    {
        TuningNumericField field = PowerLimitFields[index];
        field.IsUnavailable = false;

        if (ceiling is int max && max > 0)
            field.Maximum = max;

        if (current is not int value)
        {
            field.Hint = index is PowerTdcIndex or PowerEdcIndex
                ? $"无回读通道，0 表示不改（熔断 {FormatCeiling(ceiling, unit)}）"
                : $"本次没读到，0 表示不改（熔断 {FormatCeiling(ceiling, unit)}）";
            return;
        }

        field.SetSilently(value);
        field.Hint = $"当前生效 {value} {unit} · 熔断 {FormatCeiling(ceiling, unit)}";
    }

    private static string FormatCeiling(int? ceiling, string unit)
        => ceiling is int value ? $"{value} {unit}" : "未知";

    private void MarkPowerLimitsUnavailable(string? reason)
    {
        PowerLimitSupported = false;
        PowerLimitStatus = string.IsNullOrEmpty(reason) ? "读不到功耗上限" : reason;

        foreach (TuningNumericField field in PowerLimitFields)
        {
            field.IsUnavailable = true;
            field.Hint = "不可用";
        }
    }
}
