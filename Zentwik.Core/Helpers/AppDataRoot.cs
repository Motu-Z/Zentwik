using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Zentwik.Core.Serialization;

namespace Zentwik.Core.Helpers
{
    /// <summary>配置与日志的落地方式。</summary>
    public enum DataLocationKind
    {
        /// <summary><c>%AppData%\Zentwik</c>。</summary>
        AppData,

        /// <summary>exe 同级的 <c>data</c> 子目录。</summary>
        ProgramDirectory,

        /// <summary>用户指定的目录。</summary>
        Custom,
    }

    /// <summary>
    /// <c>location.json</c> 的落盘形状。
    /// Mode 用字符串：源生成上下文里挂字符串枚举转换器会波及同上下文的其他配置，把老配置的枚举写成字符串。
    /// </summary>
    public sealed class DataLocationRecord
    {
        /// <summary><c>appdata</c> / <c>program</c> / <c>custom</c>。</summary>
        public string Mode { get; set; } = "appdata";

        /// <summary>自定义位置的绝对路径；其余模式为 null，由 exe 位置推导。</summary>
        public string? Root { get; set; }
    }

    /// <summary>数据根目录的唯一解析口。只算路径、只读记录，不建目录、不做迁移。</summary>
    public static class AppDataRoot
    {
        public const string RecordFileName = "location.json";

        /// <summary>便携标记。只作为首次询问的预选提示，不决定落点。</summary>
        public const string PortableMarkerFileName = "portable.marker";

        public const string PortableDataDirectoryName = "data";

        private const string ModeAppData = "appdata";

        private const string ModeProgram = "program";

        private const string ModeCustom = "custom";

        private static readonly object Gate = new();

        private static bool _resolved;

        private static bool _decided;

        private static DataLocationKind _kind = DataLocationKind.AppData;

        private static string _root = string.Empty;

        /// <summary><c>%AppData%</c> 本身，旧版本目录在这一层找。</summary>
        public static string AppDataDirectory =>
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        public static string InstallerRoot => Path.Combine(AppDataDirectory, AppPaths.ProductName);

        /// <summary>用 <c>data</c> 子目录而不是 exe 同级：否则配置会和可执行文件堆在一起。</summary>
        public static string ProgramDirectoryRoot =>
            Path.Combine(AppContext.BaseDirectory, PortableDataDirectoryName);

        /// <summary>程序目录布局的记录就放在 data 里，不往 exe 旁边丢文件。</summary>
        private static string ProgramRecordPath => Path.Combine(ProgramDirectoryRoot, RecordFileName);

        /// <summary>解压包自带的预选提示，同样藏在 data 里，选完即删。</summary>
        private static string ProgramMarkerPath => Path.Combine(ProgramDirectoryRoot, PortableMarkerFileName);

        /// <summary>落点记录与预选提示都算引导文件，判断「目录里有没有数据」时要跳过。</summary>
        public static bool IsBootstrapFile(string fileName) =>
            fileName.Equals(RecordFileName, StringComparison.OrdinalIgnoreCase)
            || fileName.Equals(PortableMarkerFileName, StringComparison.OrdinalIgnoreCase);

        public static bool IsPortable => Kind == DataLocationKind.ProgramDirectory;

        public static DataLocationKind Kind
        {
            get
            {
                EnsureResolved();
                return _kind;
            }
        }

        /// <summary>是否已经问过用户。已有数据也算，升级用户不该被打断。</summary>
        public static bool IsDecided
        {
            get
            {
                EnsureResolved();
                return _decided;
            }
        }

        /// <summary>首次询问的预选项：解压版建议跟程序走。</summary>
        public static DataLocationKind SuggestedKind =>
            File.Exists(ProgramMarkerPath)
                ? DataLocationKind.ProgramDirectory
                : DataLocationKind.AppData;

        public static string Resolve()
        {
            EnsureResolved();
            return _root;
        }

        /// <summary>落盘选择并立即生效。写盘失败不回滚：本次仍按选择走，下次会再问。</summary>
        public static bool Commit(DataLocationKind kind, string? root)
        {
            bool useCustom = kind == DataLocationKind.Custom && !string.IsNullOrWhiteSpace(root);

            DataLocationKind actual = kind switch
            {
                DataLocationKind.ProgramDirectory => DataLocationKind.ProgramDirectory,
                DataLocationKind.Custom => useCustom ? DataLocationKind.Custom : DataLocationKind.AppData,
                _ => DataLocationKind.AppData,
            };

            string resolved = actual switch
            {
                DataLocationKind.ProgramDirectory => ProgramDirectoryRoot,
                DataLocationKind.Custom => root!.Trim(),
                _ => InstallerRoot,
            };

            lock (Gate)
            {
                _resolved = true;
                _decided = true;
                _kind = actual;
                _root = resolved;
            }

            var record = new DataLocationRecord
            {
                Mode = ToMode(actual),
                Root = actual == DataLocationKind.Custom ? resolved : null,
            };

            string exeRecord = ProgramRecordPath;
            string appDataRecord = Path.Combine(InstallerRoot, RecordFileName);

            // 程序目录布局写进 data，整包搬走仍然有效；写不进去就退到 %AppData%。
            string target = actual == DataLocationKind.ProgramDirectory ? exeRecord : appDataRecord;
            bool written = TryWriteRecord(target, record);

            if (!written && actual == DataLocationKind.ProgramDirectory)
            {
                target = appDataRecord;
                written = TryWriteRecord(target, record);
            }

            if (written)
            {
                // 只留一份：程序目录那份优先级最高，留着旧的会永久盖掉这次的选择。
                TryDeleteRecord(string.Equals(target, exeRecord, StringComparison.OrdinalIgnoreCase)
                    ? appDataRecord
                    : exeRecord);

                // 预选提示用完了，别在 data 里留着。
                TryDeleteRecord(ProgramMarkerPath);
            }

            return written;
        }

