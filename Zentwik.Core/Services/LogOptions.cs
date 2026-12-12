using System.IO;

namespace Zentwik.Core.Services
{
    /// <summary>日志服务的构造参数。</summary>
    public sealed class LogOptions
    {
        /// <summary>日志目录。默认 <c>%AppData%\Zentwik\Logs</c>。</summary>
        public string Directory { get; set; } = string.Empty;

        /// <summary>界面日志条数上限。</summary>
        public int MaxEntries { get; set; } = 200;

        /// <summary>单次丢弃的批量。逐条删会让列表每条日志都整体重排一次。</summary>
        public int TrimBatch { get; set; } = 32;

        /// <summary>单条消息进入内存集合时的长度上限。</summary>
        public int MaxMessageChars { get; set; } = 2000;

        /// <summary>日志文件名前缀，实际文件名为 <c>{FilePrefix}{yyyyMMdd}.log</c>。</summary>
        public string FilePrefix { get; set; } = "zentwik-";

        /// <summary>日志文件留存天数，超期的在启动时删除。</summary>
        public int RetentionDays { get; set; } = 14;

        /// <summary>待写队列容量上限，防止磁盘卡顿时积压成隐形内存泄漏。</summary>
        public int MaxPendingEntries { get; set; } = 800;

        /// <summary>初始是否记录 Debug 级。</summary>
        public bool Verbose { get; set; }

        internal LogOptions Normalize()
        {
            return new LogOptions
            {
                Directory = string.IsNullOrWhiteSpace(Directory) ? Path.GetTempPath() : Directory,
                FilePrefix = NormalizePrefix(FilePrefix),
                MaxEntries = MaxEntries > 0 ? MaxEntries : 200,
                TrimBatch = TrimBatch > 0 ? TrimBatch : 32,
                MaxMessageChars = MaxMessageChars > 0 ? MaxMessageChars : 2000,
                RetentionDays = RetentionDays > 0 ? RetentionDays : 14,
                MaxPendingEntries = MaxPendingEntries > 0 ? MaxPendingEntries : 800,
                Verbose = Verbose
            };
        }

        /// <summary>前缀一律补上结尾的 <c>-</c>。</summary>
        private static string NormalizePrefix(string? prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix))
                return "zentwik-";

            string trimmed = prefix.Trim();
            return trimmed.EndsWith('-') ? trimmed : trimmed + "-";
        }
    }
}
