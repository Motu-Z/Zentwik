using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Zentwik.Domain.Plans;
using Zentwik.UI.Services;

namespace Zentwik.UI.ViewModels;

/// <summary>
/// Curve Shaper 的一个点：频段（行）× 温段（列）。
/// 单位与 CO 同口径，是无量纲 step，不是 mV；钳制 [-50, +30]（工具侧软限制）。
/// </summary>
public sealed partial class CurveShaperPoint : ObservableObject
{
    public const int Minimum = -50;
    public const int Maximum = 30;

    /// <summary>SMU Debug Tool 的 5 个频段名（最低 / 低 / 中 / 高 / 最高）。</summary>
    private static readonly string[] TierLabels = ["最低频段", "低频段", "中频段", "高频段", "最高频段"];

    private static readonly string[] BandLabels = ["低温", "中温", "高温"];

    private int _value;
    private string _text;
    private bool _suppress;

    public CurveShaperPoint(int tier, int band, int value)
    {
        Tier = tier;
        Band = band;
        _value = Math.Clamp(value, Minimum, Maximum);
        _text = _value.ToString(CultureInfo.InvariantCulture);
    }

    public int Tier { get; }

    public int Band { get; }

    public string TierLabel => TierLabels[Tier];

    public string BandLabel => BandLabels[Band];

    public string AutomationName => $"{TierLabel} {BandLabel} Curve Shaper 偏移";

    public int Value
    {
        get => _value;
        set
        {
            int clamped = Math.Clamp(value, Minimum, Maximum);
            if (!SetProperty(ref _value, clamped))
            {
                return;
            }

            if (!_suppress)
            {
                SyncText();
            }
        }
    }

    /// <summary>输入框文本，保留「-」「空」这类中间态。</summary>
    public string Text
    {
        get => _text;
        set
        {
            if (!SetProperty(ref _text, value))
            {
                return;
            }

            if (_suppress)
            {
                return;
            }

            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                return;
            }

            Value = parsed;

            // 越界被钳制时把框里的字纠回真实值，别让显示和值不一致。
            if (!string.Equals(value, _value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                SyncText();
            }
        }
    }

    /// <summary>回读 / 取消时静默换值，不把这次赋值当用户输入再绕一圈。</summary>
    public void SetSilently(int value)
    {
        _suppress = true;
        try
        {
            Value = value;
            _text = _value.ToString(CultureInfo.InvariantCulture);
            OnPropertyChanged(nameof(Text));
        }
        finally
        {
            _suppress = false;
        }
    }

    private void SyncText()
    {
        string text = _value.ToString(CultureInfo.InvariantCulture);
        if (string.Equals(_text, text, StringComparison.Ordinal))
        {
            return;
        }

        _suppress = true;
        try
        {
            Text = text;
        }
        finally
        {
            _suppress = false;
        }
    }
}

public partial class TuningViewModel
{
    /// <summary>电压曲线调校方式：Curve Optimizer 或 Curve Shaper，同一时刻只能有一个在生效。</summary>
    public enum TuningCurveMode
    {
        Optimizer,
        Shaper,
    }

    /// <summary>频率控制方式：FMax 上限或运行时 OC，同一时刻只能有一个在生效。</summary>
    public enum TuningFreqMode
    {
        FMax,
        Oc,
    }

