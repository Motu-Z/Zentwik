namespace Zentwik.Core.Helpers
{
    /// <summary>开机自启的形态。界面要不要出现由 Worker 按本枚举决定（见 Worker 的 <c>--open-ui</c> / <c>--tray</c> 命令行开关）。</summary>
    public enum AutoStartMode
    {
        /// <summary>不注册计划任务。</summary>
        None = 0,

        /// <summary>只拉起 Worker：无窗口、无托盘，任务管理器之外看不见它。</summary>
        WorkerOnly = 1,

        /// <summary>拉起 Worker，并由它再拉起 UI 的托盘（UI 进程持有 NotifyIcon）。</summary>
        WorkerWithTray = 2,

        /// <summary>拉起 Worker，并由它再拉起 UI 主窗口。旧版 bool AutoStart=true 对应的形态。</summary>
        WorkerWithUI = 3
    }
}
