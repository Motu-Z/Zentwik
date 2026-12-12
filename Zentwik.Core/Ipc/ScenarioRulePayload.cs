using System.Text.Json.Serialization;
using Zentwik.Core.Services;

namespace Zentwik.Core.Ipc
{
    /// <summary>场景规则在管道上的形状（<c>query-scenario-rules</c> 的返回元素、 <c>save-scenario-rule</c> 的入参）。</summary>
    public sealed class ScenarioRulePayload
    {
        /// <summary>规则 Id。**空串表示新建** —— Worker 侧会保留 <c>ScenarioRule.Id</c> 初始化器生成的新 Guid，而不是用空串覆盖它。</summary>
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        /// <summary>触发源。序列化为名称（<c>ProcessRunning</c> / <c>OnBattery</c> / <c>OnAcPower</c>）。</summary>
        [JsonPropertyName("trigger")]
        [JsonConverter(typeof(JsonStringEnumConverter<ScenarioTrigger>))]
        public ScenarioTrigger Trigger { get; set; } = ScenarioTrigger.ProcessRunning;

        /// <summary>触发参数：进程类触发填进程名；电源类触发留空。</summary>
        [JsonPropertyName("argument")]
        public string Argument { get; set; } = string.Empty;

        /// <summary>命中后要切换到的方案 Id。必须是已存在的方案；空串表示不动调校。</summary>
        [JsonPropertyName("profileId")]
        public string ProfileId { get; set; } = string.Empty;

        /// <summary>命中后切换到的调度方案 Id，空串表示不动调度。</summary>
        [JsonPropertyName("maskId")]
        public string MaskId { get; set; } = string.Empty;

        /// <summary>命中后切换到的电源方案 Guid（字符串形态）；空串表示不动电源。</summary>
        [JsonPropertyName("powerSchemeId")]
        public string PowerSchemeId { get; set; } = string.Empty;

        /// <summary>仲裁优先级：同时命中多条时，数字小的赢。</summary>
        [JsonPropertyName("priority")]
        public int Priority { get; set; }

        /// <summary>是否启用。</summary>
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;
    }
}
