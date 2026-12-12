using System;
using System.IO;
using Zentwik.Core.Services;
using Zentwik.Core.Serialization;

namespace Zentwik.Core.Helpers
{
    /// <summary>调校配置（Curve Optimizer 每核负压 + FMax），持久化到 %APPDATA%\Zentwik\tuning.json。</summary>
    public sealed class TuningProfile
    {
        /// <summary>每核 CO 值（长度 = 物理核心数，范围 [-50, +50]，0 = 不偏移；负降压 / 正加压）。</summary>
        public int[] CurveOptimizer { get; set; } = Array.Empty<int>();

        /// <summary>FMax 上限（MHz）。0 = 未设置。</summary>
        public uint FMaxMHz { get; set; }

        /// <summary>FMax 出厂基线（MHz）。</summary>
        public uint FMaxBaselineMHz { get; set; }

        /// <summary>功耗墙（RSMU DPTC）。</summary>
        public PowerLimitRequest? PowerLimit { get; set; }

        /// <summary>Intel 调校块；null = 不碰。与 CO / FMax / 功耗墙互斥。</summary>
        public IntelTuningBlock? Intel { get; set; }

        /// <summary>最近一次成功应用的时间（本地时间，ISO8601）。</summary>
        public string? AppliedAt { get; set; }
    }

    public class TuningStore : ITuningStore
    {
        private readonly ILogService _log;
        private readonly IAppPaths _paths;

        public TuningStore(ILogService log, IAppPaths paths)
        {
            ArgumentNullException.ThrowIfNull(log);
            _log = log;
            ArgumentNullException.ThrowIfNull(paths);
            _paths = paths;
        }

        private string FilePath => _paths.File("tuning.json");

        public TuningProfile Profile { get; private set; } = new();

        public void Load()
        {
            try
            {
                if (JsonFile.Read(FilePath, AppJsonContext.Default.TuningProfile) is { } loaded)
                    Profile = loaded;
            }
            catch
            {
                Profile = new TuningProfile();
            }
        }

        /// <summary>用给定设定覆盖当前 Profile 并落盘（先写临时文件再原子替换）。</summary>
        public void Save(TuningProfile profile)
        {
            profile.AppliedAt = DateTime.Now.ToString("o");

            try
            {
                JsonFile.Write(FilePath, profile, AppJsonContext.Default.TuningProfile);
                Profile = profile;
            }
            catch (Exception ex)
            {
                _log.Error($"保存调校配置失败：{ex.Message}");
                throw;
            }
        }

        /// <summary>全局重置为出厂值：CO 归零（CurveOptimizer 置空）、FMax 恢复 TuningProfile.FMaxBaselineMHz。</summary>
        public uint ResetToFactory()
        {
            uint baseline = Profile.FMaxBaselineMHz;

            Save(new TuningProfile
            {
                CurveOptimizer = Array.Empty<int>(),
                FMaxMHz = baseline,
                FMaxBaselineMHz = baseline,

                // 功耗墙归 null：重置后不写 DPTC，让固件用它自己的上限。
                PowerLimit = null
            });

            if (baseline == 0)
                _log.Info("全局重置：CO 归零；FMax 出厂基线未知，未写回 FMax");
            else
                _log.Info($"全局重置：CO 归零，FMax 恢复出厂 {baseline} MHz");

            return baseline;
        }
    }
}
