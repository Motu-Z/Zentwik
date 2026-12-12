using System.Text.Json.Serialization;

namespace Zentwik.Core.Ipc
{
    /// <summary><c>query-smu-status</c> 的 Payload 形状。</summary>
    public sealed class SmuStatusPayload
    {
        /// <summary>PawnIO 驱动与管理员令牌是否就绪。</summary>
        [JsonPropertyName("available")]
        public bool Available { get; set; }

        /// <summary><c>ISmuReader.LastError</c> 原文；可用时为 null。</summary>
        [JsonPropertyName("error")]
        public string? Error { get; set; }

        /// <summary>处理器厂商：<c>amd</c> / <c>intel</c> / <c>unknown</c>。</summary>
        [JsonPropertyName("vendor")]
        public string? Vendor { get; set; }

        /// <summary>Intel MSR 调校通道是否就绪。</summary>
        [JsonPropertyName("intelTuning")]
        public bool IntelTuning { get; set; }

        /// <summary>后台服务是否以管理员令牌运行。与通道可用性分开，缺驱动时仍可能为 true。</summary>
        [JsonPropertyName("elevated")]
        public bool Elevated { get; set; }
    }
}
