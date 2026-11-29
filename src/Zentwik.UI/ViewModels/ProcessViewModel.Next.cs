using System.Linq;
using System.Threading.Tasks;
using Zentwik.Contracts.Dto;
using Zentwik.UI.Services;

namespace Zentwik.UI.ViewModels;

public partial class ProcessViewModel
{
    private RelayCommand? _applySelectedOnceCommand;
    private RelayCommand? _releaseSelectedTakeoverCommand;

    public RelayCommand ApplySelectedOnceCommand => _applySelectedOnceCommand ??= new RelayCommand(p => Fire(() => ApplySelectedOnceAsync(p as RunningProcessItem)));
    public RelayCommand ReleaseSelectedTakeoverCommand => _releaseSelectedTakeoverCommand ??= new RelayCommand(p => Fire(() => ReleaseSelectedTakeoverAsync(p as RunningProcessItem)));

    private async Task ApplySelectedOnceAsync(RunningProcessItem? target)
    {
        var selected = target ?? RunningProcesses.FirstOrDefault(static p => p.IsSelected);
        if (selected is null)
        {
            ToastService.Instance.ShowError("请先勾选一个进程。");
            return;
        }

        var conn = await WorkerBridge.Instance.GetConnectionAsync().ConfigureAwait(true);
        if (conn is null)
        {
            return;
        }

        var list = await conn.ListProcessesAsync(selected.Pid).ConfigureAwait(true);
        var entry = list.FirstOrDefault(p => p.Pid == selected.Pid);
        if (entry?.StartTicks is not { } ticks)
        {
            ToastService.Instance.ShowError($"进程 {selected.Pid} 已退出或无法读取创建时间。");
            return;
        }

        var maskOption = AffinityTarget.MaskLookup?.Invoke(selected.MaskKey);
        var maskHex = maskOption is null || maskOption.MaskBits.IsZero
            ? null
            : $"0x{maskOption.MaskBits.Low:X}";
        var res = await conn.ApplyProcessAsync(new ProcessApplyRequest(
            selected.Pid,
            ticks,
            maskHex,
            PriorityConstantOf(selected.Priority),
            null,
            Clear: false)).ConfigureAwait(true);

        if (res.Success)
        {
            ToastService.Instance.ShowSuccess(WorkerBridge.Instance.Catalog.Get("notice.process.applied", selected.Pid));
        }
        else
        {
            ToastService.Instance.ShowError(res.Error ?? WorkerBridge.Instance.Catalog["error.process.apply_failed"]);
        }
    }

    private async Task ReleaseSelectedTakeoverAsync(RunningProcessItem? target)
    {
        var selected = target ?? RunningProcesses.FirstOrDefault(static p => p.IsSelected);
        if (selected is null)
        {
            ToastService.Instance.ShowError("请先勾选一个进程。");
            return;
        }

        var conn = await WorkerBridge.Instance.GetConnectionAsync().ConfigureAwait(true);
        if (conn is null)
        {
            return;
        }

        var list = await conn.ListProcessesAsync(selected.Pid).ConfigureAwait(true);
        var entry = list.FirstOrDefault(p => p.Pid == selected.Pid);
        if (entry?.StartTicks is not { } ticks)
        {
            ToastService.Instance.ShowError($"进程 {selected.Pid} 已退出或无法读取创建时间。");
            return;
        }

        var res = await conn.ApplyProcessAsync(new ProcessApplyRequest(
            selected.Pid,
            ticks,
            null,
            null,
            null,
            Clear: true)).ConfigureAwait(true);

        if (res.Success)
        {
            ToastService.Instance.ShowSuccess(WorkerBridge.Instance.Catalog.Get("notice.process.cleared", selected.Pid));
        }
        else
        {
            ToastService.Instance.ShowError(res.Error ?? WorkerBridge.Instance.Catalog["error.process.apply_failed"]);
        }
    }
}
