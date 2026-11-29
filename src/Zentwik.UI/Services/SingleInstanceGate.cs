using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Windows;
using Zentwik.Core.Ipc;

namespace Zentwik.UI.Services;

/// <summary>
/// 单实例闸门：第二个进程把「显示窗口」转给第一个进程后立刻退出。
/// 按会话隔离互斥体与激活管道（管道属全局命名空间，必须拼 SessionId）。
/// </summary>
public static class SingleInstanceGate
{
    private const string MutexName = @"Local\Zentwik.UI.SingleInstance";

    private static string PipeName => $"{WorkerPipeContract.UiActivatePipeName}-{Process.GetCurrentProcess().SessionId}";

    private static Mutex? _mutex;

    /// <summary>抢主实例。已被占用时通知现有实例并返回 false。</summary>
    public static bool TryTakeOwnership()
    {
        Mutex mutex = new(initiallyOwned: false, MutexName, out _);
        bool acquired;
        try
        {
            acquired = mutex.WaitOne(0, exitContext: false);
        }
        catch (AbandonedMutexException)
        {
            // 前一个实例异常崩溃遗留的互斥体，当前进程合法接管。
            acquired = true;
        }

        if (acquired)
        {
            _mutex = mutex;
            return true;
        }

        mutex.Dispose();
        NotifyExisting();
        return false;
    }

    /// <summary>在主实例里监听激活请求；回调已封送到 UI 线程。</summary>
    public static void Listen(Action onShow, Action onExit)
    {
        Thread thread = new(() => ListenLoop(onShow, onExit))
        {
            IsBackground = true,
            Name = "Zentwik.UiActivate",
        };

        thread.Start();
    }

    private static void ListenLoop(Action onShow, Action onExit)
    {
        while (true)
        {
            try
            {
                using NamedPipeServerStream server = new(
                    PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.None);

                server.WaitForConnection();

                using StreamReader reader = new(server, Encoding.UTF8);
                string? command = reader.ReadLine();

                if (string.Equals(command, WorkerPipeContract.UiActivateExit, StringComparison.Ordinal))
                {
                    Application.Current?.Dispatcher.BeginInvoke(onExit);
                }
                else if (string.Equals(command, WorkerPipeContract.UiActivateShow, StringComparison.Ordinal))
                {
                    Application.Current?.Dispatcher.BeginInvoke(onShow);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                Thread.Sleep(200);
            }
        }
    }

    private static void NotifyExisting()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                using NamedPipeClientStream client = new(".", PipeName, PipeDirection.Out);
                client.Connect(400);

                using StreamWriter writer = new(client, new UTF8Encoding(false));
                writer.WriteLine(WorkerPipeContract.UiActivateShow);
                writer.Flush();
                return;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
            {
                Thread.Sleep(200);
            }
        }
    }
}
