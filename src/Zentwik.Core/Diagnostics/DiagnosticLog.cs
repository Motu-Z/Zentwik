using System.Text;
using Zentwik.Contracts.Dto;

namespace Zentwik.Core.Diagnostics;

/// <summary>按天分文件；只记操作事实，不记完整配置内容。</summary>
public sealed class DiagnosticLog : IDisposable
{
    private const long MaxFileBytes = 8 * 1024 * 1024;
    private const int RecentCapacity = 200;
    private const string LevelInfo = "info";
    private const string LevelDebug = "debug";

    /// <summary>info 日志攒够这么多行刷一次盘；崩溃最多丢这么多行，换来不做逐行系统调用。</summary>
    private const int FlushThreshold = 32;

    /// <summary>同一条 debug 消息在这个窗口内再次出现，合并成一行「重复 N 次」。</summary>
    private static readonly TimeSpan DebugCoalesceWindow = TimeSpan.FromSeconds(2);

    private readonly string _directory;
    private readonly Lock _gate = new();
    private readonly bool _echo;
    private readonly Queue<LogEntryDto> _recent = new(RecentCapacity);
    private StreamWriter? _writer;
    private DateOnly _currentDay;
    private int _unflushed;
    private int _disposed;

    // 挂起中的 debug 组：同一条消息在窗口内重复只计次，凑不到第二条就等下一个日志事件时落盘。
    private string? _pendingDebug;
    private DateTimeOffset _pendingSince;
    private DateTimeOffset _pendingLast;
    private int _pendingCount;

    public DiagnosticLog(string dataDirectory, bool echoToConsole = true)
    {
        _directory = Path.Combine(dataDirectory, "logs");
        _echo = echoToConsole;
        Directory.CreateDirectory(_directory);
    }

    public string DirectoryPath => _directory;

    public string? CurrentFilePath => _writer?.BaseStream is { } stream
        ? (stream as FileStream)?.Name
        : null;

    public void Info(string message) => Write("info", message);

    public void Warn(string message) => Write("warn", message);

    public void Error(string message) => Write("error", message);

    /// <summary>
    /// 调试级：照常写进日志文件（排查时能翻到），但<b>不进 <see cref="Recent"/> 缓冲</b>，
    /// 因此不会出现在用户日志页，也不会污染统计与「最近一条异常」。
    /// 用途是连接生命周期这类实现细节——旧版 Worker 从不记它们，记了就是刷屏。
    /// 同一条文本在 2 秒内重复只记一次并标注次数：一次客户端启动连开十几次管道，
    /// 写十几行一模一样的「客户端接入 pid 1234」就是垃圾。
    /// </summary>
    public void Debug(string message)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var now = DateTimeOffset.Now;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (_pendingDebug is not null)
            {
                if (string.Equals(_pendingDebug, message, StringComparison.Ordinal)
                    && now - _pendingLast <= DebugCoalesceWindow)
                {
                    _pendingCount++;
                    _pendingLast = now;
                    return;
                }

                FlushDebugLocked();
            }

