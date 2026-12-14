using System.Collections.Generic;
using System.Text.Json.Serialization;
using Zentwik.Core.Helpers;
using Zentwik.Core.Ipc;
using Zentwik.Core.Services;

namespace Zentwik.Core.Serialization
{
    /// <summary>配置文件的 JSON 源生成上下文。所有配置文件类型必须在这里登记， 由编译器在构建期生成读写代码。</summary>
    [JsonSourceGenerationOptions(
        WriteIndented = true,
        GenerationMode = JsonSourceGenerationMode.Default)]
    [JsonSerializable(typeof(UiSettings))]
    [JsonSerializable(typeof(TuningProfile))]
    [JsonSerializable(typeof(BootGuardState))]
    [JsonSerializable(typeof(SchedulingProfile))]
    [JsonSerializable(typeof(List<CustomMask>))]
    [JsonSerializable(typeof(PlanFile))]
    // PlanEntry.PowerPolicy 复用了 IPC 的载荷类型。源生成上下文必须显式登记，
    // 否则 AOT 下写 plans.json 时这整块会被静默跳过，方案里的参数快照全丢。
    [JsonSerializable(typeof(ApplyPowerPolicyPayload))]

    // 同上：调校方案的功耗墙块（以及 tuning.json 里的那一份）也复用了 IPC 载荷类型。
    [JsonSerializable(typeof(PowerLimitRequest))]
    [JsonSerializable(typeof(IntelTuningBlock))]
    [JsonSerializable(typeof(LegacyProfileFile))]
    [JsonSerializable(typeof(ScenarioFile))]
    [JsonSerializable(typeof(PowerSchemeBaselineFile))]
    [JsonSerializable(typeof(PowerLimitBaseline))]

    // 数据位置记录。这条要在任何配置之前读，所以必须走源生成 ——
    // 反射序列化在 AOT 下会直接抛。
    [JsonSerializable(typeof(DataLocationRecord))]
    public sealed partial class AppJsonContext : JsonSerializerContext
    {
    }
}
