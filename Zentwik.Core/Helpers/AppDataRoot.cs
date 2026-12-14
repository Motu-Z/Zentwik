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
        /// <summary>安装版位置：<c>%AppData%\Zentwik</c>。随用户配置目录走，卸载时一并清理。</summary>
        AppData,

        /// <summary>程序目录：exe 同级的 <c>data</c> 子目录。整个文件夹搬走后数据跟着走。</summary>
        ProgramDirectory,

        /// <summary>用户指定的任意目录。</summary>
        Custom,
    }

    /// <summary>
    /// <c>location.json</c> 的落盘形状。
    /// Mode 存字符串而不是枚举：源生成上下文里给单个类型挂字符串枚举转换器会波及同一上下文的其他配置，
    /// 把已有的数字枚举写成字符串，老配置就再也读不回来了。
    /// </summary>
    public sealed class DataLocationRecord
    {
        /// <summary><c>appdata</c> / <c>program</c> / <c>custom</c>。</summary>
        public string Mode { get; set; } = "appdata";

        /// <summary>自定义位置的绝对路径；其余两种模式为 null（由 exe 位置推导）。</summary>
        public string? Root { get; set; }
    }

    /// <summary>
    /// 数据根目录的唯一解析口。
    /// <para>
    /// 三种落点由用户首次启动时选一次，选择结果记在 <c>location.json</c>：程序目录布局记在 exe 同级
    /// （整包搬走仍然有效），其余记在 <c>%AppData%\Zentwik</c>（唯一在任何布局下都读得到的位置）。
    /// </para>
    /// <para>
    /// 这里只算路径、只读记录，不建目录、不做迁移 —— 崩溃上报路径也要用它，
    /// 任何一步抛异常都会让程序在还没起来的时候就死掉。
    /// </para>
    /// </summary>
    public static class AppDataRoot
    {
        /// <summary>选择记录文件名。存在即代表「已经问过用户」。</summary>
        public const string RecordFileName = "location.json";

        /// <summary>便携标记文件名。只作为首次询问的预选提示，本身不再直接决定落点。</summary>
        public const string PortableMarkerFileName = "portable.marker";

        /// <summary>程序目录布局的数据目录名。</summary>
        public const string PortableDataDirectoryName = "data";

        private const string ModeAppData = "appdata";

        private const string ModeProgram = "program";

        private const string ModeCustom = "custom";

        private static readonly object Gate = new();

        private static bool _resolved;

        private static bool _decided;

        private static DataLocationKind _kind = DataLocationKind.AppData;

        private static string _root = string.Empty;

        /// <summary><c>%AppData%</c> 本身。旧版本目录（Zenwik / ZenForge）要在这一层找。</summary>
        public static string AppDataDirectory =>
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        /// <summary>安装版位置：<c>%AppData%\Zentwik</c>。</summary>
        public static string InstallerRoot => Path.Combine(AppDataDirectory, AppPaths.ProductName);

        /// <summary>
        /// 程序目录位置：exe 同级的 <c>data</c> 子目录。
        /// 用子目录而不是 exe 同级本身 —— 否则配置会和可执行文件、依赖库堆在一起。
        /// </summary>
        public static string ProgramDirectoryRoot =>
            Path.Combine(AppContext.BaseDirectory, PortableDataDirectoryName);

        /// <summary>本次启动是否落在程序目录布局。</summary>
        public static bool IsPortable => Kind == DataLocationKind.ProgramDirectory;

        /// <summary>当前落点方式。</summary>
        public static DataLocationKind Kind
        {
            get
            {
                EnsureResolved();
                return _kind;
            }
        }

        /// <summary>
        /// 是否已经问过用户。旧版本目录还在时也算「问过了」——
        /// 用户手里已经有数据，再问一遍只会让他以为数据丢了。
        /// </summary>
        public static bool IsDecided
        {
            get
            {
                EnsureResolved();
                return _decided;
            }
        }

        /// <summary>首次询问的预选项：解压版建议跟程序走，安装版建议留在 <c>%AppData%</c>。</summary>
        public static DataLocationKind SuggestedKind =>
            File.Exists(Path.Combine(AppContext.BaseDirectory, PortableMarkerFileName))
                ? DataLocationKind.ProgramDirectory
                : DataLocationKind.AppData;

        /// <summary>数据根目录。未决定时返回安装版位置，由界面在读写配置之前把选择问出来。</summary>
        public static string Resolve()
        {
            EnsureResolved();
            return _root;
        }

        /// <summary>
        /// 落盘用户的选择并立即生效。
        /// 写盘失败不回滚：本次启动仍按用户的选择走，只是下次启动会再问一遍。
        /// </summary>
        /// <returns>记录是否写成功。</returns>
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

            string exeRecord = Path.Combine(AppContext.BaseDirectory, RecordFileName);
            string appDataRecord = Path.Combine(InstallerRoot, RecordFileName);

            // 程序目录布局优先写 exe 同级：整个文件夹搬走后记录跟着走。
            // 写不进去（解压到了 Program Files 之类）就退到 %AppData%，下次仍能解出同一个根。
            string target = actual == DataLocationKind.ProgramDirectory ? exeRecord : appDataRecord;
            bool written = TryWriteRecord(target, record);

            if (!written && actual == DataLocationKind.ProgramDirectory)
            {
                target = appDataRecord;
                written = TryWriteRecord(target, record);
            }

            if (written)
            {
                // 只留一份记录。exe 同级那条优先级最高，留着旧的会把这次的选择永久盖掉：
                // 先选「程序目录」再改「自定义」，exe 旁边那张 program 卡片会让自定义路径永远读不到。
                TryDeleteRecord(string.Equals(target, exeRecord, StringComparison.OrdinalIgnoreCase)
                    ? appDataRecord
                    : exeRecord);
            }

            return written;
        }

        /// <summary>目录可用性探测：能建、能写。失败时给出可以直接展示给用户的原因。</summary>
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

                // 建得出来不代表写得进去：只读目录、被策略接管的目录都会在这里露馅。
                string probe = Path.Combine(directory, ".zentwik-write-probe");
                File.WriteAllText(probe, string.Empty);
                File.Delete(probe);

                // 探测顺手建出来的空目录要收回去：用户最后选了别的选项时，
                // 不该在程序目录里留下一个空的 data。
                if (!existed)
                {
                    try
                    {
                        Directory.Delete(directory);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // 删不掉就留着：空目录无害。
                    }
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException
                                       or ArgumentException
                                       or NotSupportedException)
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

                // 1. exe 同级的记录。解压版把整包搬走后，只有这一份还找得到。
                if (TryReadRecord(Path.Combine(AppContext.BaseDirectory, RecordFileName),
                        out DataLocationKind kind, out string? customRoot))
                {
                    Apply(kind, customRoot);
                    _decided = true;
                    return;
                }

                // 2. %AppData% 里的记录。自定义位置与安装位置的锚点。
                if (TryReadRecord(Path.Combine(InstallerRoot, RecordFileName),
                        out kind, out customRoot))
                {
                    Apply(kind, customRoot);
                    _decided = true;
                    return;
                }

                // 3. 已经有数据：旧版本目录或现成的 %AppData%\Zentwik。
                //    这些用户不该被问 —— 他手里的方案就在那儿，让他选「程序目录」等于当场把数据搬空。
                //    升级到带询问窗的版本时，这条保证老用户原样继续。
                if (LegacyDirectoryExists() || InstallerRootHasData())
                {
                    Apply(DataLocationKind.AppData, null);
                    _decided = true;
                    return;
                }

                // 4. 没问过。先按安装位置给出默认根，界面负责在读写配置之前把选择问出来。
                Apply(DataLocationKind.AppData, null);
                _decided = false;
            }
        }

        private static void Apply(DataLocationKind kind, string? customRoot)
        {
            if (kind == DataLocationKind.Custom && string.IsNullOrWhiteSpace(customRoot))
            {
                // 记录里写了 custom 却没给路径：当成安装位置，别让根目录变成空串。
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
                // 记录坏了就当作没选过：再问一次总比把配置写到意想不到的地方强。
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

        /// <summary>安装位置里是否已经有真实配置。位置记录本身不算 —— 它只是「问过了」的凭据。</summary>
        private static bool InstallerRootHasData()
        {
            try
            {
                return Directory.Exists(InstallerRoot)
                       && Directory.EnumerateFileSystemEntries(InstallerRoot).Any(entry =>
                           !Path.GetFileName(entry).Equals(RecordFileName, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 探测不了就当有数据：宁可少问一次，也不要把老用户的配置晾在一边。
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
                // 删不掉最多是下次多读一张旧卡片，不值得打断启动。
                Debug.WriteLine($"清理旧数据位置记录失败：{ex.Message}");
            }
        }

        private static bool LegacyDirectoryExists()        {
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
                // 探测不了就当没有：最坏结果是多问一次。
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
