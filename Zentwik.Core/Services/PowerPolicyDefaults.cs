namespace Zentwik.Core.Services
{
    /// <summary>
    /// 设置页「恢复默认电源策略」写入的一组折中值。
    ///
    /// 不是系统默认：真正的那份只能按方案性格 GUID 读（<c>PowerReadACDefaultIndex</c>），
    /// 见 <see cref="PowerPolicyService.RestoreDefaults"/>。这里给的是一组「哪儿都不极端」
    /// 的值，用来在自定义方案上快速回到可用状态。
    ///
    /// UI 与 Worker 各写一份的话，两边一旦不一致，界面会显示一组值、
    /// 写进系统的却是另一组 —— 而且两边都是「0 警告 0 错误」。
    /// </summary>
    public readonly record struct PowerPolicyDefaults(
        int Epp,
        int BoostMode,
        int MaxProcessorState,
        int MinProcessorState,
        int CoolingPolicy,
        int CoreParkingMin,
        int Aspm,
        bool IdleDisable)
    {
        /// <summary>插电：偏向性能，但不关闭节能特性。</summary>
        public static PowerPolicyDefaults Ac { get; } = new(
            Epp: 50,
            BoostMode: 1,
            MaxProcessorState: 100,
            MinProcessorState: 5,
            CoolingPolicy: 1,
            CoreParkingMin: 100,
            Aspm: 1,
            IdleDisable: false);

        /// <summary>用电池：降频、深省电。</summary>
        public static PowerPolicyDefaults Dc { get; } = new(
            Epp: 80,
            BoostMode: 1,
            MaxProcessorState: 80,
            MinProcessorState: 5,
            CoolingPolicy: 0,
            CoreParkingMin: 100,
            Aspm: 2,
            IdleDisable: false);
    }
}
