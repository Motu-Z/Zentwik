namespace Zentwik.Core.Helpers
{
    /// <summary>关闭主窗口时的行为；要落 ui.json，故枚举定义在 Core（AppJsonContext 在此）。</summary>
    public enum CloseBehavior
    {
        /// <summary>B1：完全退出。UI 退出，并让本次 UI 拉起的 Worker 一起退出。</summary>
        Exit = 0,

        /// <summary>B2：收进托盘。界面退出，后台服务与托盘保留（托盘由后台服务持有）。</summary>
        Tray = 1,

        /// <summary>B3：旧的「只留后台服务」。托盘归后台服务后与 B2 等价，读取时归一。</summary>
        WorkerOnly = 2
    }

    /// <summary>一次关闭动作的判定结果。只有 Tray 需要： 托盘下次「打开」时要新建窗口，而 MainWindow 还指向已销毁的旧对象。</summary>
    public readonly record struct CloseDecision(
        bool Cancel,
        bool Shutdown,
        bool ClearMainWindow,
        string LogMessage);

    /// <summary>关闭行为的判定规则。两者都是「窗口关掉、UI 进程退出」，差别只在 <c>App.OnExit</c> 里要不要 给 Worker 发 shutdown。</summary>
    public static class CloseBehaviorPolicy
    {
        /// <summary>旧配置里的「只留后台服务」与「收进托盘」在新架构下等价：都退界面、留后台服务。</summary>
        public static CloseBehavior Normalize(CloseBehavior behavior) =>
            behavior == CloseBehavior.WorkerOnly ? CloseBehavior.Tray : behavior;

        /// <summary>三档的中文说明。</summary>
        public static string Describe(CloseBehavior behavior) => behavior switch
        {
            CloseBehavior.Exit => "完全退出",
            CloseBehavior.Tray => "收进托盘",
            CloseBehavior.WorkerOnly => "收进托盘（旧版）",
            _ => "未知行为"
        };

        public static CloseDecision Decide(CloseBehavior behavior) => behavior switch
        {
            CloseBehavior.Tray => new CloseDecision(
                Cancel: false,
                Shutdown: true,
                ClearMainWindow: false,
                LogMessage: "[关闭行为] Tray：界面退出，后台服务与托盘保留（OnExit 不发 shutdown）"),

            CloseBehavior.WorkerOnly => new CloseDecision(
                Cancel: false,
                Shutdown: true,
                ClearMainWindow: false,
                LogMessage: "[关闭行为] WorkerOnly：旧值，按收进托盘处理，后台服务保留"),

            _ => new CloseDecision(
                Cancel: false,
                Shutdown: true,
                ClearMainWindow: false,
                LogMessage: "[关闭行为] Exit：UI 进程退出，OnExit 再决定是否让本次拉起的 Worker 一起退")
        };
    }
}
