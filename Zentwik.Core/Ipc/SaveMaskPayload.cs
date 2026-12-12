using System.Text.Json.Serialization;
using Zentwik.Core.Helpers;

namespace Zentwik.Core.Ipc
{
    /// <summary><c>save-mask</c> 的入参。与 <c>save-scenario-rule</c> 同一口径：空 = 让 Worker 生成 Id， 非空 = 必须命中已有掩码。</summary>
    public sealed class SaveMaskPayload
    {
        /// <summary>掩码 Id；空串 = 新建。</summary>
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        /// <summary>显示名。</summary>
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>逻辑核掩码，位 i = 1 表示包含逻辑处理器 i（线格式为十六进制串）。</summary>
        [JsonPropertyName("mask")]
        public CoreMask Mask { get; set; }

        /// <summary>下发方式：<c>cpuSets</c>（默认）或 <c>affinityMask</c>。</summary>
        [JsonPropertyName("type")]
        public string Type { get; set; } = MaskTypeNames.CpuSets;
    }
}
