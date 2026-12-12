using System.Text.Json.Serialization;

namespace Zentwik.Core.Ipc
{
    /// <summary><c>query-processes</c> 的单条进程记录。</summary>
    public sealed class ProcessEntryPayload
    {
        [JsonPropertyName("pid")]
        public int Pid { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;

        /// <summary>CPU 占用百分比（采样值，不是精确计量）。</summary>
        [JsonPropertyName("cpu")]
        public double Cpu { get; set; }

        /// <summary>Windows 优先级类（ProcessPriorityClass 的数值）。</summary>
        [JsonPropertyName("priority")]
        public int Priority { get; set; }

        /// <summary>命中规则的 Name；未命中为 null。</summary>
        [JsonPropertyName("matchedRuleName")]
        public string? MatchedRuleName { get; set; }
    }
}
