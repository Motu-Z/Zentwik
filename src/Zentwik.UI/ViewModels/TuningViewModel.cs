using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zentwik.Core.Ipc;
using Zentwik.Core.Services;
using Zentwik.UI.Services;
using DomainPlans = Zentwik.Domain.Plans;

namespace Zentwik.UI.ViewModels;

/// <summary>调校页视图模型：逐核 CO + FMax 的唯一状态与唯一出口</summary>
public partial class TuningViewModel : ObservableObject
{
    private const string SmuUnavailableHint = "请确保已安装 PawnIO 驱动并以管理员权限运行";

    /// <summary>每个 CCD 的核数，与 SmuSession 的 CoreMask 分组一致。</summary>
    private const int CoresPerCcd = 8;

    // 状态查询只读内存字段；快照要真读一次硬件；
    // 下发放到 75 秒是为了盖住 Worker 等 PawnIO 的 60 秒。
    private const int StatusTimeoutMs = 2_000;
    private const int SnapshotTimeoutMs = 15_000;
    private const int ApplyTimeoutMs = 75_000;

    /// <summary>诊断用：<c>--cores=N</c> 改初始格子数。</summary>
    public static int SeedCoreCount { get; set; } = 16;

    /// <summary>诊断用：<c>--smu=off</c> 强制整页不可用。</summary>
    public static bool ForceSmuOffline { get; set; }

    /// <summary>诊断用：--screenshot 时不发 IPC</summary>
    public static bool SuppressWorkerInit { get; set; }

    /// <summary>处理器型号。与侧栏同源，只在关于页与诊断里用。</summary>
    [ObservableProperty]
    private string _cpuName = CpuInfo.Name;

    /// <summary>物理核心数 = 逐核 CO 的格子数。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GroupColumns))]
    private int _cpuCoreCount = SeedCoreCount;

    /// <summary>CCD 组的排布列数：双 CCD 并排，单 CCD 占满一行。</summary>
    public int GroupColumns => CpuCoreCount > CoresPerCcd ? 2 : 1;

    /// <summary>SMU 是否可写。false 时整页遮罩、「保存并应用」禁用。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private bool _smuAvailable = !ForceSmuOffline;

    /// <summary>管道是否连通。与 <see cref="SmuAvailable"/> 分开：连上了也可能不可写。</summary>
    [ObservableProperty]
    private bool _workerConnected;

    /// <summary>遮罩标题。取值为「SMU 接口不可用」或「后台服务未连接」。</summary>
    [ObservableProperty]
    private string _blockingTitle = "SMU 接口不可用";

    /// <summary>遮罩说明。SMU 不可用时优先用 Worker 回的原因。</summary>
    [ObservableProperty]
    private string _blockingDetail = SmuUnavailableHint;

    /// <summary>逐核偏移项。长度 = <see cref="CpuCoreCount"/>，核数变了整段重建。</summary>
    public ObservableCollection<CoreMarginItem> CoreMargins { get; } = new();

    /// <summary>按 CCD 分组的视图，组内元素与 <see cref="CoreMargins"/> 是同一批实例。</summary>
    public ObservableCollection<CoreGroupItem> CoreGroups { get; } = new();

    /// <summary>逐核 CO 的上下限</summary>
    public int CoreMarginMinimum => SmuReader.CoMin;

    public int CoreMarginMaximum => SmuReader.CoMax;

    public int CoreMarginStep => 1;