        /// <summary>目录可用性探测：能建、能写。失败时给出可直接展示的原因。</summary>
        public static bool TryPrepareDirectory(string directory, out string error)
        {
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(directory))
            {
                error = "请先选择一个目录。";
                return false;
            }

            try
            {
                bool existed = Directory.Exists(directory);
                Directory.CreateDirectory(directory);

                // 建得出来不代表写得进去：只读目录、被策略接管的目录在这里露馅。
                string probe = Path.Combine(directory, ".zentwik-write-probe");
                File.WriteAllText(probe, string.Empty);
                File.Delete(probe);

                // 探测顺手建的空目录收回去，免得用户选了别的选项后留下空壳。
                if (!existed)
                {
                    try
                    {
                        Directory.Delete(directory);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }

                return true;
            }
            catch (UnauthorizedAccessException)
            {
                error = "没有写入权限。";
                return false;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
            {
                error = ex.Message;
                return false;
            }
        }

        private static void EnsureResolved()
        {
            lock (Gate)
            {
                if (_resolved)
                {
                    return;
                }

                _resolved = true;

                // data 里的记录优先：解压版整包搬走后，只有这一份还找得到。
                if (TryReadRecord(ProgramRecordPath, out DataLocationKind kind, out string? customRoot))
                {
                    Apply(kind, customRoot);
                    _decided = true;
                    return;
                }

                if (TryReadRecord(Path.Combine(InstallerRoot, RecordFileName), out kind, out customRoot))
                {
                    Apply(kind, customRoot);
                    _decided = true;
                    return;
                }

                // 已有数据就不再问：让他选「程序目录」等于当场把方案搬空。
                if (LegacyDirectoryExists() || InstallerRootHasData())
                {
                    Apply(DataLocationKind.AppData, null);
                    _decided = true;
                    return;
                }

                Apply(DataLocationKind.AppData, null);
                _decided = false;
            }
        }

        private static void Apply(DataLocationKind kind, string? customRoot)
        {
            if (kind == DataLocationKind.Custom && string.IsNullOrWhiteSpace(customRoot))
            {
                kind = DataLocationKind.AppData;
            }

            _kind = kind;
            _root = kind switch
            {
                DataLocationKind.ProgramDirectory => ProgramDirectoryRoot,
                DataLocationKind.Custom => customRoot!.Trim(),
                _ => InstallerRoot,
            };
        }

        private static bool TryReadRecord(string path, out DataLocationKind kind, out string? root)
        {
            kind = DataLocationKind.AppData;
            root = null;

            try
            {
                if (!File.Exists(path))
                {
                    return false;
                }

                DataLocationRecord? record = JsonSerializer.Deserialize(
                    File.ReadAllText(path), AppJsonContext.Default.DataLocationRecord);

                if (record is null)
                {
                    return false;
                }

                kind = ParseMode(record.Mode);
                root = record.Root;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // 记录坏了当作没选过：再问一次，总比写到意想不到的地方强。
                Debug.WriteLine($"读取数据位置记录失败：{ex.Message}");
                return false;
            }
        }

        private static bool TryWriteRecord(string path, DataLocationRecord record)
        {
            try
            {
                string? directory = Path.GetDirectoryName(path);

                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.WriteAllText(
                    path, JsonSerializer.Serialize(record, AppJsonContext.Default.DataLocationRecord));

                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                Debug.WriteLine($"写入数据位置记录失败：{ex.Message}");
                return false;
            }
        }

        /// <summary>安装位置里是否已有真实配置。引导文件不算。</summary>
        private static bool InstallerRootHasData()
        {
            try
            {
                return Directory.Exists(InstallerRoot)
                       && Directory.EnumerateFileSystemEntries(InstallerRoot)
                           .Any(entry => !IsBootstrapFile(Path.GetFileName(entry)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }

        private static void TryDeleteRecord(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"清理旧数据位置记录失败：{ex.Message}");
            }
        }

        private static bool LegacyDirectoryExists()
        {
            try
            {
                foreach (string name in AppPaths.LegacyProductNames)
                {
                    if (Directory.Exists(Path.Combine(AppDataDirectory, name)))
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"探测旧版本目录失败：{ex.Message}");
            }

            return false;
        }

        private static string ToMode(DataLocationKind kind) => kind switch
        {
            DataLocationKind.ProgramDirectory => ModeProgram,
            DataLocationKind.Custom => ModeCustom,
            _ => ModeAppData,
        };

        private static DataLocationKind ParseMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
        {
            ModeProgram => DataLocationKind.ProgramDirectory,
            ModeCustom => DataLocationKind.Custom,
            _ => DataLocationKind.AppData,
        };
    }
}
