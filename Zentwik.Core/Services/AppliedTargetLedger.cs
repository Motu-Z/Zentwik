using System;
using System.Collections.Generic;

namespace Zentwik.Core.Services
{
    /// <summary>
    /// 每个 PID 上次成功下发的目标：掩码、绑定方式、优先级。
    ///
    /// 保存规则、切方案、改掩码都会让监听重扫一遍全部进程。重扫本来只为「让改动生效」，
    /// 但目标没变的进程也会被重写一次 —— 多出几次跨进程调用，日志里再刷一行「已绑定」。
    /// 三项都相同就跳过。
    ///
    /// 另记一份「动之前的优先级」，只给真正被下发过优先级的 PID 留位置。
    /// Windows 不暴露进程创建时的优先级类，改完再读只能读到我们写进去的值，
    /// 所以原值只能在第一次下发之前记下来。
    /// 这份记录随进程退出而失效，PID 被回收时由 <see cref="PruneTo"/> 一并清掉。
    /// </summary>
    public sealed class AppliedTargetLedger
    {
        public readonly record struct Target(ulong Mask, bool ByAffinityMask, string Priority);

        private readonly Dictionary<int, Target> _entries = new();
        private readonly Dictionary<int, string> _origins = new();
        private readonly object _gate = new();

        public int Count
        {
            get { lock (_gate) return _entries.Count; }
        }

        public void Note(int pid, Target target)
        {
            lock (_gate) _entries[pid] = target;
        }

        /// <summary>记下动之前的优先级。已有记录就不再覆盖 —— 第一次读到的才是原值。</summary>
        public void NoteOrigin(int pid, string label)
        {
            lock (_gate)
            {
                if (!_origins.ContainsKey(pid))
                    _origins[pid] = label;
            }
        }

        /// <summary>取动之前的优先级。null 表示本工具还没给这个 PID 下发过优先级。</summary>
        public string? OriginOf(int pid)
        {
            lock (_gate) return _origins.TryGetValue(pid, out string? label) ? label : null;
        }

        public bool Matches(int pid, Target target)
        {
            lock (_gate) return _entries.TryGetValue(pid, out Target entry) && entry == target;
        }

        public void Forget(int pid)
        {
            lock (_gate)
            {
                _entries.Remove(pid);
                _origins.Remove(pid);
            }
        }

        public void PruneTo(HashSet<int> alive)
        {
            lock (_gate)
            {
                List<int> stale = new();

                foreach (int pid in _entries.Keys)
                {
                    if (!alive.Contains(pid))
                        stale.Add(pid);
                }

                foreach (int pid in stale)
                    _entries.Remove(pid);

                // 原始优先级必须跟着一起清：PID 会被系统回收，
                // 留着旧记录会让下一个复用该 PID 的进程被写回别人的档位。
                // 没设过优先级时这份表是空的，直接跳过这一遍。
                if (_origins.Count == 0)
                    return;

                stale.Clear();

                foreach (int pid in _origins.Keys)
                {
                    if (!alive.Contains(pid))
                        stale.Add(pid);
                }

                foreach (int pid in stale)
                    _origins.Remove(pid);
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _entries.Clear();
                _origins.Clear();
            }
        }
    }
}
