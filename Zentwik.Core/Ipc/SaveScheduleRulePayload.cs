using System.Text.Json.Serialization;

namespace Zentwik.Core.Ipc
{
    /// <summary><c>save-scheduling-rule</c> 的 Payload 形状。</summary>
    public sealed class SaveScheduleRulePayload
    {
        /// <summary>要更新的规则 Id。只按进程名覆盖也能成立，但一旦这次编辑顺带改了进程名，就会变成 「旧名字那条还在、新名字多出一条」。</summary>
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        /// <summary>进程名（含 .exe，如 <c>msedge.exe</c>）。Worker 侧会 Trim；空白一律拒绝。</summary>
        [JsonPropertyName("processName")]
        public string ProcessName { get; set; } = string.Empty;

        /// <summary>目标类型：<c>ccd</c> 或 <c>mask</c>（忽略大小写）。</summary>
        [JsonPropertyName("targetType")]
        public string TargetType { get; set; } = string.Empty;

        /// <summary>目标值：<c>targetType=ccd</c> 时为**核心组序号**（<c>0</c> / <c>1</c> / …）；它现在也走「序号 → 掩码」换算，落盘一律是掩码。</summary>
        [JsonPropertyName("targetValue")]
        public string TargetValue { get; set; } = string.Empty;

        /// <summary>优先级档位（<c>High</c> / <c>Above Normal</c> / …）。空串 = 这条规则不碰优先级。</summary>
        [JsonPropertyName("priority")]
        public string Priority { get; set; } = string.Empty;

        /// <summary>规则是否启用。留空（null）= 保持该规则原值，新建时为 true。协议两个方向必须能对上。</summary>
        [JsonPropertyName("enabled")]
        public bool? Enabled { get; set; }
    }
}
