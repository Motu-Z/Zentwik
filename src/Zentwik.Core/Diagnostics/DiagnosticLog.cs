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

    private readonly string _directory;
    private readonly Lock _gate = new();
    private readonly bool _echo;
    private readonly Queue<LogEntryDto> _recent = new(RecentCapacity);
    private StreamWriter? _writer;
    private DateOnly _currentDay;
    private int _unflushed;
    private int _disposed;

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
    /// </summary>
    public void Debug(string message) => Write("debug", message, visibleToUi: false);

    public IReadOnlyList<LogEntryDto> Recent(int limit) => Recent(limit, null);

    public IReadOnlyList<LogEntryDto> RecentErrors(int limit) => Recent(limit, "error");

    private IReadOnlyList<LogEntryDto> Recent(int limit, string? level)
    {
        lock (_gate)
        {
            return _recent
                .Where(entry => level is null || entry.Level == level)
                .TakeLast(Math.Clamp(limit, 1, RecentCapacity))
                .ToArray();
        }
    }

    private void Write(string level, string message, bool visibleToUi = true)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var timestamp = DateTimeOffset.Now;
        var line = $"{timestamp:yyyy-MM-dd HH:mm:ss.fff} {level.ToUpperInvariant(),-5} {message}";

        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            // 只有用户可见级别进环形缓冲。debug 仍落盘，但不参与日志页、统计与「最近一条异常」。
            if (visibleToUi)
            {
                _recent.Enqueue(new LogEntryDto(timestamp, level, message));
                while (_recent.Count > RecentCapacity)
                {
                    _recent.Dequeue();
                }
            }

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
        var path = Path.Combine(_directory, $"agent-{today:yyyyMMdd}.log");
        var info = new FileInfo(path);
        if (info.Exists && info.Length > MaxFileBytes)
        {
            File.Move(path, Path.Combine(_directory, $"agent-{today:yyyyMMdd}-{DateTime.Now:HHmmss}.log"), overwrite: true);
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
            _writer?.Dispose();
            _writer = null;
        }
    }
}
