using System;
using System.Collections.Generic;

namespace Zentwik.Core.Services
{
    /// <summary>PID → 进程创建时间。</summary>
    internal sealed class ProcessInstanceLedger
    {
        private readonly Dictionary<int, long> _entries = new();
        private readonly object _gate = new();

        /// <summary>记下实例标识。<paramref name="ticks"/> 为 0（读不到）也记：下次读到再补。</summary>
        public void Note(int pid, long ticks)
        {
            lock (_gate)
                _entries[pid] = ticks;
        }

        public void Forget(int pid)
        {
            lock (_gate)
                _entries.Remove(pid);
        }

        public void Clear()
        {
            lock (_gate)
                _entries.Clear();
        }

        public void PruneTo(IReadOnlySet<int> alive)
        {
            lock (_gate)
            {
                List<int>? dead = null;

                foreach (int pid in _entries.Keys)
                {
                    if (!alive.Contains(pid))
                        (dead ??= new()).Add(pid);
                }

                if (dead is null)
                    return;

                foreach (int pid in dead)
                    _entries.Remove(pid);
            }
        }

        /// <summary>取出创建时间已变的 PID，并从表里移除（下一轮全量扫描会当新进程重新判定）。</summary>
        public int[] TakeReused(Func<int, long> readTicks)
        {
            lock (_gate)
            {
                List<int>? reused = null;

                foreach (KeyValuePair<int, long> pair in _entries)
                {
                    long current;

                    try
                    {
                        current = readTicks(pair.Key);
                    }
                    catch
                    {
                        continue;
                    }

                    if (current == 0)
                        continue;

                    if (pair.Value == 0)
                        _entries[pair.Key] = current;
                    else if (pair.Value != current)
                        (reused ??= new()).Add(pair.Key);
                }

                if (reused is null)
                    return Array.Empty<int>();

                foreach (int pid in reused)
                    _entries.Remove(pid);

                return reused.ToArray();
            }
        }
    }
}
