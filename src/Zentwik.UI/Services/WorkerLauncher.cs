using System;
using System.Threading;
using System.Threading.Tasks;
using Zentwik.Contracts.Protocol;
using Zentwik.UI.ViewModels;

namespace Zentwik.UI.Services;

/// <summary>后台服务（Zentwik.Agent）的连通探测。新版由 LocalSystem 服务常驻，UI 不再拉起高权限进程。</summary>
public static class WorkerLauncher
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static int _shutdownRequested;

    public static bool StartedByUs => false;

    public static async Task<bool> EnsureRunningAsync(
        Action<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (WorkerBridge.ForcedOffline)
        {
            return false;
        }

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            progress?.Invoke("正在连接 Zentwik 后台服务...");
            return await PingAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task<bool> PingAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (WorkerBridge.ForcedOffline)
        {
            return false;
        }

        try
        {
            // 复用 WorkerBridge 的常驻连接：另开一条并行连接会让服务端 accept 竞争（实测一成一败）。
            var connection = await WorkerBridge.Instance
                .GetConnectionAsync(timeout, cancellationToken)
                .ConfigureAwait(false);
            if (connection is null)
            {
                WorkerStatus.Instance.IsConnected = false;
                return false;
            }

            var status = await connection.GetStatusAsync(cancellationToken).ConfigureAwait(false);

            WorkerStatus.Instance.IsConnected = true;
            WorkerStatus.Instance.IsElevated = status.Elevated;
            WorkerStatus.Instance.FailureDetail = null;
            return true;
        }
        catch
        {
            WorkerStatus.Instance.IsConnected = false;
            return false;
        }
    }

    /// <summary>同步请求关闭（新版服务常驻，仅标记退出意图）。</summary>
    public static bool RequestShutdown(TimeSpan timeout, bool evenIfNotOwned = false)
    {
        Interlocked.Exchange(ref _shutdownRequested, 1);
        return false;
    }

    /// <summary>UI 退出时不关闭 LocalSystem 常驻服务。</summary>
    public static Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _shutdownRequested, 1);
        return Task.CompletedTask;
    }
}
