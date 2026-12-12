using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zentwik.Core.Ipc;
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
    [NotifyCanExecuteChangedFor(nameof(RestorePowerSystemCommand))]
    private bool _powerLimitSupported;

    /// <summary>状态行：当前生效值、写入结果、或读不到的原因。</summary>
    [ObservableProperty]
    private string _powerLimitStatus = "尚未读取";

    /// <summary>硬件此刻的回读值，只用于判断「要不要写」。null = 该表版本读不到。</summary>
    private readonly int?[] _powerHardware = new int?[4];

    /// <summary>本次会话首次读到的值，作「恢复系统值」的目标。</summary>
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
            field.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(TuningNumericField.Value) or nameof(TuningNumericField.FollowSystem))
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

    private async Task LoadPowerLimitsAsync(bool newOrigin = false)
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

                if (newOrigin)
                    Array.Copy(_powerHardware, _powerOrigin, 4);
            }

            // 回读之后页面不该显示「未保存」。
            SyncPowerFollowFromPlan();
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

    /// <summary>恢复系统值：把接管前读到的值写回去，并把方案里的功耗墙块清掉。</summary>
    [RelayCommand(CanExecute = nameof(CanRestorePowerSystem))]
    private async Task RestorePowerSystemAsync()
    {
        IsBusy = true;

        try
        {
            IpcOutcome<PowerLimitSnapshot> outcome = await WorkerBridge.Instance
                .QueryPowerLimitsAsync(SnapshotTimeoutMs)
                .ConfigureAwait(true);

            if (outcome.TransportFailed || !outcome.Success || outcome.Value is null)
            {
                ToastService.Instance.ShowFailure(outcome.Message, "读不到当前功耗上限，未做恢复");
                return;
            }

            if (!outcome.Value.Supported)
            {
                ToastService.Instance.ShowFailure(outcome.Value.Error, "功耗墙不可用");
                return;
            }

            PowerLimitRequest request = BuildRestoreRequest(outcome.Value);

            if (!request.IsEmpty)
            {
                IpcOutcome<PowerLimitResult> applied = await WorkerBridge.Instance
                    .ApplyPowerLimitsAsync(request, ApplyTimeoutMs)
                    .ConfigureAwait(true);

                if (applied.TransportFailed)
                {
                    ToastService.Instance.ShowFailure("后台服务未连接，未能恢复");
                    return;
                }

                if (!applied.Success)
                {
                    ToastService.Instance.ShowFailure(applied.Message, "恢复功耗上限失败");
                    await LoadPowerLimitsAsync().ConfigureAwait(true);
                    return;
                }
            }

            await ClearPowerLimitFromPlanAsync().ConfigureAwait(true);

            await LoadPowerLimitsAsync(newOrigin: true).ConfigureAwait(true);
            AcceptCurrentAsBaseline();

            ToastService.Instance.Show(request.IsEmpty
                ? "已改为跟随系统"
                : "已写回接管前的值，重启后由固件决定");
        }
        catch (Exception ex)
        {
            ToastService.Instance.ShowFailure($"恢复功耗上限失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanRestorePowerSystem => !IsBusy && PowerLimitSupported;

    /// <summary>只写真正被改过的项：现状与接管前一致的不发。</summary>
    private PowerLimitRequest BuildRestoreRequest(PowerLimitSnapshot now)
    {
        PowerLimitRequest request = new();

        for (int i = 0; i < 4; i++)
        {
            if (_powerOrigin[i] is not int origin)
                continue;

            int? current = i switch
            {
                PowerFastIndex => now.FastWatts,
                PowerSlowIndex => now.SlowWatts,
                PowerTdcIndex => now.TdcAmps,
                _ => now.EdcAmps,
            };

            if (current == origin)
                continue;

            switch (i)
            {
                case PowerFastIndex: request.FastWatts = origin; break;
                case PowerSlowIndex: request.SlowWatts = origin; break;
                case PowerTdcIndex: request.TdcAmps = origin; break;
                default: request.EdcAmps = origin; break;
            }
        }

        return request;
    }

    /// <summary>方案里记着功耗墙才需要清；空块会让 Worker 把这一段删掉。</summary>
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

        SetPowerField(PowerFastIndex, snapshot.FastWatts, snapshot.FusedFastWatts, "W");
        SetPowerField(PowerSlowIndex, snapshot.SlowWatts, snapshot.FusedSlowWatts, "W");
        SetPowerField(PowerTdcIndex, snapshot.TdcAmps, snapshot.FusedTdcAmps, "A");
        SetPowerField(PowerEdcIndex, snapshot.EdcAmps, null, "A");

        PowerLimitStatus = snapshot.StapmWatts is int stapm
            ? $"STAPM 参考 {stapm} W（只读）"
            : "已读取";
    }

    /// <summary>有回读值就填进去，熔断值当滑块上限；<paramref name="current"/> 为 null 时不动用户填的数。</summary>
    private void SetPowerField(int index, int? current, int? ceiling, string unit)
    {
        TuningNumericField field = PowerLimitFields[index];
        _powerHardware[index] = current;

        field.IsUnavailable = false;

        // 熔断值只作上限参考：当前生效值要是被厂商工具推得更高，滑块不能比它还小。
        if (ceiling is int max && max > 0)
            field.Maximum = Math.Max(max, current ?? 0);

        if (current is not int value)
        {
            field.Hint = ceiling is null && index is PowerEdcIndex
                ? "该表版本不回读"
                : $"本次没读到（熔断 {FormatCeiling(ceiling, unit)}）";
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

        for (int i = 0; i < 4; i++)
            _powerHardware[i] = null;

        foreach (TuningNumericField field in PowerLimitFields)
        {
            field.IsUnavailable = true;
            field.FollowSystem = true;
            field.Hint = "不可用";
        }
    }
}
