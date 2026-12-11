using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Zentwik.Core.Capabilities;
using Zentwik.Core.Helpers;
using Zentwik.Core.Ipc;
using Zentwik.Core.Serialization;
using Zentwik.Core.Services;

namespace Zentwik.Worker
{
    /// <summary>命名管道服务端：请求-响应，一行一条 JSON，每次请求一个连接。</summary>
    internal sealed partial class PipeServerService : IWorkerService
    {
        internal const int SnapshotLogLimit = 200;

        /// <summary>快照正文的字节预算。单条消息上限 512 KB，留一半给统计行与转义峰值。</summary>
        internal const int SnapshotLogBudgetBytes = 224 * 1024;

        /// <summary>
        /// 取最近 200 条日志（受 <see cref="SnapshotLogBudgetBytes"/> 约束），
        /// 首行附本次运行的累计条数与最近一条异常。
        /// </summary>
        internal PipeResponse RunSnapshotLogs()
        {
            IReadOnlyList<LogEntry> entries = _log.Snapshot();
            int start = SelectSnapshotStart(entries, SnapshotLogLimit, SnapshotLogBudgetBytes);

            string payload = BuildSnapshotPayload(
                entries, start,
                _log.TotalCount, _log.TotalInfo, _log.TotalWarn, _log.TotalError, _log.TotalCritical,
                _log.LastIssue);

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = $"最近 {entries.Count - start} 条日志，本次运行累计 {_log.TotalCount} 条",
                Payload = payload
            };
        }

        /// <summary>
        /// 从最新往回取，撞条数上限或字节预算就停：一场长消息风暴不该把整条响应顶过 MaxMessageBytes。
        /// 返回起始下标。
        /// </summary>
        internal static int SelectSnapshotStart(IReadOnlyList<LogEntry> entries, int limit, int budgetBytes)
        {
            int start = entries.Count;
            int bytes = 0;

            while (start > 0 && entries.Count - start < limit)
            {
                int lineBytes = EstimateLineBytes(entries[start - 1]);

                if (bytes + lineBytes > budgetBytes)
                    break;

                bytes += lineBytes;
                start--;
            }

            return start;
        }

        /// <summary>首行统计 + 从 <paramref name="start"/> 起的日志行，一行一条。</summary>
        internal static string BuildSnapshotPayload(
            IReadOnlyList<LogEntry> entries,
            int start,
            long total,
            long info,
            long warn,
            long error,
            long critical,
            LogEntry? issue)
        {
            StringBuilder builder = new();

            builder.Append(LogStatsPrefix)
                   .Append(total.ToString(CultureInfo.InvariantCulture)).Append('|')
                   .Append(info.ToString(CultureInfo.InvariantCulture)).Append('|')
                   .Append(warn.ToString(CultureInfo.InvariantCulture)).Append('|')
                   .Append(error.ToString(CultureInfo.InvariantCulture)).Append('|')
                   .Append(critical.ToString(CultureInfo.InvariantCulture));

            if (issue is null)
            {
                builder.Append("|||");
            }
            else
            {
                builder.Append('|')
                       .Append(issue.Time.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture))
                       .Append('|')
                       .Append(issue.LevelText)
                       .Append('|')
                       .Append(EscapeLogMessage(ClipIssue(issue.Message)));
            }

            for (int i = Math.Max(0, start); i < entries.Count; i++)
            {
                LogEntry entry = entries[i];

                builder.Append('\n');

                builder.Append(entry.Time.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture))
                       .Append('|')
                       .Append(entry.LevelText)
                       .Append('|')
                       .Append(EscapeLogMessage(entry.Message));
            }

            return builder.ToString();
        }

        /// <summary>单行日志的字节数上限估计：时间 24 + 级别 6 + 消息按 UTF-8 三字节 + 分隔符。</summary>
        private static int EstimateLineBytes(LogEntry entry) => 33 + (entry.Message.Length * 3);

        /// <summary>异常消息进统计行只留摘要，整段照抄会把首行撑成一条长消息。</summary>
        private static string ClipIssue(string message) =>
            message.Length <= 300 ? message : string.Concat(message.AsSpan(0, 300), "…");

        /// <summary>日志快照首行的统计前缀，后接总数、四个级别数与最近一条异常，用 <c>|</c> 分隔。</summary>
        internal const string LogStatsPrefix = "#stats|";

        /// <summary>clear-logs：清空内存缓冲并删日志文件；删文件不等待。</summary>
        internal PipeResponse RunClearLogs()
        {
            _log.Clear();

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = "已清空日志",
                Payload = null
            };
        }

        /// <summary>把换行转义成字面量：协议按行切分，一条日志必须占一行。</summary>
        private static string EscapeLogMessage(string message) =>
            message.Replace("\r\n", "\\n").Replace("\r", "\\n").Replace("\n", "\\n");
    }
}
