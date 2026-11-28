using System.IO.Pipes;
using System.Text;

namespace Zentwik.Desktop.Services;

/// <summary>
/// 单实例闸门：同一登录会话只允许一个桌面进程。
/// </summary>
/// <remarks>
/// 两个通道的命名规则不同，不能混：
/// <list type="bullet">
/// <item><c>Local\</c> 互斥体天然按 Windows 会话隔离（<c>\Sessions\N\BaseNamedObjects\</c>），
/// 既不会与 Session 0 的服务冲突，也不妨碍多用户各自开一个。</item>
/// <item>命名管道是<b>全局</b>命名空间，必须自己带 SessionId，否则会唤醒别的会话里的实例。</item>
/// </list>
/// 闸门只放在 <c>Program.Main</c> 里：冒烟测试直接构造窗体与视图模型、不走 Main，
/// 放进构造函数会让并行测试互相阻塞。
/// </remarks>
internal sealed class SingleInstanceGate : IDisposable
{
    private const string MutexName = @"Local\Zentwik.Desktop.SingleInstance";
    private const string PipeNamePrefix = "Zentwik.Desktop.Activate";
    private const string ShowCommand = "show";
    private const string ExitCommand = "exit";

    private readonly Mutex _mutex = new(initiallyOwned: false, MutexName);
    private readonly CancellationTokenSource _cts = new();
    private Thread? _listener;
    private bool _disposed;

    /// <summary>会话内的互斥体名。带上 <c>Local\</c> 前缀即按会话隔离，不需要再拼 SessionId。</summary>
    internal static string BuildMutexName() => MutexName;

    /// <summary>激活管道名。管道是全局命名空间，必须带 SessionId。</summary>
    internal static string BuildPipeName(int sessionId) => $"{PipeNamePrefix}.{sessionId}";

    /// <summary>
    /// 尝试取得所有权。返回 false 表示已有实例在跑，调用方应通知它显示窗口后退出。
    /// </summary>
    public bool TryAcquire()
    {
        try
        {
            return _mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            // 上一个实例崩溃时没释放互斥体：所有权已经转给我们，视为成功。
            // 不接这一条，用户崩溃一次之后就再也打不开界面。
            return true;
        }
    }

    /// <summary>通知已在运行的实例把窗口拉回前台。连不上说明对方正在退出，忽略即可。</summary>
    public void NotifyExistingInstance(int sessionId)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", BuildPipeName(sessionId), PipeDirection.Out);
            pipe.Connect(500);
            using var writer = new StreamWriter(pipe, Encoding.UTF8) { AutoFlush = true };
            writer.WriteLine(ShowCommand);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            // 通知失败不影响「本次不启动第二份」这个结果。
        }
    }

    /// <summary>后台监听激活请求。回调会由调用方调度到 UI 线程。</summary>
    public void StartListening(Action onShow, Action onExit, int sessionId)
    {
        var name = BuildPipeName(sessionId);
        var token = _cts.Token;

        _listener = new Thread(() =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(
                        name,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.None);

                    pipe.WaitForConnection();

                    using var reader = new StreamReader(pipe, Encoding.UTF8);
                    var command = reader.ReadLine();

                    if (string.Equals(command, ExitCommand, StringComparison.Ordinal))
                    {
                        onExit();
                    }
                    else
                    {
                        onShow();
                    }
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
                {
                    // 取消或管道被关闭：结束监听。
                    return;
                }
            }
        })
        {
            IsBackground = true,
            Name = "Zentwik.SingleInstance",
        };

        _listener.Start();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();

        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // 没持有就释放：忽略。
        }

        _mutex.Dispose();
    }
}
