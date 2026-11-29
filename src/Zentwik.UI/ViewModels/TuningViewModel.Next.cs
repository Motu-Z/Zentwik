using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Zentwik.Contracts.Dto;
using Zentwik.Domain.Plans;
using Zentwik.UI.Services;

namespace Zentwik.UI.ViewModels;

public partial class TuningViewModel
{
    private bool _isCurveShaperSupported;
    private string _curveShaperHint = string.Empty;
    private bool _isOcSupported;
    private string _ocStatusText = string.Empty;
    private string _ocAllCoreMhzInput = string.Empty;
    private string _ocCpuMillivoltsInput = string.Empty;
    private string _ocPboScalarInput = string.Empty;

    public ObservableCollection<int> CurveShaperValues { get; } = new(new int[CurveShaperConfig.ValueCount]);

    public bool IsCurveShaperSupported
    {
        get => _isCurveShaperSupported;
        private set
        {
            if (SetProperty(ref _isCurveShaperSupported, value))
            {
                OnPropertyChanged(nameof(CurveShaperStatusText));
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
        ? "Curve Shaper (0x84/0xA6) 可用"
        : (string.IsNullOrWhiteSpace(CurveShaperHint) ? WorkerBridge.Instance.Catalog["plans.cs_unsupported"] : CurveShaperHint);

    public bool IsOcSupported
    {
        get => _isOcSupported;
        private set => SetProperty(ref _isOcSupported, value);
    }

    public string OcStatusText
    {
        get => _ocStatusText;
        private set => SetProperty(ref _ocStatusText, value);
    }

    public string OcAllCoreMhzInput
    {
        get => _ocAllCoreMhzInput;
        set => SetProperty(ref _ocAllCoreMhzInput, value);
    }

    public string OcCpuMillivoltsInput
    {
        get => _ocCpuMillivoltsInput;
        set => SetProperty(ref _ocCpuMillivoltsInput, value);
    }

    public string OcPboScalarInput
    {
        get => _ocPboScalarInput;
        set => SetProperty(ref _ocPboScalarInput, value);
    }

    public IAsyncRelayCommand ProbeNextFeaturesCommand => _probeNextFeaturesCommand ??= new AsyncRelayCommand(ProbeNextFeaturesAsync);
    private AsyncRelayCommand? _probeNextFeaturesCommand;

    public IAsyncRelayCommand ApplyDirectCoCommand => _applyDirectCoCommand ??= new AsyncRelayCommand(ApplyDirectCoAsync);
    private AsyncRelayCommand? _applyDirectCoCommand;

    public IAsyncRelayCommand ApplyDirectFMaxCommand => _applyDirectFMaxCommand ??= new AsyncRelayCommand(ApplyDirectFMaxAsync);
    private AsyncRelayCommand? _applyDirectFMaxCommand;

    public IAsyncRelayCommand ApplyCurveShaperPlanCommand => _applyCurveShaperPlanCommand ??= new AsyncRelayCommand(ApplyCurveShaperPlanAsync);
    private AsyncRelayCommand? _applyCurveShaperPlanCommand;

    public IAsyncRelayCommand ApplyDirectOcCommand => _applyDirectOcCommand ??= new AsyncRelayCommand(ApplyDirectOcAsync);
    private AsyncRelayCommand? _applyDirectOcCommand;

    public IAsyncRelayCommand SaveIntelPlanCommand => _saveIntelPlanCommand ??= new AsyncRelayCommand(SaveIntelPlanAsync);
    private AsyncRelayCommand? _saveIntelPlanCommand;

    public async Task ProbeNextFeaturesAsync()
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
            CurveShaperHint = cs.Supported ? string.Empty : WorkerBridge.Instance.Catalog["plans.cs_unsupported"];
            if (cs.Values is { Length: CurveShaperConfig.ValueCount } vals)
            {
                for (var i = 0; i < CurveShaperConfig.ValueCount; i++)
                {
                    CurveShaperValues[i] = vals[i];
                }
            }
        }
        catch
        {
            IsCurveShaperSupported = false;
            CurveShaperHint = WorkerBridge.Instance.Catalog["plans.cs_unsupported"];
        }

        try
        {
            var oc = await conn.ProbeOcAsync().ConfigureAwait(true);
            IsOcSupported = oc.Supported;
            OcStatusText = oc.Detail ?? (oc.Supported ? "OC 可用" : WorkerBridge.Instance.Catalog["tuning.oc.unavailable"]);
        }
        catch
        {
            IsOcSupported = false;
            OcStatusText = WorkerBridge.Instance.Catalog["tuning.oc.unavailable"];
        }
    }

    private async Task ApplyDirectCoAsync()
    {
        var conn = await WorkerBridge.Instance.GetConnectionAsync().ConfigureAwait(true);
        if (conn is null)
        {
            return;
        }

        var list = new List<CoreOffsetDto>(CoreMargins.Count);
        foreach (var core in CoreMargins)
        {
            list.Add(new CoreOffsetDto(core.Index, core.Margin, null));
        }

        if (list.Count == 0)
        {
            return;
        }

        var res = await conn.WriteCoAsync(new CoWriteRequest(list)).ConfigureAwait(true);
        if (res.Success)
        {
            ToastService.Instance.ShowSuccess(WorkerBridge.Instance.Catalog.Get("notice.direct.co_applied", res.Cores.Count));
        }
        else
        {
            ToastService.Instance.ShowError(res.Error ?? "CO 直写失败");
        }
    }

    private async Task ApplyDirectFMaxAsync()
    {
        var conn = await WorkerBridge.Instance.GetConnectionAsync().ConfigureAwait(true);
        if (conn is null)
        {
            return;
        }

        var res = await conn.WriteFMaxAsync(new FMaxWriteRequest(FMaxMHz)).ConfigureAwait(true);
        if (res.Success)
        {
            ToastService.Instance.ShowSuccess(WorkerBridge.Instance.Catalog.Get("notice.direct.fmax_applied", res.ActualMhz ?? FMaxMHz));
        }
        else
        {
            ToastService.Instance.ShowError(res.Error ?? "FMax 直写失败");
        }
    }

    private async Task ApplyCurveShaperPlanAsync()
    {
        var conn = await WorkerBridge.Instance.GetConnectionAsync().ConfigureAwait(true);
        if (conn is null || !IsCurveShaperSupported)
        {
            return;
        }

        var now = DateTimeOffset.Now;
        var plan = new CpuTuningPlan
        {
            Id = "ui-curve-shaper",
            Name = "Curve Shaper",
            CurveShaper = new CurveShaperConfig { Values = [.. CurveShaperValues] },
            CreatedAt = now,
            UpdatedAt = now,
        };
        await conn.SavePlanAsync(plan).ConfigureAwait(true);
        var outcome = await conn.ApplyPlanAsync(plan.Id).ConfigureAwait(true);
        ToastService.Instance.ShowSuccess($"Curve Shaper：{outcome.State}");
    }

    private async Task ApplyDirectOcAsync()
    {
        var conn = await WorkerBridge.Instance.GetConnectionAsync().ConfigureAwait(true);
        if (conn is null)
        {
            return;
        }

        int? allMhz = int.TryParse(OcAllCoreMhzInput, NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : null;
        int? mv = int.TryParse(OcCpuMillivoltsInput, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
        int? scalar = int.TryParse(OcPboScalarInput, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : null;

        var res = await conn.WriteOcAsync(new OcWriteRequest(null, allMhz, null, null, mv, scalar)).ConfigureAwait(true);
        if (res.Success)
        {
            ToastService.Instance.ShowSuccess(res.Accepted.Count > 0 ? string.Join("；", res.Accepted) : WorkerBridge.Instance.Catalog["notice.direct.oc_applied"]);
        }
        else
        {
            ToastService.Instance.ShowError(res.Error ?? "OC 写入失败");
        }
    }

    private async Task SaveIntelPlanAsync()
    {
        var conn = await WorkerBridge.Instance.GetConnectionAsync().ConfigureAwait(true);
        if (conn is null || IntelVoltages.Count == 0)
        {
            return;
        }

        var coreMv = IntelVoltages[0].Value;
        var now = DateTimeOffset.Now;
        var plan = new CpuTuningPlan
        {
            Id = $"intel-{now:yyyyMMddHHmmss}",
            Name = $"Intel {coreMv}mV",
            IntelVoltageOffsetMillivolts = coreMv,
            CreatedAt = now,
            UpdatedAt = now,
        };
        await conn.SavePlanAsync(plan).ConfigureAwait(true);
        ToastService.Instance.ShowSuccess($"已保存 Intel 调校方案：{plan.Name}");
    }
}
