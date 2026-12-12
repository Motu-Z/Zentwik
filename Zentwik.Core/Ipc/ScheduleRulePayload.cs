using System.Text.Json.Serialization;

namespace Zentwik.Core.Ipc
{
    /// <summary>query-scheduling-rules 的返回元素：一条调度规则的只读投影。</summary>
    public sealed class ScheduleRulePayload
    {
        /// <summary>规则 Id（32 位无横线 GUID）。</summary>
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        /// <summary>进程名（含 .exe）。规则的业务键 —— 同名规则视为同一条。</summary>
        [JsonPropertyName("processName")]
        public string ProcessName { get; set; } = string.Empty;

        /// <summary>目标类型：<c>ccd</c> / <c>mask</c> / <c>none</c>。</summary>
        [JsonPropertyName("targetType")]
        public string TargetType { get; set; } = "none";

        /// <summary>目标值，格式见类注释。</summary>
        [JsonPropertyName("targetValue")]
        public string TargetValue { get; set; } = string.Empty;

        /// <summary>优先级档位（<c>High</c> / <c>Above Normal</c> / …）。空串 = 不改优先级。</summary>
        [JsonPropertyName("priority")]
        public string Priority { get; set; } = string.Empty;

        /// <summary>规则是否启用。关掉的规则仍保留，但后台不会按它调度。</summary>
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        /// <summary>旧版按路径存储时留下的路径。</summary>
        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;
    }
}