    /// <summary>偏移编辑粒度：全核一个值 / 每 CCD 一个值 / 每核一个值。</summary>
    public enum TuningScope
    {
        AllCores,
        PerCcd,
        PerCore,
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsScopeAllCores))]
    [NotifyPropertyChangedFor(nameof(IsScopePerCcd))]
    [NotifyPropertyChangedFor(nameof(IsScopePerCore))]
    private TuningScope _marginScope = TuningScope.PerCore;

    /// <summary>三档各自绑一个 bool：RadioButton 的 IsChecked 只能双向绑 bool。</summary>
    public bool IsScopeAllCores
    {
        get => MarginScope == TuningScope.AllCores;
        set
        {
            if (value)
                MarginScope = TuningScope.AllCores;
        }
    }

    public bool IsScopePerCcd
    {
        get => MarginScope == TuningScope.PerCcd;
        set
        {
            if (value)
                MarginScope = TuningScope.PerCcd;
        }
    }

    public bool IsScopePerCore
    {
        get => MarginScope == TuningScope.PerCore;
        set
        {
            if (value)
                MarginScope = TuningScope.PerCore;
        }
    }

    /// <summary>全核档的偏移：显示取第一个可读核，写入时全部核同值。</summary>
    public int AllCoreMargin
    {
        get => CoreMargins.FirstOrDefault(item => !item.IsUnavailable)?.Margin ?? 0;
        set
        {
            if (!SmuAvailable || IsBusy)
                return;

            int clamped = Math.Clamp(value, CoreMarginMinimum, CoreMarginMaximum);

            foreach (CoreMarginItem item in CoreMargins)
                item.Margin = clamped;
        }
    }

    /// <summary>全核档输入框的文本，保留「-」「空」这类输入中间态。</summary>
    public string AllCoreText
    {
        get => _allCoreText;
        set
        {
            if (!SetProperty(ref _allCoreText, value))
                return;

            // 回写文本也会进 setter，此时不能把值当作用户输入再写一遍全部核。
            if (_syncingAllCoreText)
                return;

            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                return;

            AllCoreMargin = parsed;
        }
    }

    private string _allCoreText = "0";
    private bool _syncingAllCoreText;

    private void SyncAllCoreText()
    {
        if (_syncingAllCoreText)
            return;

        _syncingAllCoreText = true;
        AllCoreText = AllCoreMargin.ToString(CultureInfo.InvariantCulture);
        _syncingAllCoreText = false;
    }

    [RelayCommand]
    private void StepAllCore(string? delta)
    {
        AllCoreMargin += delta == "-" ? -CoreMarginStep : CoreMarginStep;
        SyncAllCoreText();
    }

    [RelayCommand]
    private void ZeroAllCore() => StepAllCoreTo(0);

    private void StepAllCoreTo(int value)
    {
        AllCoreMargin = value;
        SyncAllCoreText();
    }

    /// <summary>全部核心同时加减 / 归零：先把 16 格铺成同一档再逐核微调。</summary>
    [RelayCommand]
    private void ShiftAllCores(string? delta)
    {
        int step = delta == "-" ? -CoreMarginStep : CoreMarginStep;
        ApplyToAll(item => item.Margin += step);
    }

    [RelayCommand]
    private void ZeroAllCores() => ApplyToAll(item => item.Margin = 0);

    private void ApplyToAll(Action<CoreMarginItem> action)
    {
        if (!SmuAvailable || IsBusy)
        {
            return;
        }

        foreach (CoreMarginItem item in CoreMargins)
        {
            action(item);
        }
    }

    /// <summary>频率上限（MHz）。</summary>
    [ObservableProperty]
    private int _fMaxMHz;

    /// <summary>FMax 输入框的文本</summary>
    public string FMaxText
    {
        get => _fMaxText;
        set
        {
            if (!SetProperty(ref _fMaxText, value))
            {
                return;
            }

            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                // 空串 / 非数字：不接受，把框里的字纠回当前值。
                SyncFMaxText();
                return;
            }

            FMaxMHz = Math.Clamp(parsed, FMaxMinimum, FMaxMaximum);
            SyncFMaxText();
        }
    }

    private string _fMaxText = string.Empty;

    /// <summary>可调下限（MHz）</summary>
    [ObservableProperty]
    private int _fMaxMinimum = (int)SmuReader.FMaxMin;

    /// <summary>可调上限（MHz）。同上，快照给 0 时退到 <see cref="SmuReader.FMaxMax"/>。</summary>
    [ObservableProperty]
    private int _fMaxMaximum = (int)SmuReader.FMaxMax;

    public int FMaxStepMHz => 10;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOperate))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private bool _isDirty;

    /// <summary>回读 / 取消是否可点：只受「正在通信」限制</summary>
    public bool CanOperate => !IsBusy;

    /// <summary>顶栏按钮的文案与可点状态都取自这一类方案的会话。</summary>
    public PlanScope Plans => PlanHub.Tuning;

    /// <summary>「保存并应用」是否可点：有改动、SMU 可写、且当前没有正在跑的通信。</summary>
    /// <summary>
    /// 「保存并应用」是否可点。没有方案时不看改动：此时点下去是把当前值存成一份新方案，
    /// 硬件本来就是这些值，语义成立，按钮也不该灰着。
    /// </summary>
    public bool CanSave =>
        !IsBusy
        && SmuAvailable
        && (IsDirty || (PlanHub.Tuning.Current is null && !PlanHub.SuppressWorkerInit));

    /// <summary>界面挂载期间冻结脏标记</summary>
    public bool FreezeDirty { get; set; }

    /// <summary>上一次「已生效」的一组值。「取消」回到这里，「回读」后同步更新。</summary>
    private int[] _baselineMargins = Array.Empty<int>();

    /// <summary>上一次生效的 Curve Shaper 15 点（仅 Shaper 档使用）。</summary>
    private int[] _baselineCurveShaper = Array.Empty<int>();

    private int _baselineFMax;

    /// <summary>上一次生效的运行时 OC 三个输入（原样保存字符串，空串表示不写该项）。</summary>
    private string _baselineOcAllCore = string.Empty;

    private string _baselineOcMillivolts = string.Empty;

    private string _baselineOcPboScalar = string.Empty;

    /// <summary>Intel 基线：核心/核显/缓存电压 + 八档倍频。</summary>
    private int[] _baselineIntel = Array.Empty<int>();

    /// <summary>构造函数已跑完。为 false 时任何赋值都不算改动。</summary>
    private bool _ready;

    /// <summary>正在批量写入（读快照 / 取消 / 换方案），期间的赋值不算改动。</summary>
    private bool _suppressDirty;

    /// <summary>是否已经跟 Worker 对过一次数（初始化只做一次）。</summary>
    private bool _syncedWithWorker;

    /// <summary>上一次加载时用的方案 Id，用来判断「方案换人了没有」。</summary>
    private string? _loadedProfileId;

    public TuningViewModel()
    {
        int[] seed = BuildSeed(CpuCoreCount);

        for (int i = 0; i < seed.Length; i++)
        {
            CoreMargins.Add(CreateItem(i, seed[i]));
        }

        RebuildCoreGroups(seed.Length);

        SyncAllCoreText();

        InitializeCurveShaperPoints();

        _fMaxMHz = 4750;
        _fMaxText = _fMaxMHz.ToString(CultureInfo.InvariantCulture);

        _baselineFMax = _fMaxMHz;
        _baselineMargins = Snapshot();
        _baselineCurveShaper = CurveShaperPayload();

        _ready = true;

        // 方案值在内存里（列表是 query-profiles 一次带回来的）：
        // 有就先显示，别让界面先闪一遍占位值再被覆盖。
        LoadProfileValues();

        // 面板底部按钮脏值时改成「保存至」：只写 plans.json，不碰 SMU。
        // 判据不能带 IsDirty：回读后页面是硬件真值、方案是旧值，此时按钮该能保存。
        PlanHub.Tuning.CanSavePending = () => !IsBusy;
        PlanHub.Tuning.SavePending = () => _ = SaveToPlanAsync();

        // 顶栏切方案 = 本页换一组值。用弱事件订阅：页面实例被外壳缓存着，
        // 但自检会造很多个，普通订阅会在单例上留下一串永不释放的强引用。
        System.Windows.WeakEventManager<PlanScope, EventArgs>.AddHandler(
            PlanHub.Tuning,
            nameof(PlanScope.CurrentChanged),
            OnCurrentProfileChanged);

        // 厂商是连上 Worker 之后才知道的，界面按它切 AMD / Intel 两套表单。
        WorkerStatus.Instance.PropertyChanged += OnWorkerStatusChanged;
    }

    /// <summary>与 Worker 对一次数：SMU 是否可写、硬件当前值、当前方案存的值</summary>
    public async Task InitializeAsync()
    {
        if (_syncedWithWorker)
        {
            return;
        }

        _syncedWithWorker = true;

        if (SuppressWorkerInit)
        {
            return;
        }

        // 方案列表可能还在路上（窗口启动时并行拉取）。
        // 这里是幂等的：已经同步过就立刻返回。
        await PlanHub.Tuning.InitializeAsync().ConfigureAwait(true);

        await RefreshFromWorkerAsync(notifyOnFailure: false).ConfigureAwait(true);

        // 两个互斥调校方式的能力决定分段选项能不能点，只在 AMD 平台有意义。
        if (!WorkerStatus.Instance.IsIntel)
        {
            await ProbeCurveAndOcAsync().ConfigureAwait(true);
        }
    }

    /// <summary>回读：从硬件重读 CO / FMax，并把它作为新基线。</summary>
    [RelayCommand(CanExecute = nameof(CanOperate))]
    private async Task ReadbackAsync()
        => await RefreshFromWorkerAsync(notifyOnFailure: true, reloadPlan: false).ConfigureAwait(true);

    /// <summary>保存并应用：先存进当前方案，再下发硬件</summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task ApplyAsync()
    {
        // 一份方案都没有时不能闷声建：先把要建的名字摆给用户看。
        if (PlanHub.Tuning.Current is null && !PlanHub.SuppressWorkerInit)
        {
            string name = PlanHub.Tuning.NextNewName;

            ConfirmService.Instance.Request(
                "当前没有调校方案",
                new[] { $"是否新建「{name}」并应用当前参数" },
                () => Fire(() => ApplyCoreAsync(name)),
                "新建并应用");

            return;
        }

        await ApplyCoreAsync(null).ConfigureAwait(true);
    }

    /// <summary>真正执行：存进方案（必要时新建）再下发</summary>
    private async Task ApplyCoreAsync(string? newPlanName)
    {
        IsBusy = true;

        try
        {
            TuningSaveSet set = BuildSaveSet();

            // 先存进方案再下发：应用读的是方案，保存失败要说清是哪一步出的问题。
            PlanItem? saved = await PlanHub.Tuning
                .SaveAsync(
                    set.CoreMargins,
                    set.FMaxMhz,
                    name: newPlanName ?? PlanHub.Tuning.Current?.Name,
                    curveShaper: set.CurveShaper,
                    intelCoreMilliVolts: set.IntelCoreMilliVolts,
                    intelGraphicsMilliVolts: set.IntelGraphicsMilliVolts,
                    intelCacheMilliVolts: set.IntelCacheMilliVolts,
                    intelRatios: set.IntelRatios,
                    ocAllCoreMhz: set.OcAllCoreMhz,
                    ocCpuMilliVolts: set.OcCpuMilliVolts,
                    ocPboScalar: set.OcPboScalar)
                .ConfigureAwait(true);

            if (saved is null)
                return;

            IpcOutcome<string> outcome = await WorkerBridge.Instance
                .ApplyPlanAsync(PlanKind.Tuning, saved.Id, ApplyTimeoutMs)
                .ConfigureAwait(true);

            if (outcome.TransportFailed)
            {
                MarkWorkerUnreachable("写入过程中与后台服务的连接中断，无法确认是否已生效");
                ToastService.Instance.ShowError("后台服务未连接，调校未写入");
                return;
            }

            if (!outcome.Success)
            {
                ToastService.Instance.Show(
                    string.IsNullOrEmpty(outcome.Message) ? "调校未生效" : outcome.Message);
                return;
            }

            RememberSaveSet(set);
            AcceptCurrentAsBaseline();
            ToastService.Instance.Show($"已应用到「{saved.Name}」");
        }
        catch (Exception ex)
        {
            ToastService.Instance.ShowError($"应用调校失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>只把界面上的值写进当前方案，不下发硬件</summary>
    private async Task SaveToPlanAsync()
    {
        if (IsBusy)
        {
            ToastService.Instance.Show("正在通信，请稍后再保存");
            return;
        }

        IsBusy = true;

        try
        {
            TuningSaveSet set = BuildSaveSet();

            PlanItem? saved = await PlanHub.Tuning
                .SaveAsync(
                    set.CoreMargins,
                    set.FMaxMhz,
                    name: PlanHub.Tuning.Current?.Name,
                    curveShaper: set.CurveShaper,
                    intelCoreMilliVolts: set.IntelCoreMilliVolts,
                    intelGraphicsMilliVolts: set.IntelGraphicsMilliVolts,
                    intelCacheMilliVolts: set.IntelCacheMilliVolts,
                    intelRatios: set.IntelRatios,
                    ocAllCoreMhz: set.OcAllCoreMhz,
                    ocCpuMilliVolts: set.OcCpuMilliVolts,
                    ocPboScalar: set.OcPboScalar)
                .ConfigureAwait(true);

            if (saved is null)
                return;

            RememberSaveSet(set);
            AcceptCurrentAsBaseline();
        }
        catch (Exception ex)
        {
            ToastService.Instance.ShowError($"保存方案失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>取消：回到上一次生效的值。纯本地操作，不需要 SMU。</summary>
    [RelayCommand(CanExecute = nameof(CanOperate))]
    private void Discard()
    {
        _suppressDirty = true;

        try
        {
            for (int i = 0; i < CoreMargins.Count && i < _baselineMargins.Length; i++)
            {
                CoreMargins[i].Restore(_baselineMargins[i]);
            }

            FMaxMHz = _baselineFMax;
            ApplyCurveShaperValues(_baselineCurveShaper);
            OcAllCoreMhzInput = _baselineOcAllCore;
            OcCpuMillivoltsInput = _baselineOcMillivolts;
            OcPboScalarInput = _baselineOcPboScalar;
            RestoreIntelBaseline();

            IsDirty = false;
        }
        finally
        {
            _suppressDirty = false;
        }

        // 取消可能把值换了回去，方案条的「未保存」要按恢复后的值重算。
        SyncPlanDirty();
    }

    [RelayCommand]
    private void StepFMaxUp() => FMaxMHz = Math.Min(FMaxMaximum, FMaxMHz + FMaxStepMHz);

    [RelayCommand]
    private void StepFMaxDown() => FMaxMHz = Math.Max(FMaxMinimum, FMaxMHz - FMaxStepMHz);

    /// <summary>与 Worker 对数，再把当前方案的值叠上去</summary>
    private async Task RefreshFromWorkerAsync(bool notifyOnFailure, bool reloadPlan = true)
    {
        // 初始化与「切方案」可能同时触发，共用同一次刷新，避免遮罩连闪两下。
        Task? existing = _refreshTask;
        if (existing is not null)
        {
            await existing.ConfigureAwait(true);

            // 复用的那次是静默刷新时，用户主动点的「回读」仍要补一次带提示的，
            // 否则点下去失败也毫无反应。
            if (notifyOnFailure)
                await RefreshFromWorkerCoreAsync(true, reloadPlan).ConfigureAwait(true);

            return;
        }

        Task task = RefreshFromWorkerCoreAsync(notifyOnFailure, reloadPlan);
        _refreshTask = task;

        try
        {
            await task.ConfigureAwait(true);
        }
        finally
        {
            _refreshTask = null;
        }
    }

    private Task? _refreshTask;

    private async Task RefreshFromWorkerCoreAsync(bool notifyOnFailure, bool reloadPlan)
    {
        IsBusy = true;

        try
        {
            IpcOutcome<SmuStatusPayload> status = await WorkerBridge.Instance
                .QuerySmuStatusAsync(StatusTimeoutMs)
                .ConfigureAwait(true);

            if (status.TransportFailed)
            {
                MarkWorkerUnreachable(WorkerStatus.Instance.FailureDetail is { } reason
                    ? $"无法读写硬件。{reason}"
                    : "无法读写硬件。后台服务未响应，点左下角状态灯可重新连接");
                await FallbackToStoredValuesAsync().ConfigureAwait(true);
                NotifyIf(notifyOnFailure, "后台服务未连接，未能读取硬件当前值");
                return;
            }

            WorkerConnected = true;

            if (!status.Success || status.Value is null)
            {
                // 查不到状态：既不能说可写，也不能说不可写，按不可用处理并给出原文。
                MarkSmuUnavailable(string.IsNullOrEmpty(status.Message) ? SmuUnavailableHint : status.Message);
                await FallbackToStoredValuesAsync().ConfigureAwait(true);
                NotifyIf(notifyOnFailure, "无法获取硬件状态");
                return;
            }

            if (ForceSmuOffline)
            {
                MarkSmuUnavailable(null);
                await FallbackToStoredValuesAsync().ConfigureAwait(true);
                return;
            }

            // Intel 平台走 MSR 通道：SMU 必然不可用，不能拿 available 判可用性。
            if (WorkerStatus.Instance.IsIntel)
            {
                await RefreshIntelAsync(notifyOnFailure, reloadPlan).ConfigureAwait(true);
                return;
            }

            if (!status.Value.Available)
            {
                MarkSmuUnavailable(status.Value.Error);
                await FallbackToStoredValuesAsync().ConfigureAwait(true);
                return;
            }

            IpcOutcome<TuningSnapshotPayload> snapshot = await WorkerBridge.Instance
                .QueryTuningSnapshotAsync(SnapshotTimeoutMs)
                .ConfigureAwait(true);

            if (snapshot.TransportFailed)
            {
                MarkWorkerUnreachable("读取硬件当前值时连接中断，请确认后台服务仍在运行后重试");
                await FallbackToStoredValuesAsync().ConfigureAwait(true);
                NotifyIf(notifyOnFailure, "读取硬件当前值时连接中断");
                return;
            }

            if (!snapshot.Success || snapshot.Value is null)
            {
                // 能查状态但读不到值：SMU 通道大概率坏了，原因用 Worker 的原文。
                MarkSmuUnavailable(string.IsNullOrEmpty(snapshot.Message) ? SmuUnavailableHint : snapshot.Message);
                await FallbackToStoredValuesAsync().ConfigureAwait(true);
                NotifyIf(notifyOnFailure, "读取 SMU 快照失败");
                return;
            }

            ApplySnapshot(snapshot.Value);

            // 主动回读要显示硬件真值；初始化 / 切方案才叠上当前方案的编辑值。
            if (reloadPlan)
                LoadProfileValues();
        }
        catch (Exception ex)
        {
            // 只可能是本地的意外（界面已卸载、任务被取消等）。同样折成状态，不向外抛。
            MarkWorkerUnreachable($"读取硬件当前值失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
            _refreshTask = null;

            // 脏标记没变时上面那条回调不会触发，这里补一次：
            // 回读把值换成了硬件真值，方案条要跟着显示「保存至」。
            // 回读拿到硬件真值，与方案值比较后决定方案条显示「保存至」还是「应用」。
            SyncPlanDirty();
        }
    }

    /// <summary>把硬件快照写进界面，并作为基线。</summary>
    private void ApplySnapshot(TuningSnapshotPayload payload)
    {
        ClearBlocking();

        _suppressDirty = true;

        try
        {
            ApplyFMaxRange(payload.FMaxMinMHz, payload.FMaxMaxMHz);

            int[] margins = payload.CoreMargins ?? Array.Empty<int>();
            int coreCount = margins.Length > 0 ? margins.Length : CpuCoreCount;

            RebuildCoreMargins(coreCount, margins);

            if (payload.FMaxMHz > 0)
            {
                FMaxMHz = Math.Clamp((int)payload.FMaxMHz, FMaxMinimum, FMaxMaximum);
            }

            AcceptCurrentAsBaseline();
        }
        finally
        {
            _suppressDirty = false;
        }
    }

    /// <summary>收下 Worker 给的可写区间</summary>
    private void ApplyFMaxRange(uint min, uint max)
    {
        int low = min > 0 ? (int)min : (int)SmuReader.FMaxMin;
        int high = max > 0 ? (int)max : (int)SmuReader.FMaxMax;

        if (high <= low)
        {
            return;
        }

        int current = FMaxMHz;

        if (current > 0)
        {
            low = Math.Min(low, current);
            high = Math.Max(high, current);
        }

        FMaxMinimum = low;
        FMaxMaximum = high;
    }

    /// <summary>把当前方案存的调校值叠到界面上</summary>
    private bool LoadProfileValues()
    {
        PlanItem? item = PlanHub.Tuning.Current;

        _loadedProfileId = item?.Id;

        if (item is null)
        {
            return false;
        }

        bool hasIntel = item.IntelCoreMilliVolts is not null
                        || item.IntelGraphicsMilliVolts is not null
                        || item.IntelCacheMilliVolts is not null
                        || item.IntelRatios is { Length: > 0 };

        bool hasOc = item.OcAllCoreMhz is not null
                     || item.OcCpuMilliVolts is not null
                     || item.OcPboScalar is not null;

        bool hasCs = item.CurveShaper is { Length: DomainPlans.CurveShaperConfig.ValueCount };

        if (item.CoreMargins.Length == 0 && item.FMaxMHz == 0 && !hasIntel && !hasOc && !hasCs)
        {
            return false;
        }

        _suppressDirty = true;

        try
        {
            if (hasIntel)
            {
                EnsureIntelFields();
                ApplyIntelProfileValues(item);
            }

            if (item.CoreMargins.Length > 0)
            {
                RebuildCoreMargins(item.CoreMargins.Length, item.CoreMargins);
            }

            if (item.FMaxMHz > 0)
            {
                FMaxMHz = Math.Clamp((int)item.FMaxMHz, FMaxMinimum, FMaxMaximum);
            }

            // 方案里存的是哪一种调校方式，界面就切回哪一档：互斥选项不能凭默认值猜。
            if (hasCs)
            {
                CurveMode = TuningCurveMode.Shaper;
                ApplyCurveShaperValues(item.CurveShaper);
            }
            else if (item.CoreMargins.Length > 0)
            {
                CurveMode = TuningCurveMode.Optimizer;
            }

            if (hasOc)
            {
                FreqMode = TuningFreqMode.Oc;
                OcAllCoreMhzInput = item.OcAllCoreMhz?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
                OcCpuMillivoltsInput = item.OcCpuMilliVolts?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
                OcPboScalarInput = item.OcPboScalar?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            }
            else if (item.FMaxMHz > 0)
            {
                FreqMode = TuningFreqMode.FMax;
            }

            AcceptCurrentAsBaseline();
            return true;
        }
        finally
        {
            _suppressDirty = false;
        }
    }

    /// <summary>把方案里的 Intel 三平面与八档倍频铺到控件上。</summary>
    private void ApplyIntelProfileValues(PlanItem item)
    {
        if (IntelVoltages.Count < 3 || IntelRatios.Count == 0)
        {
            return;
        }

        ApplyIntelField(IntelVoltages[0], item.IntelCoreMilliVolts);
        ApplyIntelField(IntelVoltages[1], item.IntelGraphicsMilliVolts);
        ApplyIntelField(IntelVoltages[2], item.IntelCacheMilliVolts);

        for (int i = 0; i < IntelRatios.Count; i++)
        {
            IntelRatioItem ratio = IntelRatios[i];
            if (item.IntelRatios is { Length: > 0 } ratios && i < ratios.Length && ratios[i] > 0)
            {
                ratio.IsUnavailable = false;
                ratio.SetSilently(ratios[i]);
            }
        }
    }

    private static void ApplyIntelField(TuningNumericField field, int? value)
    {
        if (value is { } milliVolts)
        {
            field.IsUnavailable = false;
            field.SetSilently(milliVolts);
        }
    }

    /// <summary>读不到硬件时的兜底：先试当前方案的值，再退回盘上上一次保存的值</summary>
    private async Task FallbackToStoredValuesAsync()
    {
        if (LoadProfileValues())
        {
            return;
        }

        (int[] margins, uint fMax) = await Task.Run(TuningLocalStore.Load).ConfigureAwait(true);

        if (margins.Length == 0 && fMax == 0)
        {
            return;
        }

        _suppressDirty = true;

        try
        {
            if (margins.Length > 0)
            {
                RebuildCoreMargins(margins.Length, margins);
            }

            if (fMax > 0)
            {
                FMaxMHz = Math.Clamp((int)fMax, FMaxMinimum, FMaxMaximum);
            }

            AcceptCurrentAsBaseline();
        }
        finally
        {
            _suppressDirty = false;
        }
    }

    /// <summary>顶栏换了方案：本页跟着换一组值，未保存的改动作废。</summary>
    private void OnCurrentProfileChanged(object? sender, EventArgs e)
    {
        if (SuppressWorkerInit)
            return;

        // 有/无方案直接决定顶栏按钮的文案与可点状态。
        OnPropertyChanged(nameof(CanSave));
        ApplyCommand.NotifyCanExecuteChanged();

        // 正忙着（回读 / 下发）时先记下，等忙完补做。直接丢弃会让
        // 页面一直显示旧方案的值，而顶栏已经切到新方案。
        if (IsBusy)
        {
            _recheckProfileOnIdle = true;
            return;
        }

        Fire(async () =>
        {
            if (PlanHub.Tuning.Current?.Id == _loadedProfileId)
                return;

            // 方案值是列表里带过来的，只有它没有值时才去问硬件。
            if (LoadProfileValues())
                return;

            await RefreshFromWorkerAsync(notifyOnFailure: false).ConfigureAwait(true);
        });
    }

    private bool _recheckProfileOnIdle;

    private static void Fire(Func<Task> action) => AsyncRunner.Fire(action);

    private void RebuildCoreMargins(int coreCount, IReadOnlyList<int> values)
    {
        CoreMargins.Clear();
        CoreGroups.Clear();

        for (int i = 0; i < coreCount; i++)
        {
            int margin = i < values.Count ? NormalizeMargin(values[i]) : 0;
            CoreMargins.Add(CreateItem(i, margin));
        }

        RebuildCoreGroups(coreCount);

        SyncAllCoreText();

        CpuCoreCount = coreCount;
    }

    /// <summary>按 CCD 8 核切成组视图，元素与 <see cref="CoreMargins"/> 是同一批实例</summary>
    private void RebuildCoreGroups(int coreCount)
    {
        CoreGroups.Clear();

        for (int start = 0, ccd = 0; start < coreCount; start += CoresPerCcd, ccd++)
        {
            CoreMarginItem[] slice = CoreMargins.Skip(start)
                                                .Take(Math.Min(CoresPerCcd, coreCount - start))
                                                .ToArray();

            CoreGroups.Add(new CoreGroupItem(ccd, slice, CoreMarginStep));
        }
    }

    private CoreMarginItem CreateItem(int index, int margin)
    {
        CoreMarginItem item = new(
            index,
            NormalizeMargin(margin),
            CoreMarginMinimum,
            CoreMarginMaximum,
            CoreMarginStep);

        if (margin == int.MinValue)
        {
            item.MarkUnavailable();
        }

        // 任何一核的偏移变化都把页面标成「未保存」。
        // 订阅放在这里而不是 View 里 —— 页面不需要知道「脏」是怎么算出来的。
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CoreMarginItem.Margin))
            {
                MarkDirty();
                OnPropertyChanged(nameof(AllCoreMargin));
                SyncAllCoreText();
            }
        };

        return item;
    }

    /// <summary>硬件回读里 int.MinValue 表示「该核读失败 / 禁用」，不是「偏移 0」</summary>
    private static int NormalizeMargin(int value)
        => value == int.MinValue ? 0 : Math.Clamp(value, SmuReader.CoMin, SmuReader.CoMax);

    private int[] Snapshot() => CoreMargins.Select(c => c.PayloadValue()).ToArray();

    /// <summary>一份方案要保存的调校值。平台与互斥档决定的项才带值，其余保持 null / 空。</summary>
    private sealed record TuningSaveSet(
        int[] CoreMargins,
        uint FMaxMhz,
        int[]? CurveShaper,
        int? IntelCoreMilliVolts,
        int? IntelGraphicsMilliVolts,
        int? IntelCacheMilliVolts,
        int[]? IntelRatios,
        int? OcAllCoreMhz,
        int? OcCpuMilliVolts,
        int? OcPboScalar);

    private TuningSaveSet BuildSaveSet()
    {
        if (IsIntel)
        {
            EnsureIntelFields();

            int[] ratios = IntelRatios.All(static item => item.IsAvailable)
                ? IntelRatios.Select(static item => item.Ratio).ToArray()
                : [];

            return new TuningSaveSet(
                [],
                0,
                null,
                IntelVoltages[0].IsAvailable ? IntelVoltages[0].Value : null,
                IntelVoltages[1].IsAvailable ? IntelVoltages[1].Value : null,
                IntelVoltages[2].IsAvailable ? IntelVoltages[2].Value : null,
                ratios.Length > 0 ? ratios : null,
                null,
                null,
                null);
        }

        // CO 与 CS 互斥、FMax 与 OC 互斥：只保存当前选中那一路，避免一份方案里两个互相回退的写入入口。
        int[] margins = CurveMode == TuningCurveMode.Optimizer ? Snapshot() : [];
        int[]? curveShaper = CurveMode == TuningCurveMode.Shaper ? CurveShaperPayload() : null;
        uint fMax = FreqMode == TuningFreqMode.FMax ? (uint)Math.Max(0, FMaxMHz) : 0;
        DomainPlans.RuntimeOcConfig? oc = FreqMode == TuningFreqMode.Oc ? BuildRuntimeOc() : null;

        return new TuningSaveSet(
            margins,
            fMax,
            curveShaper,
            null,
            null,
            null,
            null,
            oc?.AllCoreMhz,
            oc?.CpuMilliVolts,
            oc?.PboScalar);
    }

    /// <summary>把这些值写回内存里的当前方案行，免得切走再切回来看到旧值。</summary>
    private void RememberSaveSet(TuningSaveSet set) =>
        PlanHub.Tuning.RememberTuning(
            set.CoreMargins,
            set.FMaxMhz,
            set.CurveShaper,
            set.IntelCoreMilliVolts,
            set.IntelGraphicsMilliVolts,
            set.IntelCacheMilliVolts,
            set.IntelRatios,
            set.OcAllCoreMhz,
            set.OcCpuMilliVolts,
            set.OcPboScalar);

    private void AcceptCurrentAsBaseline()
    {
        _baselineMargins = Snapshot();
        _baselineFMax = FMaxMHz;
        _baselineCurveShaper = CurveShaperPayload();
        _baselineOcAllCore = OcAllCoreMhzInput;
        _baselineOcMillivolts = OcCpuMillivoltsInput;
        _baselineOcPboScalar = OcPboScalarInput;
        _baselineIntel = CaptureIntelState();

        IsDirty = false;

        // IsDirty 本来已是 false 时上面不会触发回调，方案条的「未保存」会残留不走。
        SyncPlanDirty();
    }

    private void MarkDirty()
    {
        if (FreezeDirty || _suppressDirty || !_ready)
        {
            return;
        }

        IsDirty = IsIntel
            ? IntelDiffersFromBaseline()
            : CurveDiffersFromBaseline() || FreqDiffersFromBaseline();

        // IsDirty 一直为 true 时不会触发 OnIsDirtyChanged，方案条就停在旧判定上。
        SyncPlanDirty();
    }

    /// <summary>AMD 电压曲线：只看当前选中的那一路，另一路不参与（CO 与 CS 互斥）。</summary>
    private bool CurveDiffersFromBaseline() => CurveMode == TuningCurveMode.Shaper
        ? !CurveShaperPayload().SequenceEqual(_baselineCurveShaper)
        : !Snapshot().SequenceEqual(_baselineMargins);

    /// <summary>AMD 频率：FMax 与运行时 OC 二选一，同样只看选中那一路。</summary>
    private bool FreqDiffersFromBaseline() => FreqMode == TuningFreqMode.Oc
        ? !string.Equals(OcAllCoreMhzInput, _baselineOcAllCore, StringComparison.Ordinal)
          || !string.Equals(OcCpuMillivoltsInput, _baselineOcMillivolts, StringComparison.Ordinal)
          || !string.Equals(OcPboScalarInput, _baselineOcPboScalar, StringComparison.Ordinal)
        : FMaxMHz != _baselineFMax;

    /// <summary>Intel：三平面电压 + 八档倍频，读不到的项用 int.MinValue 占位。</summary>
    private int[] CaptureIntelState()
    {
        if (!_intelFieldsReady)
        {
            return Array.Empty<int>();
        }

        var state = new int[3 + IntelRatios.Count];

        for (int i = 0; i < 3; i++)
        {
            state[i] = IntelVoltages[i].IsUnavailable ? int.MinValue : IntelVoltages[i].Value;
        }

        for (int i = 0; i < IntelRatios.Count; i++)
        {
            state[3 + i] = IntelRatios[i].IsUnavailable ? int.MinValue : IntelRatios[i].Ratio;
        }

        return state;
    }

    private bool IntelDiffersFromBaseline() =>
        !CaptureIntelState().SequenceEqual(_baselineIntel);

    /// <summary>Intel「取消」：把三平面与倍频退回上一次生效的值。</summary>
    private void RestoreIntelBaseline()
    {
        if (_baselineIntel.Length == 0)
        {
            return;
        }

        EnsureIntelFields();

        for (int i = 0; i < IntelVoltages.Count && i < 3; i++)
        {
            int value = _baselineIntel[i];
            if (value == int.MinValue)
            {
                IntelVoltages[i].IsUnavailable = true;
            }
            else
            {
                IntelVoltages[i].IsUnavailable = false;
                IntelVoltages[i].SetSilently(value);
            }
        }

        for (int i = 0; i < IntelRatios.Count && 3 + i < _baselineIntel.Length; i++)
        {
            int value = _baselineIntel[3 + i];
            if (value == int.MinValue)
            {
                IntelRatios[i].IsUnavailable = true;
            }
            else
            {
                IntelRatios[i].IsUnavailable = false;
                IntelRatios[i].SetSilently(value);
            }
        }
    }

    private void ClearBlocking()
    {
        WorkerConnected = true;
        SmuAvailable = true;
        BlockingTitle = "SMU 接口不可用";
        BlockingDetail = SmuUnavailableHint;
    }

    private void MarkSmuUnavailable(string? reason)
    {
        WorkerConnected = true;
        SmuAvailable = false;
        BlockingTitle = WorkerStatus.Instance.IsIntel ? "调校通道不可用" : "SMU 接口不可用";
        BlockingDetail = string.IsNullOrWhiteSpace(reason) ? SmuUnavailableHint : reason!;
    }

    private void MarkWorkerUnreachable(string detail)
    {
        WorkerConnected = false;
        SmuAvailable = false;
        BlockingTitle = "后台服务未连接";
        BlockingDetail = detail;
    }

    private static void NotifyIf(bool condition, string message)
    {
        if (condition)
        {
            ToastService.Instance.Show(message);
        }
    }

    /// <summary>把 FMax 输入框的文本纠回当前值（解析失败 / 被夹取时）。</summary>
    private void SyncFMaxText()
    {
        string text = FMaxMHz.ToString(CultureInfo.InvariantCulture);

        if (string.Equals(_fMaxText, text, StringComparison.Ordinal))
        {
            return;
        }

        _fMaxText = text;
        OnPropertyChanged(nameof(FMaxText));
    }

    partial void OnFMaxMHzChanged(int value)
    {
        SyncFMaxText();
        MarkDirty();
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanOperate));
        OnPropertyChanged(nameof(CanSave));
        ReadbackCommand.NotifyCanExecuteChanged();
        DiscardCommand.NotifyCanExecuteChanged();
        ApplyCommand.NotifyCanExecuteChanged();

        if (!value && _recheckProfileOnIdle)
        {
            _recheckProfileOnIdle = false;
            OnCurrentProfileChanged(this, EventArgs.Empty);
        }

        // 方案条按钮的可点状态跟着通信状态走，否则会停在旧的禁用态。
        PlanHub.Tuning.RefreshApplyState();
    }

    partial void OnIsDirtyChanged(bool value)
    {
        ApplyCommand.NotifyCanExecuteChanged();

        // 方案面板靠它给当前行贴「未保存」并拦住切换。
        SyncPlanDirty();
    }

    /// <summary>
    /// 页面上这套值跟当前方案里存的对不对得上。
    /// 回读之后页面是硬件真值、方案还是旧的，这种「对不上」也要算未保存 ——
    /// 光看脏标记会漏掉，因为回读会把脏标记归零。
    /// </summary>
    private void SyncPlanDirty()
    {
        PlanItem? item = PlanHub.Tuning.Current;

        bool differs = false;

        if (item is not null)
        {
            differs = IsIntel ? IntelProfileDiffers(item) : CurveProfileDiffers(item);
        }

        // 方案条只看「与方案是否一致」：改回方案值就不该再挂未保存。
        // 没有方案时无处可存，退回脏标记。
        PlanHub.Tuning.SetUnsaved(item is null ? IsDirty : differs);
    }

    /// <summary>Intel：界面上的三平面与倍频跟方案里存的是否一致。</summary>
    private bool IntelProfileDiffers(PlanItem item)
    {
        if (!_intelFieldsReady)
        {
            return IsDirty;
        }

        int? core = IntelVoltages[0].IsAvailable ? IntelVoltages[0].Value : null;
        int? gpu = IntelVoltages[1].IsAvailable ? IntelVoltages[1].Value : null;
        int? cache = IntelVoltages[2].IsAvailable ? IntelVoltages[2].Value : null;

        if (core != item.IntelCoreMilliVolts || gpu != item.IntelGraphicsMilliVolts || cache != item.IntelCacheMilliVolts)
        {
            return true;
        }

        int[] nowRatios = IntelRatios.Where(static r => r.IsAvailable).Select(static r => r.Ratio).ToArray();
        int[] planRatios = item.IntelRatios ?? [];
        return !nowRatios.SequenceEqual(planRatios);
    }

    /// <summary>AMD：按当前选中的互斥档比较（CO 或 CS、FMax 或 OC）。</summary>
    private bool CurveProfileDiffers(PlanItem item)
    {
        if (CurveMode == TuningCurveMode.Shaper)
        {
            return item.CurveShaper is not { Length: DomainPlans.CurveShaperConfig.ValueCount } planCs
                   || !CurveShaperPayload().SequenceEqual(planCs);
        }

        if (FreqMode == TuningFreqMode.Oc)
        {
            return item.OcAllCoreMhz != ParseOptional(OcAllCoreMhzInput)
                   || item.OcCpuMilliVolts != ParseOptional(OcCpuMillivoltsInput)
                   || item.OcPboScalar != ParseOptional(OcPboScalarInput);
        }

        // 比显示值：PayloadValue 对不可用核返回 int.MinValue，会让「看起来一致」判成不一致。
        int[] now = CoreMargins.Select(c => c.Margin).ToArray();

        bool fMaxDiffers = item.FMaxMHz > 0 && item.FMaxMHz != (uint)Math.Max(0, FMaxMHz);

        // 方案里 int.MinValue 表示「当时这核读不到」，不是值，跳过比较。
        bool coresDiffer = item.CoreMargins.Length > 0
                           && (now.Length != item.CoreMargins.Length
                               || now.Select((v, i) => (v, plan: item.CoreMargins[i]))
                                     .Any(t => t.plan != int.MinValue && t.plan != t.v));

        return fMaxDiffers || coresDiffer;
    }

    partial void OnSmuAvailableChanged(bool value) => ApplyCommand.NotifyCanExecuteChanged();

    /// <summary>没有存档时的占位值</summary>
    private static int[] BuildSeed(int coreCount)
    {
        int[] template = { -18, -22, -17, -25, -26, -24, -29, -33, -13, -20, -13, -20, -11, -17, -14, -17 };

        int[] seed = new int[Math.Max(0, coreCount)];

        for (int i = 0; i < seed.Length; i++)
        {
            seed[i] = template[i % template.Length];
        }

        return seed;
    }
}

/// <summary>一个 CCD 的核组：组内按钮作用于本组全部核</summary>
public partial class CoreGroupItem : ObservableObject
{
    public string Title { get; }

    public IReadOnlyList<CoreMarginItem> Items { get; }

    public int Step { get; }

    public CoreGroupItem(int index, IReadOnlyList<CoreMarginItem> items, int step)
    {
        Title = $"CCD {index}";
        Items = items;
        Step = step;
        _uniformText = UniformMargin.ToString(CultureInfo.InvariantCulture);

        foreach (CoreMarginItem item in items)
        {
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(CoreMarginItem.Margin))
                    SyncUniform();
            };
        }
    }

    /// <summary>组内统一偏移：显示取第一个可读核，写入时全组同值。</summary>
    public int UniformMargin
    {
        get => Items.FirstOrDefault(item => !item.IsUnavailable)?.Margin ?? 0;
        set
        {
            foreach (CoreMarginItem item in Items)
                item.Margin = value;
        }
    }

    /// <summary>分 CCD 档输入框的文本，保留「-」「空」这类输入中间态。</summary>
    [ObservableProperty]
    private string _uniformText = "0";

    partial void OnUniformTextChanged(string value)
    {
        if (_syncingUniform)
            return;

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            return;

        UniformMargin = parsed;
    }

    private bool _syncingUniform;

    private void SyncUniform()
    {
        if (_syncingUniform)
            return;

        _syncingUniform = true;
        OnPropertyChanged(nameof(UniformMargin));
        UniformText = UniformMargin.ToString(CultureInfo.InvariantCulture);
        _syncingUniform = false;
    }

    [RelayCommand]
    private void Increase()
    {
        foreach (CoreMarginItem item in Items)
        {
            item.Margin += Step;
        }
    }

    [RelayCommand]
    private void Decrease()
    {
        foreach (CoreMarginItem item in Items)
        {
            item.Margin -= Step;
        }
    }

    [RelayCommand]
    private void Zero()
    {
        foreach (CoreMarginItem item in Items)
        {
            item.Margin = 0;
        }
    }
}

