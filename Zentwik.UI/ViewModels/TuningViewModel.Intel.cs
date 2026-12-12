using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zentwik.Core.Ipc;
using Zentwik.Core.Services;
using Zentwik.UI.Services;

namespace Zentwik.UI.ViewModels;

/// <summary>调校页的数值字段：电压平面或倍频上限。</summary>
public sealed partial class TuningNumericField : ObservableObject
{
    public TuningNumericField(
        string label,
        string hint,
        string unit,
        int value,
        int minimum,
        int maximum,
        int step)
    {
        Label = label;
        Hint = hint;
        Unit = unit;
        Minimum = minimum;
        Maximum = maximum;
        Step = step;
        Value = value;
        Text = Format(value);
    }

    public string Label { get; }

    /// <summary>字段下方的说明行。功耗墙用它显示回读值，所以要在运行期改。</summary>
    [ObservableProperty]
    private string _hint;

    public string Unit { get; }

    /// <summary>上下限可改：功耗墙的上限取自厂商熔断值，读完硬件才知道。</summary>
    [ObservableProperty]
    private int _minimum;

    [ObservableProperty]
    private int _maximum;

    public int Step { get; }

    [ObservableProperty]
    private int _value;

    [ObservableProperty]
    private string _text;

    /// <summary>读不到该项时置为真，输入框与滑块一并停用。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAvailable))]
    [NotifyPropertyChangedFor(nameof(IsEditable))]
    [NotifyPropertyChangedFor(nameof(IsReadOnly))]
    [NotifyPropertyChangedFor(nameof(CanTypeDirectly))]
    [NotifyPropertyChangedFor(nameof(IsDirectlyReadOnly))]
    [NotifyPropertyChangedFor(nameof(StateLabel))]
    private bool _isUnavailable;

    public bool IsAvailable => !IsUnavailable;

    /// <summary>该项交给固件：不写、不进方案，输入框置灰。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditable))]
    [NotifyPropertyChangedFor(nameof(IsReadOnly))]
    [NotifyPropertyChangedFor(nameof(StateLabel))]
    private bool _followSystem;

    /// <summary>行内状态词，功耗墙模板用。Intel 字段不显示它。</summary>
    public string StateLabel => IsUnavailable
        ? "—"
        : FollowSystem ? "跟随系统" : "已接管";

    public bool IsEditable => !IsUnavailable && !FollowSystem;

    public bool IsReadOnly => IsUnavailable || FollowSystem;

    /// <summary>不看「跟随系统」：功耗墙没有勾选框，改值就是接管，行始终可改。</summary>
    public bool CanTypeDirectly => !IsUnavailable;

    public bool IsDirectlyReadOnly => IsUnavailable;

    public string AutomationName => Label;

    partial void OnTextChanged(string value)
    {
        if (IsUnavailable)
            return;

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            Text = Format(Value);
            return;
        }

        int clamped = Math.Clamp(parsed, Minimum, Maximum);
        Value = clamped;

        string expected = Format(clamped);
        if (value != expected)
            Text = expected;
    }

    partial void OnValueChanged(int value)
    {
        string expected = Format(value);
        if (Text != expected)
            Text = expected;
    }

    /// <summary>外部写入（回读）时直接换值，省掉一次往返纠偏。</summary>
    public void SetSilently(int value)
    {
        Value = value;
        Text = Format(value);
    }

    private static string Format(int value)
        => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Intel 睿频档位：<see cref="Slot"/> 0 对应单核激活。</summary>
public sealed partial class IntelRatioItem : ObservableObject
{
    public IntelRatioItem(int slot, int ratio)
    {
        Slot = slot;
        Ratio = ratio;
        Text = ratio.ToString(CultureInfo.InvariantCulture);
    }

    public int Slot { get; }

    public string DisplayName => $"{Slot + 1} 核";

    public string AutomationName => $"{Slot + 1} 核倍频上限";

    [ObservableProperty]
    private int _ratio;

