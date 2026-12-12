namespace Zentwik.Core.Helpers
{
    /// <summary>调校配置（CO 每核负压 + FMax）的持久化。</summary>
    public interface ITuningStore
    {
        TuningProfile Profile { get; }

        void Load();

        /// <summary>覆盖当前配置并落盘，同时刷新 AppliedAt。</summary>
        void Save(TuningProfile profile);

        /// <summary>全局重置：CO 归零、FMax 回到出厂基线。</summary>
        uint ResetToFactory();
    }
}
