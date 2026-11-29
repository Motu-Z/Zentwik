using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Zentwik.Domain.Ownership;
using Zentwik.UI.Services;

namespace Zentwik.UI.ViewModels;

public sealed record LedgerItemView(string Target, string Owner, string Status, string Values, string Failure);

public partial class AdvancedViewModel
{
    private string _doctorSummary = "—";
    private RelayCommand? _refreshLedgerAndDoctorCommand;
    private RelayCommand? _releaseLedgerTargetCommand;

    public ObservableCollection<LedgerItemView> LedgerEntries { get; } = new();

    public string DoctorSummary
    {
        get => _doctorSummary;
        private set => SetProperty(ref _doctorSummary, value);
    }

    public RelayCommand RefreshLedgerAndDoctorCommand => _refreshLedgerAndDoctorCommand ??= new RelayCommand(_ => _ = RefreshLedgerAndDoctorAsync());
    public RelayCommand ReleaseLedgerTargetCommand => _releaseLedgerTargetCommand ??= new RelayCommand(p => { if (p is string t) _ = ReleaseLedgerTargetAsync(t); });

    private async Task RefreshLedgerAndDoctorAsync()
    {
        var conn = await WorkerBridge.Instance.GetConnectionAsync().ConfigureAwait(true);
        if (conn is null)
        {
            return;
        }

        var doctor = await conn.GetDoctorAsync().ConfigureAwait(true);
        DoctorSummary = $"Agent v{doctor.Version} | 服务={doctor.RunningAsService} | 提权={doctor.Elevated} | 方案={doctor.PlanCount} | 场景={doctor.SceneCount} | 账本={doctor.LedgerEntryCount}";

        var entries = await conn.ListLedgerAsync().ConfigureAwait(true);
        LedgerEntries.Clear();
        foreach (var e in entries)
        {
            LedgerEntries.Add(new LedgerItemView(
                e.Target,
                e.Owner.ToString(),
                e.Status.ToString(),
                $"{e.PreviousValue ?? "-"} -> {e.ActualValue ?? e.DesiredValue ?? "-"}",
                e.Failure ?? string.Empty));
        }
    }

    private async Task ReleaseLedgerTargetAsync(string target)
    {
        var conn = await WorkerBridge.Instance.GetConnectionAsync().ConfigureAwait(true);
        if (conn is null)
        {
            return;
        }

        if (await conn.ReleaseLedgerAsync(target).ConfigureAwait(true))
        {
            ToastService.Instance.ShowSuccess($"已释放所有权：{target}");
            await RefreshLedgerAndDoctorAsync().ConfigureAwait(true);
        }
    }
}
