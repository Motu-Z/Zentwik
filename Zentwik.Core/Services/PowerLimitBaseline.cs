using System;
using System.IO;
using System.Text.Json;
using Zentwik.Core.Serialization;

namespace Zentwik.Core.Services
{
    /// <summary>四条上限被接管前的系统值。null = 该项没被接管。</summary>
    public sealed class PowerLimitBaseline
    {
        public int? FastWatts { get; set; }

        public int? SlowWatts { get; set; }

        public int? TdcAmps { get; set; }

        public int? EdcAmps { get; set; }
    }

    /// <summary>接管前值，<c>power-limit-baseline.json</c>。界面用它显示「系统值」。</summary>
    public sealed class PowerLimitBaselineStore
    {
        private readonly object _sync = new();

        private readonly string _filePath;

        public PowerLimitBaselineStore(string filePath)
        {
            ArgumentException.ThrowIfNullOrEmpty(filePath);
            _filePath = filePath;
        }

        public PowerLimitBaseline Load()
        {
            lock (_sync)
            {
                if (!File.Exists(_filePath))
                    return new PowerLimitBaseline();

                try
                {
                    string json = File.ReadAllText(_filePath);
                    return JsonSerializer.Deserialize(json, AppJsonContext.Default.PowerLimitBaseline)
                           ?? new PowerLimitBaseline();
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    return new PowerLimitBaseline();
                }
            }
        }

        public int? Get(string item) => item switch
        {
            "fast" => Load().FastWatts,
            "slow" => Load().SlowWatts,
            "tdc" => Load().TdcAmps,
            "edc" => Load().EdcAmps,
            _ => null,
        };

        /// <summary>记下原值；传 null 表示该项已交回系统。</summary>
        public void Set(string item, int? value)
        {
            lock (_sync)
            {
                PowerLimitBaseline baseline = Load();

                switch (item)
                {
                    case "fast": baseline.FastWatts = value; break;
                    case "slow": baseline.SlowWatts = value; break;
                    case "tdc": baseline.TdcAmps = value; break;
                    case "edc": baseline.EdcAmps = value; break;
                    default: return;
                }

                string? directory = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                File.WriteAllText(
                    _filePath,
                    JsonSerializer.Serialize(baseline, AppJsonContext.Default.PowerLimitBaseline));
            }
        }
    }
}
