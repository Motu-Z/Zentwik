using System.Text.Json.Serialization;

namespace Zentwik.Core.Ipc
{
    /// <summary><c>apply-power-policy</c> 的入参。</summary>
    public sealed class ApplyPowerPolicyPayload
    {
        /// <summary>写到哪个方案。null = 当前活动方案。</summary>
        [JsonPropertyName("schemeId")]
        public Guid? SchemeId { get; set; }

        /// <summary>EPP，0-100。null = 不改。</summary>
        [JsonPropertyName("epp")]
        public int? Epp { get; set; }

        /// <summary>Boost 模式，0-4。null = 不改。</summary>
        [JsonPropertyName("boostMode")]
        public int? BoostMode { get; set; }

        /// <summary>最大处理器状态，50-100。null = 不改。</summary>
        [JsonPropertyName("maxProcessorState")]
        public int? MaxProcessorState { get; set; }

        /// <summary>最小处理器状态，0-100。null = 不改。</summary>
        [JsonPropertyName("minProcessorState")]
        public int? MinProcessorState { get; set; }

        /// <summary>系统散热方式，0 = 被动，1 = 主动。null = 不改。</summary>
        [JsonPropertyName("coolingPolicy")]
        public int? CoolingPolicy { get; set; }

        /// <summary>核心停泊最小核心数，0-100（100 = 不停泊）。null = 不改。</summary>
        [JsonPropertyName("coreParkingMin")]
        public int? CoreParkingMin { get; set; }

        /// <summary>ASPM，0-2。null = 不改。</summary>
        [JsonPropertyName("aspm")]
        public int? Aspm { get; set; }

        /// <summary>是否禁用处理器空闲（C-State）。</summary>
        [JsonPropertyName("idleDisable")]
        public bool? IdleDisable { get; set; }

        /// <summary>AC / DC 共十个字段一个都没填。一旦被写进 JSON，对端会看到一个凭空多出来的 <c>isEmpty</c> 键， 而它永远为 false（序列化时请求已经非空了）。</summary>
        [JsonIgnore]
        public bool IsEmpty =>
            Epp is null
            && BoostMode is null
            && MaxProcessorState is null
            && MinProcessorState is null
            && CoolingPolicy is null
            && CoreParkingMin is null
            && Aspm is null
            && IdleDisable is null
            && DcEpp is null
            && DcBoostMode is null
            && DcMaxProcessorState is null
            && DcMinProcessorState is null
            && DcCoolingPolicy is null
            && DcCoreParkingMin is null
            && DcAspm is null
            && DcIdleDisable is null;

        // ==================== 电池（DC）====================
        //
        // 与上面五项一一对应，null 同样是「不改」。
        // 台式机没有电池，这五项不会有任何调用方去填。

        /// <summary>电池供电下的 EPP，0-100。null = 不改。</summary>
        [JsonPropertyName("dcEpp")]
        public int? DcEpp { get; set; }

        /// <summary>电池供电下的 Boost 模式，0-4。null = 不改。</summary>
        [JsonPropertyName("dcBoostMode")]
        public int? DcBoostMode { get; set; }

        /// <summary>电池供电下的最大处理器状态，50-100。null = 不改。</summary>
        [JsonPropertyName("dcMaxProcessorState")]
        public int? DcMaxProcessorState { get; set; }

        /// <summary>电池供电下的最小处理器状态，0-100。null = 不改。</summary>
        [JsonPropertyName("dcMinProcessorState")]
        public int? DcMinProcessorState { get; set; }

        /// <summary>电池供电下的系统散热方式，0 = 被动，1 = 主动。null = 不改。</summary>
        [JsonPropertyName("dcCoolingPolicy")]
        public int? DcCoolingPolicy { get; set; }

        /// <summary>电池供电下的核心停泊最小核心数，0-100。null = 不改。</summary>
        [JsonPropertyName("dcCoreParkingMin")]
        public int? DcCoreParkingMin { get; set; }

        /// <summary>电池供电下的 ASPM，0-2。null = 不改。</summary>
        [JsonPropertyName("dcAspm")]
        public int? DcAspm { get; set; }

        /// <summary>电池供电下是否禁用空闲。null = 不改。</summary>
        [JsonPropertyName("dcIdleDisable")]
        public bool? DcIdleDisable { get; set; }
    }
}
