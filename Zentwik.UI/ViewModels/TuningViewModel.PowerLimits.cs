using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zentwik.Core.Ipc;
using Zentwik.Core.Services;
using Zentwik.UI.Services;

namespace Zentwik.UI.ViewModels;

/// <summary>功耗墙：RSMU DPTC 的四条上限。</summary>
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
    [NotifyCanExecuteChangedFor(nameof(RestorePowerSystemCommand))]
    private bool _powerLimitSupported;

    /// <summary>状态行：当前生效值、写入结果、或读不到的原因。</summary>
    [ObservableProperty]
    private string _powerLimitStatus = "尚未读取";

    /// <summary>硬件此刻的回读值，只用于判断「要不要写」。null = 该表版本读不到。</summary>
    private readonly int?[] _powerHardware = new int?[4];

    /// <summary>接管前的系统值，由 Worker 落盘。null = 该项没被接管过。</summary>
    private readonly int?[] _powerOrigin = new int?[4];

    private void InitPowerLimits()
    {
        PowerLimitFields.Add(new TuningNumericField(
            "短时功耗", "等待读取", "W", 0, PowerLimits.MinWatts, PowerLimits.MaxWatts, 1));

        PowerLimitFields.Add(new TuningNumericField(
            "长时功耗", "等待读取", "W", 0, PowerLimits.MinWatts, PowerLimits.MaxWatts, 1));

        PowerLimitFields.Add(new TuningNumericField(
            "持续电流", "等待读取", "A", 0, PowerLimits.MinAmps, PowerLimits.MaxAmps, 1));

        PowerLimitFields.Add(new TuningNumericField(
            "峰值电流", "等待读取", "A", 0, PowerLimits.MinAmps, PowerLimits.MaxAmps, 1));

        foreach (TuningNumericField field in PowerLimitFields)
        {
            // 没读过之前一律当跟随系统，免得行内先显示「已接管」。
            field.FollowSystem = true;

            field.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is not nameof(TuningNumericField.Value)
                    and not nameof(TuningNumericField.FollowSystem))
                {
                    return;
                }

                // 改值就是接管这一项，页面上不再单设勾选框。
                if (e.PropertyName is nameof(TuningNumericField.Value)
                    && !FreezeDirty
                    && !_suppressDirty
                    && field.IsAvailable)
                {
                    field.FollowSystem = false;
                }

                RefreshPowerHints();
                MarkDirty();
            };
        }
    }

    /// <summary>
    /// 只发「接管了、且与硬件现状不同」的项：没勾的交给固件，值与现状相同的写了也没意义。
    /// </summary>
    private PowerLimitRequest BuildPowerLimitRequest()
    {
        PowerLimitRequest request = new();

        for (int i = 0; i < PowerLimitFields.Count && i < 4; i++)
        {
            TuningNumericField field = PowerLimitFields[i];
            int? value = Pick(i, field);
            if (value is not int watts)
                continue;

            switch (i)
            {
                case PowerFastIndex: request.FastWatts = watts; break;
                case PowerSlowIndex: request.SlowWatts = watts; break;
                case PowerTdcIndex: request.TdcAmps = watts; break;
                default: request.EdcAmps = watts; break;
            }
        }

        return request;
    }

    private int? Pick(int index, TuningNumericField field)
    {
        if (field.FollowSystem || field.Value <= 0)
            return null;

        return _powerHardware[index] == field.Value ? null : field.Value;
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
            {
                MarkPowerLimitsUnavailable(outcome.Message);
            }
            else
            {
                ApplyPowerLimitsSnapshot(outcome.Value);
            }

            // 回读之后页面不该显示「未保存」。
            SyncPowerFollowFromPlan();
            RefreshPowerHints();
            _powerGroup.Capture();
        }
        finally
        {
            _suppressDirty = false;
        }
    }

    /// <summary>方案里没记的项 = 跟随系统。</summary>
    private void SyncPowerFollowFromPlan()
    {
        PowerLimitRequest? plan = PlanHub.Tuning.Current?.PowerLimit;

        PowerLimitFields[PowerFastIndex].FollowSystem = plan?.FastWatts is null;
        PowerLimitFields[PowerSlowIndex].FollowSystem = plan?.SlowWatts is null;
        PowerLimitFields[PowerTdcIndex].FollowSystem = plan?.TdcAmps is null;
        PowerLimitFields[PowerEdcIndex].FollowSystem = plan?.EdcAmps is null;
    }

    /// <summary>把方案里存的功耗墙叠到界面上；没记的项标成跟随系统。</summary>
    private void ApplyPowerLimitFromPlan(PowerLimitRequest limit)
    {
        SetPowerFieldFromPlan(PowerFastIndex, limit.FastWatts);
        SetPowerFieldFromPlan(PowerSlowIndex, limit.SlowWatts);
        SetPowerFieldFromPlan(PowerTdcIndex, limit.TdcAmps);
        SetPowerFieldFromPlan(PowerEdcIndex, limit.EdcAmps);
    }

    private void SetPowerFieldFromPlan(int index, int? value)
    {
        TuningNumericField field = PowerLimitFields[index];

        field.FollowSystem = value is null;

        if (value is int watts)
            field.SetSilently(watts);
    }

    /// <summary>方案与界面在同一套语义上比：勾选状态、以及接管项的值。</summary>
    private bool PowerLimitDiffers(PlanItem item)
    {
        PowerLimitRequest? plan = item.PowerLimit;

        for (int i = 0; i < PowerLimitFields.Count && i < 4; i++)
        {
            TuningNumericField field = PowerLimitFields[i];
            int? recorded = i switch
            {
                PowerFastIndex => plan?.FastWatts,
                PowerSlowIndex => plan?.SlowWatts,
                PowerTdcIndex => plan?.TdcAmps,
                _ => plan?.EdcAmps,
            };

            if (field.FollowSystem != (recorded is null))
                return true;

            if (!field.FollowSystem && recorded != field.Value)
                return true;
        }

        return false;
    }

    /// <summary>交回系统：四项都不写入、也不进方案。本开机的改动留到重启，固件自己复位。</summary>
    [RelayCommand(CanExecute = nameof(CanRestorePowerSystem))]
    private async Task RestorePowerSystemAsync()
    {
        IsBusy = true;

        try
        {
            _suppressDirty = true;

            try
            {
                foreach (TuningNumericField field in PowerLimitFields)
                    field.FollowSystem = true;

                RefreshPowerHints();
                await ClearPowerLimitFromPlanAsync().ConfigureAwait(true);
                _powerGroup.Capture();
            }
            finally
            {
                _suppressDirty = false;
            }

            AcceptCurrentAsBaseline();
            ToastService.Instance.Show("已交回系统：四项都不再写入，重启后回到系统值");
        }
        catch (Exception ex)
        {
            ToastService.Instance.ShowFailure($"交回系统失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanRestorePowerSystem => !IsBusy && PowerLimitSupported;

    /// <summary>方案里记着功耗墙才需要清：空块等于这四项都不写。</summary>
    private async Task ClearPowerLimitFromPlanAsync()
    {
        if (PlanHub.Tuning.Current?.PowerLimit is not { IsEmpty: false })
            return;

        await PlanHub.Tuning.SaveAsync(powerLimit: new PowerLimitRequest(), quiet: true).ConfigureAwait(true);
    }

    private void ApplyPowerLimitsSnapshot(PowerLimitSnapshot snapshot)
    {
        if (!snapshot.Supported)
        {
            MarkPowerLimitsUnavailable(snapshot.Error);
            return;
        }

        PowerLimitSupported = true;

        _powerOrigin[PowerFastIndex] = snapshot.OriginFastWatts;
        _powerOrigin[PowerSlowIndex] = snapshot.OriginSlowWatts;
        _powerOrigin[PowerTdcIndex] = snapshot.OriginTdcAmps;
        _powerOrigin[PowerEdcIndex] = snapshot.OriginEdcAmps;

        SetPowerField(PowerFastIndex, snapshot.FastWatts, snapshot.FusedFastWatts);
        SetPowerField(PowerSlowIndex, snapshot.SlowWatts, snapshot.FusedSlowWatts);
        SetPowerField(PowerTdcIndex, snapshot.TdcAmps, snapshot.FusedTdcAmps);
        SetPowerField(PowerEdcIndex, snapshot.EdcAmps, null);

        PowerLimitStatus = snapshot.StapmWatts is int stapm
            ? $"STAPM 参考 {stapm} W（只读）"
            : "已读取";
    }

    /// <summary>有回读值就填进去，熔断值当滑块上限；<paramref name="ceiling"/> 只作上限参考。</summary>
    private void SetPowerField(int index, int? current, int? ceiling)
    {
        TuningNumericField field = PowerLimitFields[index];
        _powerHardware[index] = current;

        field.IsUnavailable = false;

        // 当前生效值要是被厂商工具推得比熔断还高，滑块不能比它还小。
        if (ceiling is int max && max > 0)
            field.Maximum = Math.Max(max, current ?? 0);

        if (current is int value)
            field.SetSilently(value);
    }

    /// <summary>一行下方的数据行：系统值、熔断值。框里的数就是当前生效值。</summary>
    private void RefreshPowerHints()
    {
        for (int i = 0; i < 4; i++)
        {
            TuningNumericField field = PowerLimitFields[i];

            if (field.IsUnavailable)
            {
                field.Hint = "不可用";
                continue;
            }

            if (_powerHardware[i] is not int current)
            {
                field.Hint = "本次没读到";
                continue;
            }

            string unit = field.Unit;
            string ceiling = field.Maximum > 0 ? $"熔断 {field.Maximum} {unit}" : "熔断未知";

            // 没记过系统值，说明这数还是固件给的：框里就是系统值。
            field.Hint = _powerOrigin[i] is int system
                ? $"系统值 {system} {unit} · {ceiling}"
                : $"未接管过 · {ceiling}";
        }
    }

    private void MarkPowerLimitsUnavailable(string? reason)
    {
        PowerLimitSupported = false;
        PowerLimitStatus = string.IsNullOrEmpty(reason) ? "读不到功耗上限" : reason;

        for (int i = 0; i < 4; i++)
        {
            _powerHardware[i] = null;
            _powerOrigin[i] = null;
        }

        foreach (TuningNumericField field in PowerLimitFields)
        {
            field.IsUnavailable = true;
            field.FollowSystem = true;
            field.Hint = "不可用";
        }
    }
}