    [ObservableProperty]
    private string _text;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAvailable))]
    private bool _isUnavailable;

    public bool IsAvailable => !IsUnavailable;

    partial void OnTextChanged(string value)
    {
        if (IsUnavailable)
            return;

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            Text = Ratio.ToString(CultureInfo.InvariantCulture);
            return;
        }

        int clamped = Math.Clamp(parsed, TuningViewModel.IntelRatioMinimum, TuningViewModel.IntelRatioMaximum);
        Ratio = clamped;

        string expected = clamped.ToString(CultureInfo.InvariantCulture);
        if (value != expected)
            Text = expected;
    }

    partial void OnRatioChanged(int value)
    {
        string expected = value.ToString(CultureInfo.InvariantCulture);
        if (Text != expected)
            Text = expected;
    }

    public void SetSilently(int ratio)
    {
        Ratio = ratio;
        Text = ratio.ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>调校页的 Intel 分支：电压三平面 + 睿频八档。</summary>
public partial class TuningViewModel
{
    public const int IntelVoltageMinimum = -200;
    public const int IntelVoltageMaximum = 50;
    public const int IntelVoltageStep = 5;
    public const int IntelRatioMinimum = 8;
    public const int IntelRatioMaximum = 60;

    /// <summary>厂商由 Worker 下发，未知时按 AMD 处理。</summary>
    public bool IsIntel => WorkerStatus.Instance.IsIntel;

    private void OnWorkerStatusChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(WorkerStatus.IsIntel))
            return;

        OnPropertyChanged(nameof(IsIntel));
        OnPropertyChanged(nameof(CanSave));

        if (IsIntel)
            EnsureIntelFields();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplyIntel))]
    private bool _intelAvailable;

    /// <summary>Intel 通道就绪状态变化时整页遮罩跟着切。</summary>
    partial void OnIntelAvailableChanged(bool value)
    {
        if (IsIntel)
            SmuAvailable = value;

        ApplyIntelCommand.NotifyCanExecuteChanged();
        RestoreIntelCommand.NotifyCanExecuteChanged();
    }

    /// <summary>电压平面：核心、核显、缓存。</summary>
    public ObservableCollection<TuningNumericField> IntelVoltages { get; } = new();

    /// <summary>倍频上限八档。</summary>
    public ObservableCollection<IntelRatioItem> IntelRatios { get; } = new();

    /// <summary>PL1 / PL2 / Tau；0 表示不碰。</summary>
    public ObservableCollection<TuningNumericField> IntelLimits { get; } = new();

    private bool _intelFieldsReady;

    private void EnsureIntelFields()
    {
        if (_intelFieldsReady)
            return;

        IntelVoltages.Add(new TuningNumericField("核心电压", "处理器核心供电", "mV", 0, IntelVoltageMinimum, IntelVoltageMaximum, IntelVoltageStep));
        IntelVoltages.Add(new TuningNumericField("核显电压", "集成显卡供电", "mV", 0, IntelVoltageMinimum, IntelVoltageMaximum, IntelVoltageStep));
        IntelVoltages.Add(new TuningNumericField("缓存电压", "末级缓存供电", "mV", 0, IntelVoltageMinimum, IntelVoltageMaximum, IntelVoltageStep));

        for (int i = 0; i < IntelTuningCodec.RatioSlots; i++)
            IntelRatios.Add(new IntelRatioItem(i, IntelRatioMinimum));

        IntelLimits.Add(new TuningNumericField("持续功耗 PL1", "长时封装功耗上限", "W", 0, 0, 400, 5));
        IntelLimits.Add(new TuningNumericField("短时功耗 PL2", "短时封装功耗上限", "W", 0, 0, 500, 5));
        IntelLimits.Add(new TuningNumericField("短时窗口 Tau", "PL2 维持时间", "s", 0, 0, 128, 1));

        _intelFieldsReady = true;
    }

    /// <summary>Intel 下的「应用」：直接写 MSR，不经过方案。</summary>
    public bool CanApplyIntel => !IsBusy && IntelAvailable;

    private IntelTuningBlock? BuildIntelBlock()
    {
        if (!IsIntel || IntelVoltages.Count < 3)
            return null;

        int[] ratios = IntelRatios.Select(r => r.Ratio).ToArray();

        IntelTuningBlock block = new()
        {
            CoreMilliVolts = IntelVoltages[0].Value,
            GpuMilliVolts = IntelVoltages[1].Value,
            CacheMilliVolts = IntelVoltages[2].Value,
            Ratios = ratios.Length == IntelTuningCodec.RatioSlots ? ratios : Array.Empty<int>(),
            Pl1Watts = IntelLimits[0].Value > 0 ? IntelLimits[0].Value : null,
            Pl2Watts = IntelLimits[1].Value > 0 ? IntelLimits[1].Value : null,
            TauSeconds = IntelLimits[2].Value > 0 ? IntelLimits[2].Value : null
        };

        return block.IsEmpty ? null : block;
    }

    [RelayCommand(CanExecute = nameof(CanApplyIntel))]
    private async Task ApplyIntelAsync()
    {
        if (!_intelFieldsReady)
            return;

        IsBusy = true;

        try
        {
            // 读不到的项不发送：发出去会把「未知」写成 0。
            ApplyIntelTuningPayload request = new();

            if (IntelVoltages[0].IsAvailable)
                request.CoreMilliVolts = IntelVoltages[0].Value;
            if (IntelVoltages[1].IsAvailable)
                request.GpuMilliVolts = IntelVoltages[1].Value;
            if (IntelVoltages[2].IsAvailable)
                request.CacheMilliVolts = IntelVoltages[2].Value;

            if (IntelRatios.All(item => item.IsAvailable))
                request.Ratios = IntelRatios.Select(item => item.Ratio).ToArray();

            request.Pl1Watts = IntelLimits[0].Value > 0 ? IntelLimits[0].Value : null;
            request.Pl2Watts = IntelLimits[1].Value > 0 ? IntelLimits[1].Value : null;
            request.TauSeconds = IntelLimits[2].Value > 0 ? IntelLimits[2].Value : null;

            IpcOutcome<IntelTuningPayload> outcome = await WorkerBridge.Instance
                .ApplyIntelTuningAsync(request, ApplyTimeoutMs)
                .ConfigureAwait(true);

            await HandleIntelWriteAsync(outcome, "写入 Intel 调校").ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanApplyIntel))]
    private async Task RestoreIntelAsync()
    {
        IsBusy = true;

        try
        {
            IpcOutcome<IntelTuningPayload> outcome = await WorkerBridge.Instance
                .ApplyIntelTuningAsync(
                    new ApplyIntelTuningPayload { Restore = true },
                    ApplyTimeoutMs)
                .ConfigureAwait(true);

            await HandleIntelWriteAsync(outcome, "恢复 Intel 原始值").ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task HandleIntelWriteAsync(IpcOutcome<IntelTuningPayload> outcome, string action)
    {
        if (outcome.TransportFailed)
        {
            NotifyIf(true, $"{action}失败：后台服务未连接");
            return;
        }

        if (!outcome.Success || outcome.Value is null)
        {
            NotifyIf(true, $"{action}失败：{outcome.Message}");
            return;
        }

        ApplyIntelPayload(outcome.Value);
    }

    /// <summary>与 Worker 对数：Intel 平台走 MSR 通道，不用 SMU 快照。</summary>
    private async Task RefreshIntelAsync(bool notifyOnFailure)
    {
        EnsureIntelFields();

        IpcOutcome<IntelTuningPayload> outcome = await WorkerBridge.Instance
            .QueryIntelTuningAsync(SnapshotTimeoutMs)
            .ConfigureAwait(true);

        if (outcome.TransportFailed)
        {
            MarkWorkerUnreachable("无法读取 Intel 调校值。后台服务未响应");
            NotifyIf(notifyOnFailure, "后台服务未连接，未能读取硬件当前值");
            return;
        }

        if (!outcome.Success || outcome.Value is null || !outcome.Value.Available)
        {
            IntelAvailable = false;
            WorkerConnected = true;
            SmuAvailable = false;
            BlockingTitle = "调校通道不可用";
            BlockingDetail = outcome.Value?.Error ?? outcome.Message ?? "Intel MSR 模块未就绪";
            NotifyIf(notifyOnFailure, "无法读取 Intel 调校值");
            return;
        }

        IntelAvailable = true;
        WorkerConnected = true;
        ApplyIntelPayload(outcome.Value);
    }

    private void ApplyIntelPayload(IntelTuningPayload payload)
    {
        EnsureIntelFields();

        _suppressDirty = true;
        try
        {
            ApplyNumericField(IntelVoltages[0], payload.CoreMilliVolts, IntelVoltageMinimum, IntelVoltageMaximum);
            ApplyNumericField(IntelVoltages[1], payload.GpuMilliVolts, IntelVoltageMinimum, IntelVoltageMaximum);
            ApplyNumericField(IntelVoltages[2], payload.CacheMilliVolts, IntelVoltageMinimum, IntelVoltageMaximum);

            ApplyNumericField(IntelLimits[0], payload.Pl1Watts ?? 0, 0, 400);
            ApplyNumericField(IntelLimits[1], payload.Pl2Watts ?? 0, 0, 500);
            ApplyNumericField(IntelLimits[2], payload.TauSeconds ?? 0, 0, 128);

            int[] ratios = payload.Ratios ?? Array.Empty<int>();
            for (int i = 0; i < IntelRatios.Count; i++)
            {
                IntelRatioItem item = IntelRatios[i];
                if (i < ratios.Length && ratios[i] > 0)
                {
                    item.IsUnavailable = false;
                    item.SetSilently(ratios[i]);
                }
                else
                {
                    item.IsUnavailable = true;
                }
            }
        }
        finally
        {
            _suppressDirty = false;
        }
    }

    private static void ApplyNumericField(TuningNumericField field, int? value, int minimum, int maximum)
    {
        if (value.HasValue)
        {
            field.IsUnavailable = false;
            field.SetSilently(Math.Clamp(value.Value, minimum, maximum));
        }
        else
        {
            field.IsUnavailable = true;
        }
    }
}
