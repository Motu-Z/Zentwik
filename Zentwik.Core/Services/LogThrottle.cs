using System;
using System.Collections.Generic;

namespace Zentwik.Core.Services
{
    /// <summary>日志节流：同一个 key 在一个时间窗内只放行一次，其余计数后补报。也就是说 N 总是滞后的 —— 但日志本来就是事后看的，滞后一窗没有实际影响， 换来的是不需要额外的定时器去冲刷（后台零占用这条线不能破）。</summary>
    public sealed class LogThrottle
    {
        /// <summary>节流窗口。60 秒是用户要求的粒度，也刚好是「一条 WARN 只占一屏」的量级。</summary>
        private const int WindowMs = 60_000;

        /// <summary>表的容量上限。key 里带进程名，理论上无界（每次启动都是一批新名字）。</summary>
        private const int MaxKeys = 256;

        private sealed class Bucket
        {
            public long WindowStartMs;
            public int Suppressed;
        }

        private readonly Dictionary<string, Bucket> Buckets =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly object Gate = new();

        /// <summary>申请一次写日志的许可。</summary>
        public bool TryAcquire(string key, out int suppressed)
        {
            suppressed = 0;

            long now = Environment.TickCount64;

            lock (Gate)
            {
                Buckets.TryGetValue(key, out Bucket? bucket);

                if (bucket != null && now - bucket.WindowStartMs < WindowMs)
                {
                    bucket.Suppressed++;
                    return false;
                }

                // 上一个窗口压掉的条数交给这一条带出去
                if (bucket != null)
                    suppressed = bucket.Suppressed;

                if (bucket == null && Buckets.Count >= MaxKeys)
                    Buckets.Clear();

                Buckets[key] = new Bucket { WindowStartMs = now, Suppressed = 0 };
                return true;
            }
        }

        /// <summary>清掉某个 key 的窗口。</summary>
        public void Reset(string key)
        {
            lock (Gate)
                Buckets.Remove(key);
        }

        /// <summary>拼在日志末尾的「被抑制」后缀。没有抑制时返回空串。</summary>
        public static string SuppressedSuffix(int suppressed) =>
            suppressed > 0 ? $"（另有 {suppressed} 条相同错误已抑制）" : string.Empty;
    }
}
