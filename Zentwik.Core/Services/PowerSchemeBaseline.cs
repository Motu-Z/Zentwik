using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Zentwik.Core.Serialization;

namespace Zentwik.Core.Services
{
    /// <summary>八项之一的导入取值，AC / DC 各一份。</summary>
    public sealed class PowerSchemeBaselineValue
    {
        public Guid Subgroup { get; set; }

        public Guid Setting { get; set; }

        public int? Ac { get; set; }

        public int? Dc { get; set; }
    }

    /// <summary>导入某个 .pow 时该方案的八项取值。恢复默认先按它写回。</summary>
    public sealed class PowerSchemeBaseline
    {
        /// <summary>导入时记下的基线。</summary>
        public const string ImportKind = "import";

        /// <summary>第一次应用方案前记下的前值。</summary>
        public const string PreviousKind = "previous";

        public Guid Scheme { get; set; }

        /// <summary><see cref="ImportKind"/> 或 <see cref="PreviousKind"/>。</summary>
        public string Kind { get; set; } = ImportKind;

        public string Name { get; set; } = string.Empty;

        public DateTimeOffset ImportedAt { get; set; }

        public List<PowerSchemeBaselineValue> Values { get; set; } = new();
    }

    /// <summary><c>power-baselines.json</c> 的根对象。</summary>
    public sealed class PowerSchemeBaselineFile
    {
        public List<PowerSchemeBaseline> Schemes { get; set; } = new();
    }

    /// <summary>
    /// 导入基线存储。只记界面能改的八项：恢复默认与它同口径，多记的部分写不回去。
    /// 文件读坏了当成空，不影响电源页其他功能。
    /// </summary>
    public sealed class PowerSchemeBaselineStore
    {
        private readonly object _sync = new();

        private readonly string _filePath;

        public PowerSchemeBaselineStore(string filePath)
        {
            ArgumentException.ThrowIfNullOrEmpty(filePath);
            _filePath = filePath;
        }

        public PowerSchemeBaseline? TryGet(Guid scheme, string kind)
        {
            lock (_sync)
            {
                return Load().Schemes.FirstOrDefault(item => item.Scheme == scheme && item.Kind == kind);
            }
        }

        /// <summary>同方案同类型重复保存时覆盖：一条记录只描述一个时刻的值。</summary>
        public void Save(PowerSchemeBaseline baseline)
        {
            lock (_sync)
            {
                PowerSchemeBaselineFile file = Load();
                file.Schemes.RemoveAll(item => item.Scheme == baseline.Scheme && item.Kind == baseline.Kind);
                file.Schemes.Add(baseline);

                string? directory = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                File.WriteAllText(
                    _filePath,
                    JsonSerializer.Serialize(file, AppJsonContext.Default.PowerSchemeBaselineFile));
            }
        }

        private PowerSchemeBaselineFile Load()
        {
            if (!File.Exists(_filePath))
                return new PowerSchemeBaselineFile();

            try
            {
                string json = File.ReadAllText(_filePath);
                return JsonSerializer.Deserialize(json, AppJsonContext.Default.PowerSchemeBaselineFile)
                       ?? new PowerSchemeBaselineFile();
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                return new PowerSchemeBaselineFile();
            }
        }
    }
}
