using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace Zentwik.Core.Services
{
    /// <summary>供电状态监听（电池 / 交流）。读一次状态只要一次系统调用， 但「状态什么时候变了」需要有人盯着 —— 而这个「盯着」的生命周期（什么时候开始、 什么时候停、停了要不要留兜底）不该混进判定逻辑里。</summary>
    public partial class PowerStatusWatcher
    {
        private readonly ILogService _log;

        public PowerStatusWatcher(ILogService log)
        {
            ArgumentNullException.ThrowIfNull(log);
            _log = log;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte Reserved1;
            public uint BatteryLifeTime;
            public uint BatteryFullLifeTime;
        }

        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

        private const byte AcLineOffline = 0;
        private const byte AcLineOnline = 1;

        /// <summary>兜底轮询间隔。SystemEvents.PowerModeChanged 依赖消息泵：WPF 主窗口在时它有， 但静默模式（-silent，无窗口）下不一定有。</summary>
        private const int PollIntervalMs = 30_000;

        /// <summary>供电状态变化。</summary>
        public event Action? Changed;

        private Timer? _poll;
        private int _attached;
        private int _lastKnownAc = -1;

        /// <summary>当前是否电池供电。台式机（无电池）恒为 false。</summary>
        public bool IsOnBattery
        {
            get
            {
                if (!GetSystemPowerStatus(out SYSTEM_POWER_STATUS status))
                    return false;

                // 255 = Unknown。读不到就当插着电：OnBattery 规则不命中，
                // 代价是「拔了电源没切方案」；反过来猜成电池则会误切，
                // 用户看到的是「我没拔电源怎么自己变了」—— 后者更难解释。
                return status.ACLineStatus == AcLineOffline;
            }
        }

        /// <summary>
        /// 开始监听。幂等：重复调用只挂一次。
        /// </summary>
        public void Start()
        {
            if (Interlocked.Exchange(ref _attached, 1) != 0)
                return;

            _lastKnownAc = IsOnBattery ? 0 : 1;

            try
            {
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
            }
            catch (Exception ex)
            {
                // SystemEvents 需要一个消息泵。挂不上不致命 —— 下面还有轮询兜底。
                _log.Warn($"电源事件订阅失败，改用轮询检测：{ex.Message}");
            }

            // dueTime 给足一个完整间隔：启动瞬间刚读过一次状态，不需要立刻再读。
            _poll = new Timer(OnPollTick, null, PollIntervalMs, PollIntervalMs);
        }

        /// <summary>停止监听。幂等。必须真的把 Timer 释放掉：场景总闸关掉后如果它还每 30 秒醒一次， 「关掉就等于零占用」这条约定就是假的。</summary>
        public void Stop()
        {
            // Exchange 返回的是旧值：旧值为 0 说明本来就没启动，才该直接返回。
            if (Interlocked.Exchange(ref _attached, 0) == 0)
                return;

            try
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            }
            catch
            {
                // 卸载失败无需处理：进程退出时系统自行回收
            }

            Timer? timer = Interlocked.Exchange(ref _poll, null);
            timer?.Dispose();
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            // 只关心供电状态变化。Suspend / Resume 是睡眠与恢复，
            // 那时供电状态未必变（合盖再打开，还是插着电），
            // 跟着重评一遍场景等于白切一次方案。
            if (e.Mode != PowerModes.StatusChange)
                return;

            RaiseIfChanged();
        }

        private void OnPollTick(object? state)
        {
            try
            {
                RaiseIfChanged();
            }
            catch (Exception ex)
            {
                _log.Warn($"电源状态轮询异常：{ex.Message}");
            }
        }

        /// <summary>只在状态真的翻转时才广播。</summary>
        private void RaiseIfChanged()
        {
            int current = IsOnBattery ? 0 : 1;
            if (Interlocked.Exchange(ref _lastKnownAc, current) == current)
                return;

            _log.Info(current == 0 ? "供电状态：电池" : "供电状态：交流");

            Action? handler = Changed;
            if (handler == null)
                return;

            try { handler(); }
            catch (Exception ex) { _log.Warn($"电源变化订阅者处理失败：{ex.Message}"); }
        }
    }
}