            _pendingDebug = message;
            _pendingSince = now;
            _pendingLast = now;
            _pendingCount = 1;
        }
    }

    public IReadOnlyList<LogEntryDto> Recent(int limit) => Recent(limit, null);

    public IReadOnlyList<LogEntryDto> RecentErrors(int limit) => Recent(limit, "error");

    /// <summary>按级别过滤的环形缓冲。<paramref name="level"/> 为 null 表示不过滤。</summary>
    public IReadOnlyList<LogEntryDto> Recent(int limit, string? level)
    {
        lock (_gate)
        {
            return _recent
                .Where(entry => level is null || entry.Level == level)
                .TakeLast(Math.Clamp(limit, 1, RecentCapacity))
                .ToArray();
        }
    }

    /// <summary>
    /// 把日志文件按级别与行数过滤后另存一份。读的是磁盘上的分日文件而不是环形缓冲：
    /// debug 行进文件不进缓冲，从缓冲导出等于把它们悄悄丢掉。
    /// </summary>
    /// <returns>写出的行数与字节数。</returns>
    public (int Lines, long Bytes) Export(string path, string? level, int limit)
    {
        // 写自己的日志前先把手里的缓冲落盘，否则刚发生的那几行不在文件里。
        lock (_gate)
        {
            FlushDebugLocked();
            _writer?.Flush();
        }

        var lines = ReadLogLines(level, limit);
        var text = string.Join(Environment.NewLine, lines);

        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, lines.Count == 0 ? string.Empty : text + Environment.NewLine, Encoding.UTF8);

        return (lines.Count, new FileInfo(path).Length);
    }

    /// <summary>从最新的分日文件往前收集，够 limit 行就停。</summary>
    private List<string> ReadLogLines(string? level, int limit)
    {
        var collected = new List<string>();
        var wanted = Math.Clamp(limit, 1, 200_000);

        // 旧版本写的是 agent-*.log：改名后仍要读得到，否则升级当天历史日志会从日志页消失。
        var files = System.IO.Directory
            .EnumerateFiles(_directory, "service-*.log")
            .Concat(System.IO.Directory.EnumerateFiles(_directory, "agent-*.log"))
            .OrderDescending();

        foreach (var path in files)
        {
            string[] lines;
            try
            {
                lines = ReadAllLinesShared(path);
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            for (var i = lines.Length - 1; i >= 0 && collected.Count < wanted; i--)
            {
                if (MatchesLevel(lines[i], level))
                {
                    collected.Add(lines[i]);
                }
            }

            if (collected.Count >= wanted)
            {
                break;
            }
        }

        collected.Reverse();
        return collected;
    }

    /// <summary>日志文件由本进程持写句柄，共享模式必须含 Write，否则连自己都读不开。</summary>
    private static string[] ReadAllLinesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            lines.Add(line);
        }

        return [.. lines];
    }

    /// <summary>级别在行内的位置由 <see cref="EmitLocked"/> 的格式决定：23 位时间戳 + 空格 + 5 位级别。</summary>
    private static bool MatchesLevel(string line, string? level) =>
        level is null
        || (line.Length > 29
            && string.Equals(line.Substring(24, 5).TrimEnd(), level, StringComparison.OrdinalIgnoreCase));

    private void Write(string level, string message, bool visibleToUi = true)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var timestamp = DateTimeOffset.Now;

        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            // 挂起的 debug 组先落盘，保证文件里的时间顺序不乱。
            FlushDebugLocked();

            // 只有用户可见级别进环形缓冲。debug 仍落盘，但不参与日志页、统计与「最近一条异常」。
            if (visibleToUi)
            {
                _recent.Enqueue(new LogEntryDto(timestamp, level, message));
                while (_recent.Count > RecentCapacity)
                {
                    _recent.Dequeue();
                }
            }

            EmitLocked(timestamp, level, message);
        }
    }

    /// <summary>把挂起中的 debug 组写成一行。调用方必须已持有 <see cref="_gate"/>。</summary>
    private void FlushDebugLocked()
    {
        if (_pendingDebug is null)
        {
            return;
        }

        var message = _pendingCount > 1
            ? $"{_pendingDebug}（{_pendingSince:HH:mm:ss}–{_pendingLast:HH:mm:ss} 重复 {_pendingCount} 次）"
            : _pendingDebug;

        var timestamp = _pendingSince;
        _pendingDebug = null;
        _pendingCount = 0;
        EmitLocked(timestamp, LevelDebug, message);
    }

    /// <summary>真正的落盘与回显。调用方必须已持有 <see cref="_gate"/> 并做过只读检查。</summary>
    private void EmitLocked(DateTimeOffset timestamp, string level, string message)
    {
        var line = $"{timestamp:yyyy-MM-dd HH:mm:ss.fff} {level.ToUpperInvariant(),-5} {message}";

        try
        {
            EnsureWriter();
            _writer?.WriteLine(line);

            // 警告与错误立即落盘（出问题时最需要它们）；info 与 debug 攒批再刷。
            // 每行都 Flush 等于每行一次系统调用，高频日志会把磁盘当水管用。
            bool immediate = !string.Equals(level, LevelInfo, StringComparison.Ordinal)
                          && !string.Equals(level, LevelDebug, StringComparison.Ordinal);

            if (immediate)
            {
                _writer?.Flush();
                _unflushed = 0;
            }
            else if (++_unflushed >= FlushThreshold)
            {
                _writer?.Flush();
                _unflushed = 0;
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        if (_echo)
        {
            Console.WriteLine(line);
        }
    }

    private void EnsureWriter()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (_writer is not null && _currentDay == today)
        {
            return;
        }

        _writer?.Dispose();
        _unflushed = 0;
        _currentDay = today;
        var path = Path.Combine(_directory, $"service-{today:yyyyMMdd}.log");
        var info = new FileInfo(path);
        if (info.Exists && info.Length > MaxFileBytes)
        {
            File.Move(path, Path.Combine(_directory, $"service-{today:yyyyMMdd}-{DateTime.Now:HHmmss}.log"), overwrite: true);
        }

        _writer = new StreamWriter(path, append: true, Encoding.UTF8);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            // 进程退出前把挂起的 debug 组落掉，否则最后一组会丢。
            FlushDebugLocked();
            _writer?.Dispose();
            _writer = null;
        }
    }
}
