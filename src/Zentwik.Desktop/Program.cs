using System.Diagnostics;
using Zentwik.Desktop.Services;
using Zentwik.Desktop.ViewModels;
using Zentwik.Localization;

namespace Zentwik.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();

        // MainViewModel 在构造时捕获 SynchronizationContext。必须先把 WinForms 的装上，
        // 否则它的 _ui.Post 会落到线程池，回调里改控件直接抛跨线程异常。
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());

        var sessionId = Process.GetCurrentProcess().SessionId;

        // 闸门必须在这里：MainViewModel 一构造就会建连接，晚了会白建一套会话再退出。
        // 也绝不能放进 MainForm/MainViewModel 构造函数——冒烟测试不走 Main，会被并行测试互相阻塞。
        using var gate = new SingleInstanceGate();
        if (!gate.TryAcquire())
        {
            gate.NotifyExistingInstance(sessionId);
            return;
        }

        var catalog = LocalizationCatalog.CreateDefault();
        var viewModel = new MainViewModel(catalog);

        using (var form = new MainForm(viewModel, catalog))
        {
            // 先建句柄，激活回调才能在窗体显示前安全地 BeginInvoke。
            _ = form.Handle;

            gate.StartListening(
                () => form.BeginInvoke(form.ShowFromTray),
                () => form.BeginInvoke(form.RequestExit),
                sessionId);

            Application.Run(form);
        }

        viewModel.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
