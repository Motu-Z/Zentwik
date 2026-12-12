using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Zentwik.Core.Services
{
    /// <summary>进程身份：PID、映像名、创建时间、累计 CPU 时间（100ns）、基础优先级。</summary>
    internal readonly record struct ProcessIdentity(
        int Pid,
        string Name,
        long CreateTime,
        long CpuTime100Ns,
        int BasePriority);

    /// <summary>一帧全表进程快照：一次 <c>NtQuerySystemInformation(SystemProcessInformation)</c> 拿到 PID、映像名、创建时间、Kernel+User 时间、基础优先级，**不对任何进程 OpenProcess**。</summary>
    internal sealed unsafe partial class SystemProcessSnapshot
    {
        private const int InfoClassSystemProcessInformation = 5;
        private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
        private const int StatusBufferOverflow = unchecked((int)0xC0000023);

        /// <summary>起步 512 KB：300 进程连同各自的线程数组约 250 KB，卡在边界上会让首次采集必然重试一次。</summary>
        private const int InitialBytes = 512 * 1024;

        private const int MaxBytes = 64 * 1024 * 1024;
        private const int MaxAttempts = 8;

        [StructLayout(LayoutKind.Sequential)]
        private struct UnicodeString
        {
            /// <summary>字节数，不是字符数。</summary>
            public ushort Length;
            public ushort MaximumLength;
            public nint Buffer;
        }

        /// <summary>只声明到 InheritedFromUniqueProcessId 为止：后面的线程数组不读，靠 NextEntryOffset 跨过。</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct SystemProcessInformation
        {
            public uint NextEntryOffset;
            public uint NumberOfThreads;
            public long WorkingSetPrivateSize;
            public uint HardFaultCount;
            public uint NumberOfThreadsHighWatermark;
            public ulong CycleTime;
            public long CreateTime;
            public long UserTime;
            public long KernelTime;
            public UnicodeString ImageName;
            public int BasePriority;
            public nint UniqueProcessId;
            public nint InheritedFromUniqueProcessId;
        }

        [LibraryImport("ntdll.dll")]
        private static partial int NtQuerySystemInformation(
            int systemInformationClass, nint buffer, uint length, out uint returnLength);

        private readonly object _gate = new();

        private nint _buffer;
        private int _capacity = InitialBytes;

        /// <summary>进程名缓存：映像名是几百个字符串的固定集合，重复的很多（chrome.exe 开几十个）。用 span 查表而不是先 new string 再查：命中的路径上一次分配都没有， 只有从没见过的名字才落一个字符串。</summary>
        private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _nameLookup;

        public SystemProcessSnapshot()
        {
            _nameLookup = _names.GetAlternateLookup<ReadOnlySpan<char>>();
        }

        /// <summary>采一帧填进 <paramref name="sink"/>（先清空，复用同一个 List 避免每轮分配）。</summary>
        /// <returns>同一个 <paramref name="sink"/>；查询失败时为空表。</returns>
        public List<ProcessIdentity> Capture(List<ProcessIdentity> sink)
        {
            ArgumentNullException.ThrowIfNull(sink);
            sink.Clear();

            lock (_gate)
            {
                for (int attempt = 0; attempt < MaxAttempts; attempt++)
                {
                    if (_buffer == 0)
                        _buffer = (nint)NativeMemory.Alloc((nuint)_capacity);

                    int status = NtQuerySystemInformation(
                        InfoClassSystemProcessInformation, _buffer, (uint)_capacity, out uint needed);

                    // 两次调用之间进程数又涨了：按系统回报的长度重开，不猜。
                    if (status == StatusInfoLengthMismatch || status == StatusBufferOverflow)
                    {
                        if (!Grow(needed))
                            return sink;

                        continue;
                    }

                    if (status < 0)
                        return sink;

                    Walk(sink);
                    return sink;
                }

                return sink;
            }
        }

        private bool Grow(uint needed)
        {
            long wanted = Math.Max(needed, (long)_capacity * 2);

            if (wanted > MaxBytes)
                return false;

            _buffer = (nint)NativeMemory.Realloc((void*)_buffer, (nuint)wanted);
            _capacity = (int)wanted;
            return true;
        }

        /// <summary>命中缓存就复用同一个字符串实例，未见过才分配一次。</summary>
        private string ResolveName(ReadOnlySpan<char> raw)
        {
            if (_nameLookup.TryGetValue(raw, out string? cached))
                return cached;

            string name = new(raw);
            _names[name] = name;
            return name;
        }

        private void Walk(List<ProcessIdentity> sink)
        {
            byte* start = (byte*)_buffer;
            int offset = 0;
            int entrySize = sizeof(SystemProcessInformation);

            while (offset + entrySize <= _capacity)
            {
                SystemProcessInformation* entry = (SystemProcessInformation*)(start + offset);
                int pid = (int)entry->UniqueProcessId;

                // PID 0 是 Idle，不是可操作进程；ImageName 为空的是没有用户态映像的内核线程。
                if (pid > 0 && entry->ImageName.Length > 2 && entry->ImageName.Buffer != 0)
                {
                    ReadOnlySpan<char> raw = new(
                        (char*)entry->ImageName.Buffer, entry->ImageName.Length / 2);

                    if (!raw.IsEmpty)
                    {
                        sink.Add(new ProcessIdentity(
                            pid,
                            ResolveName(raw),
                            entry->CreateTime,
                            entry->UserTime + entry->KernelTime,
                            entry->BasePriority));
                    }
                }

                if (entry->NextEntryOffset == 0)
                    return;

                offset += (int)entry->NextEntryOffset;
            }
        }
    }
}