/// <summary>单个核心的 CO 偏移项</summary>
public partial class CoreMarginItem : ObservableObject
{
    /// <summary>该核读不到值时的占位字符（与数字等宽）。</summary>
    private const string UnavailableText = "—";

    private readonly int _minimum;
    private readonly int _maximum;
    private readonly int _step;

    private int _margin;
    private string _editText;
    private bool _isUnavailable;

    public int Index { get; }

    public string DisplayName => $"核心 {Index}";

    /// <summary>网格里的紧凑核号，如 <c>C0</c>。</summary>
    public string ShortName => $"C{Index}";

    /// <summary>该核的值读不到（读取失败 / 被禁用）</summary>
    public bool IsUnavailable
    {
        get => _isUnavailable;
        private set
        {
            if (!SetProperty(ref _isUnavailable, value))
            {
                return;
            }

            OnPropertyChanged(nameof(EditText));
            OnPropertyChanged(nameof(IsReadOnly));
            OnPropertyChanged(nameof(IsEditable));
        }
    }

    public bool IsReadOnly => IsUnavailable;

    /// <summary>步进按钮是否可点</summary>
    public bool IsEditable => !IsUnavailable;

    /// <summary>该核的偏移值</summary>
    public int Margin
    {
        get => _margin;
        set
        {
            if (IsUnavailable)
            {
                return;
            }

            int clamped = Math.Clamp(value, _minimum, _maximum);

            if (!SetProperty(ref _margin, clamped))
            {
                return;
            }

            SyncEditText();
        }
    }

