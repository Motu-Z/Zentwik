using System;

namespace Zentwik.Core.Helpers
{
    /// <summary>托盘生命周期的一次决策结果。</summary>
    public enum TrayAction
    {
        /// <summary>当前状态已经正确，不动资源。</summary>
        None = 0,

        /// <summary>需要创建托盘图标。</summary>
        Create = 1,

        /// <summary>需要销毁托盘图标。</summary>
        Dispose = 2
    }

    /// <summary>托盘图标「该不该存在」的纯决策逻辑；NotifyIcon 只在 UI 进程，这里只判定。</summary>
    public static class TrayPolicy
    {
        /// <summary>当前设置下是否应该存在托盘图标；--tray 是临时形态，由调用方并入 forceShow。</summary>
        public static bool ShouldShowTray(AutoStartMode mode, CloseBehavior behavior)
            => mode == AutoStartMode.WorkerWithTray || behavior == CloseBehavior.Tray;

        /// <summary>
        /// 由「应不应该有」与「现在有没有」推出要执行的动作。
        /// </summary>
        public static TrayAction Decide(bool shouldShow, bool exists)
        {
            if (shouldShow)
                return exists ? TrayAction.None : TrayAction.Create;

            return exists ? TrayAction.Dispose : TrayAction.None;
        }

        /// <summary>给日志用的一句话说明。</summary>
        public static string Describe(AutoStartMode mode, CloseBehavior behavior, bool exists)
            => $"托盘：自启形态={mode}，关闭行为={behavior}，应显示={ShouldShowTray(mode, behavior)}，" +
               $"当前{(exists ? "已创建" : "未创建")}";
    }
}