    private bool _isCurveShaperSupported;
    private string _curveShaperHint = string.Empty;
    private bool _isOcSupported;
    private string _ocStatusText = string.Empty;
    private string _ocAllCoreMhzInput = string.Empty;
    private string _ocCpuMillivoltsInput = string.Empty;
    private string _ocPboScalarInput = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCurveOptimizer))]
    [NotifyPropertyChangedFor(nameof(IsCurveShaper))]
    private TuningCurveMode _curveMode = TuningCurveMode.Optimizer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFreqFMax))]
    [NotifyPropertyChangedFor(nameof(IsFreqOc))]
    private TuningFreqMode _freqMode = TuningFreqMode.FMax;

    /// <summary>分段控件绑 bool：RadioButton 的 IsChecked 只能双向绑 bool。</summary>
    public bool IsCurveOptimizer
    {
        get => CurveMode == TuningCurveMode.Optimizer;
        set
        {
            if (value)
                CurveMode = TuningCurveMode.Optimizer;
        }
    }

    public bool IsCurveShaper
    {
        get => CurveMode == TuningCurveMode.Shaper;
        set
        {
            if (value)
                CurveMode = TuningCurveMode.Shaper;
        }
    }

    public bool IsFreqFMax
    {
        get => FreqMode == TuningFreqMode.FMax;
        set
        {
            if (value)
                FreqMode = TuningFreqMode.FMax;
        }
    }

    public bool IsFreqOc
    {
        get => FreqMode == TuningFreqMode.Oc;
        set
        {
            if (value)
                FreqMode = TuningFreqMode.Oc;
        }
    }

    /// <summary>Curve Shaper 的 15 个点，行优先（频段 0→4，各自 低/中/高 温段）。</summary>
    public ObservableCollection<CurveShaperPoint> CurveShaperPoints { get; } = new();

    public bool IsCurveShaperSupported
    {
        get => _isCurveShaperSupported;
        private set
        {
            if (SetProperty(ref _isCurveShaperSupported, value))
            {
                OnPropertyChanged(nameof(CurveShaperStatusText));
                OnPropertyChanged(nameof(CanSave));
            }
        }
    }

    public string CurveShaperHint
    {
        get => _curveShaperHint;
        private set
        {
            if (SetProperty(ref _curveShaperHint, value))
            {
                OnPropertyChanged(nameof(CurveShaperStatusText));
            }
        }
    }

    public string CurveShaperStatusText => IsCurveShaperSupported
        ? "5 个频段 × 3 个温段，单位与 CO 相同的 step（非 mV），范围 −50 ~ +30。"
        : (string.IsNullOrWhiteSpace(CurveShaperHint)
            ? "Curve Shaper 不可用：需 Zen 5 且 BIOS 未关闭该功能。"
            : CurveShaperHint);

    public bool IsOcSupported
    {
        get => _isOcSupported;
        private set
        {
            if (SetProperty(ref _isOcSupported, value))
            {
                OnPropertyChanged(nameof(OcStatusText));
                OnPropertyChanged(nameof(CanSave));
            }
        }
    }

    public string OcStatusText
    {
        get => _ocStatusText;
        private set => SetProperty(ref _ocStatusText, value);
    }

    /// <summary>运行时 OC：全核频率（MHz）。空 = 本次不写该项。</summary>
    public string OcAllCoreMhzInput
    {
        get => _ocAllCoreMhzInput;
        set
        {
            if (SetProperty(ref _ocAllCoreMhzInput, value))
            {
                MarkDirty();
            }
        }
    }

    /// <summary>运行时 OC：CPU 电压（mV）。空 = 本次不写该项。</summary>
    public string OcCpuMillivoltsInput
    {
        get => _ocCpuMillivoltsInput;
        set
        {
            if (SetProperty(ref _ocCpuMillivoltsInput, value))
            {
                MarkDirty();
            }
        }
    }

    /// <summary>运行时 OC：PBO Scalar（×100，100 = 1.00×）。空 = 本次不写该项。</summary>
    public string OcPboScalarInput
    {
        get => _ocPboScalarInput;
        set
        {
            if (SetProperty(ref _ocPboScalarInput, value))
            {
                MarkDirty();
            }
        }
    }

    /// <summary>CP 电压的允许范围（与后端 OcWriteRequest 的约定一致）。</summary>
    public int OcVoltageMinimum => 500;

    public int OcVoltageMaximum => 1550;

    public int OcPboScalarMinimum => 100;

    public int OcPboScalarMaximum => 500;

    /// <summary>构造函数里铺 15 个点；脏标记等由外层统一处理。</summary>
    private void InitializeCurveShaperPoints()
    {
        if (CurveShaperPoints.Count > 0)
        {
            return;
        }

        for (int tier = 0; tier < CurveShaperConfig.TierCount; tier++)
        {
            for (int band = 0; band < CurveShaperConfig.BandCount; band++)
            {
                CurveShaperPoint point = new(tier, band, 0);
                point.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(CurveShaperPoint.Value))
                    {
                        MarkDirty();
                    }
                };
                CurveShaperPoints.Add(point);
            }
        }
    }

    /// <summary>CS 15 点的当前值，按行优先展开。</summary>
    private int[] CurveShaperPayload() =>
        CurveShaperPoints.Select(static point => point.Value).ToArray();

    private void ApplyCurveShaperValues(IReadOnlyList<int>? values)
    {
        if (CurveShaperPoints.Count == 0)
        {
            return;
        }

        _suppressDirty = true;
        try
        {
            for (int i = 0; i < CurveShaperPoints.Count; i++)
            {
                int value = values is not null && i < values.Count ? values[i] : 0;
                CurveShaperPoints[i].SetSilently(value);
            }
        }
        finally
        {
            _suppressDirty = false;
        }
    }

    /// <summary>OC 三个输入框的当前值；空串 / 非数字一律当「不写该项」。</summary>
    private RuntimeOcConfig? BuildRuntimeOc()
    {
        int? allMhz = ParseOptional(OcAllCoreMhzInput);
        int? millivolts = ParseOptional(OcCpuMillivoltsInput);
        int? scalar = ParseOptional(OcPboScalarInput);

        if (allMhz is null && millivolts is null && scalar is null)
        {
            return null;
        }

        return new RuntimeOcConfig
        {
            AllCoreMhz = allMhz,
            CpuMilliVolts = millivolts,
            PboScalar = scalar,
        };
    }

    private static int? ParseOptional(string text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : null;

    /// <summary>
    /// 探测 Curve Shaper 与运行时 OC 能力。只读，不写硬件；
    /// 页面初始化时探一次，结果决定两个分段选项是否可点。
    /// </summary>
    private async Task ProbeCurveAndOcAsync()
    {
        var conn = await WorkerBridge.Instance.GetConnectionAsync().ConfigureAwait(true);
        if (conn is null)
        {
            return;
        }

        try
        {
            var cs = await conn.ProbeCurveShaperAsync().ConfigureAwait(true);
            IsCurveShaperSupported = cs.Supported;
            CurveShaperHint = cs.Supported ? string.Empty : "Curve Shaper 不可用：需 Zen 5 且 BIOS 未关闭该功能。";
            if (cs.Values is { Length: CurveShaperConfig.ValueCount } values
                && PlanHub.Tuning.Current?.CurveShaper is null)
            {
                // 方案里存过 CS 就以方案为准，别让硬件当前值盖掉用户保存的配置。
                ApplyCurveShaperValues(values);
            }
        }
        catch
        {
            IsCurveShaperSupported = false;
            CurveShaperHint = "Curve Shaper 探测失败。";
        }

        try
        {
            var oc = await conn.ProbeOcAsync().ConfigureAwait(true);
            IsOcSupported = oc.Supported;
            OcStatusText = oc.Detail ?? (oc.Supported ? "运行时 OC 可用。" : "运行时 OC 不可用：需在 BIOS 中启用超频。");
        }
        catch
        {
            IsOcSupported = false;
            OcStatusText = "运行时 OC 探测失败。";
        }

        // 切到不支持的档位会让整页停在不可保存状态，探测完退回可用项。
        if (CurveMode == TuningCurveMode.Shaper && !IsCurveShaperSupported)
        {
            CurveMode = TuningCurveMode.Optimizer;
        }

        if (FreqMode == TuningFreqMode.Oc && !IsOcSupported)
        {
            FreqMode = TuningFreqMode.FMax;
        }
    }
}