    /// <summary>输入框的文本</summary>
    public string EditText
    {
        get => IsUnavailable ? UnavailableText : _editText;
        set
        {
            if (IsUnavailable)
            {
                return;
            }

            if (!SetProperty(ref _editText, value))
            {
                return;
            }

            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                // 中间态（空串 / 单个负号 / 乱敲）：不提交，等下一次输入。
                return;
            }

            Margin = parsed;
        }
    }

    public CoreMarginItem(int index, int margin, int minimum, int maximum, int step)
    {
        Index = index;
        _minimum = minimum;
        _maximum = maximum;
        _step = step;
        _margin = Math.Clamp(margin, minimum, maximum);
        _editText = _margin.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>标记该核读不到值。只有下一次回读到真实值才能恢复。</summary>
    public void MarkUnavailable() => IsUnavailable = true;

    /// <summary>按快照里的原始值恢复（<c>int.MinValue</c> 即不可用）。</summary>
    public void Restore(int value)
    {
        if (value == int.MinValue)
        {
            MarkUnavailable();
            return;
        }

        IsUnavailable = false;
        _margin = Math.Clamp(value, _minimum, _maximum);

        OnPropertyChanged(nameof(Margin));
        SyncEditText();
    }

    /// <summary>下发时用的值：不可用的核回 <c>int.MinValue</c>，Worker 会跳过它。</summary>
    public int PayloadValue() => IsUnavailable ? int.MinValue : _margin;

    [RelayCommand]
    private void Increment() => Margin += _step;

    [RelayCommand]
    private void Decrement() => Margin -= _step;

    /// <summary>值被外部改动（步进 / 取消 / 快照）时把框里的字跟上。</summary>
    private void SyncEditText()
    {
        string text = _margin.ToString(CultureInfo.InvariantCulture);

        if (string.Equals(_editText, text, StringComparison.Ordinal))
        {
            return;
        }

        _editText = text;
        OnPropertyChanged(nameof(EditText));
    }
}
