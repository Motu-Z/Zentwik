using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Zentwik.Core.Services
{
    /// <summary>IPowerPolicyApi 的实装：powrprof.dll 薄封装 + 方案说明走注册表；LocalAlloc 的内存必须 LocalFree。</summary>
    public sealed partial class PowerPolicyApi : IPowerPolicyApi
    {
        private const uint ERROR_SUCCESS = 0;

        /// <summary>「缓冲区不够」——<c>PowerReadFriendlyName</c> 用来告知所需长度的返回值。</summary>
        private const uint ERROR_MORE_DATA = 234;

        /// <summary>全部电源方案在注册表里的父键。</summary>
        private const string SchemesKeyPath =
            @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes";

        /// <summary>方案说明文字的值名。</summary>
        private const string DescriptionValueName = "Description";

        /// <inheritdoc />
        public Guid? GetActiveScheme()
        {
            uint result = PowerGetActiveScheme(IntPtr.Zero, out IntPtr buffer);

            // 正常实现里失败时 buffer 为 null，但「返回值与输出参数不自洽」
            // 是 P/Invoke 里最常见的泄漏来源之一（上一次调用的残留、或实现变更）。
            // 这里先判指针再判结果，两条路都不漏。
            if (result != ERROR_SUCCESS || buffer == IntPtr.Zero)
            {
                if (buffer != IntPtr.Zero)
                    LocalFree(buffer);

                return null;
            }

            try
            {
                return Marshal.PtrToStructure<Guid>(buffer);
            }
            finally
            {
                LocalFree(buffer);
            }
        }

        /// <inheritdoc />
        public bool SetActiveScheme(Guid schemeGuid)
        {
            IntPtr scheme = AllocGuid(schemeGuid);

            try
            {
                return PowerSetActiveScheme(IntPtr.Zero, scheme) == ERROR_SUCCESS;
            }
            finally
            {
                Marshal.FreeHGlobal(scheme);
            }
        }

        /// <inheritdoc />
        public (uint Result, uint Value) ReadAcValueIndex(Guid schemeGuid, Guid subgroup, Guid setting)
            => ReadValueIndex(schemeGuid, subgroup, setting, dc: false);

        /// <inheritdoc />
        public (uint Result, uint Value) ReadDcValueIndex(Guid schemeGuid, Guid subgroup, Guid setting)
            => ReadValueIndex(schemeGuid, subgroup, setting, dc: true);

        /// <inheritdoc />
        public uint WriteAcValueIndex(Guid schemeGuid, Guid subgroup, Guid setting, uint value)
            => WriteValueIndex(schemeGuid, subgroup, setting, value, dc: false);

        /// <inheritdoc />
        public uint WriteDcValueIndex(Guid schemeGuid, Guid subgroup, Guid setting, uint value)
            => WriteValueIndex(schemeGuid, subgroup, setting, value, dc: true);

        /// <inheritdoc />
        public (uint Result, uint Value) ReadAcDefaultIndex(Guid schemeGuid, Guid subgroup, Guid setting)
            => ReadDefaultIndex(schemeGuid, subgroup, setting, dc: false);

        /// <inheritdoc />
        public (uint Result, uint Value) ReadDcDefaultIndex(Guid schemeGuid, Guid subgroup, Guid setting)
            => ReadDefaultIndex(schemeGuid, subgroup, setting, dc: true);

        private (uint Result, uint Value) ReadDefaultIndex(
            Guid schemeGuid, Guid subgroup, Guid setting, bool dc)
        {
            IntPtr scheme = IntPtr.Zero;
            IntPtr sub = IntPtr.Zero;
            IntPtr set = IntPtr.Zero;

            try
            {
                scheme = AllocGuid(schemeGuid);
                sub = AllocGuid(subgroup);
                set = AllocGuid(setting);

                uint result;
                uint value;

                if (dc)
                    result = PowerReadDCDefaultIndex(IntPtr.Zero, scheme, sub, set, out value);
                else
                    result = PowerReadACDefaultIndex(IntPtr.Zero, scheme, sub, set, out value);

                return (result, result == ERROR_SUCCESS ? value : 0u);
            }
            finally
            {
                FreeGuid(scheme);
                FreeGuid(sub);
                FreeGuid(set);
            }
        }

        private (uint Result, uint Value) ReadValueIndex(
            Guid schemeGuid, Guid subgroup, Guid setting, bool dc)
        {
            IntPtr scheme = IntPtr.Zero;
            IntPtr sub = IntPtr.Zero;
            IntPtr set = IntPtr.Zero;

            try
            {
                scheme = AllocGuid(schemeGuid);
                sub = AllocGuid(subgroup);
                set = AllocGuid(setting);

                uint result;
                uint value;

                if (dc)
                    result = PowerReadDCValueIndex(IntPtr.Zero, scheme, sub, set, out value);
                else
                    result = PowerReadACValueIndex(IntPtr.Zero, scheme, sub, set, out value);

                // 失败时 out 参数是封送层填的 0，不是系统里的真实值。
                // 原样返回它会让调用方在忘了判 Result 时读到「EPP = 0」这种看似合法的假数据，
                // 所以失败一律归零，让「没读到」在数值上也留不下痕迹。
                return (result, result == ERROR_SUCCESS ? value : 0u);
            }
            finally
            {
                FreeGuid(scheme);
                FreeGuid(sub);
                FreeGuid(set);
            }
        }

        private uint WriteValueIndex(
            Guid schemeGuid, Guid subgroup, Guid setting, uint value, bool dc)
        {
            IntPtr scheme = IntPtr.Zero;
            IntPtr sub = IntPtr.Zero;
            IntPtr set = IntPtr.Zero;

            try
            {
                scheme = AllocGuid(schemeGuid);
                sub = AllocGuid(subgroup);
                set = AllocGuid(setting);

                return dc
                    ? PowerWriteDCValueIndex(IntPtr.Zero, scheme, sub, set, value)
                    : PowerWriteACValueIndex(IntPtr.Zero, scheme, sub, set, value);
            }
            finally
            {
                FreeGuid(scheme);
                FreeGuid(sub);
                FreeGuid(set);
            }
        }

        /// <inheritdoc />
        public IReadOnlyList<Guid> EnumerateSubgroups(Guid schemeGuid)
            => EnumerateGuids(schemeGuid, null, AccessSubgroup);

        /// <inheritdoc />
        public IReadOnlyList<Guid> EnumerateSettings(Guid schemeGuid, Guid subgroup)
            => EnumerateGuids(schemeGuid, subgroup, AccessIndividualSetting);

        /// <summary>枚举某个方案下的一层 GUID（子组或设置项）。</summary>
        private static IReadOnlyList<Guid> EnumerateGuids(Guid schemeGuid, Guid? subgroup, uint accessFlags)
        {
            List<Guid> result = new();
            IntPtr scheme = IntPtr.Zero;
            IntPtr sub = IntPtr.Zero;

            try
            {
                scheme = AllocGuid(schemeGuid);
                if (subgroup.HasValue)
                    sub = AllocGuid(subgroup.Value);

                for (uint index = 0; index < MaxSchemeCount; index++)
                {
                    uint size = (uint)Marshal.SizeOf<Guid>();
                    IntPtr buffer = Marshal.AllocHGlobal((int)size);

                    try
                    {
                        uint code = PowerEnumerate(
                            IntPtr.Zero, scheme, sub, accessFlags, index, buffer, ref size);

                        if (code != ERROR_SUCCESS)
                            break;

                        Guid guid = Marshal.PtrToStructure<Guid>(buffer);

                        if (guid != Guid.Empty)
                            result.Add(guid);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }
                }
            }
            finally
            {
                FreeGuid(sub);
                FreeGuid(scheme);
            }

            return result;
        }

        /// <inheritdoc />
        public string? ReadFriendlyName(Guid schemeGuid)
        {
            IntPtr scheme = AllocGuid(schemeGuid);
            IntPtr buffer = IntPtr.Zero;

            try
            {
                // 第一次：缓冲区传空，只问长度。
                // 文档口径是「返回 ERROR_SUCCESS 并把所需长度写进 size」，
                // 但实测部分系统返回 ERROR_MORE_DATA —— 两个都当成功处理。
                uint size = 0;
                uint result = PowerReadFriendlyName(
                    IntPtr.Zero, scheme, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);

                if ((result != ERROR_SUCCESS && result != ERROR_MORE_DATA) || size == 0)
                    return null;

                buffer = Marshal.AllocHGlobal((int)size);

                result = PowerReadFriendlyName(
                    IntPtr.Zero, scheme, IntPtr.Zero, IntPtr.Zero, buffer, ref size);

                if (result != ERROR_SUCCESS)
                    return null;

                return ParseFriendlyName(buffer, size);
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(buffer);

                Marshal.FreeHGlobal(scheme);
            }
        }

        /// <inheritdoc />
        public Guid? DuplicateScheme(Guid sourceSchemeGuid)
        {
            IntPtr source = AllocGuid(sourceSchemeGuid);

            try
            {
                uint result = PowerDuplicateScheme(IntPtr.Zero, source, out IntPtr created);

                if (result != ERROR_SUCCESS || created == IntPtr.Zero)
                {
                    if (created != IntPtr.Zero)
                        LocalFree(created);

                    return null;
                }

                try
                {
                    return Marshal.PtrToStructure<Guid>(created);
                }
                finally
                {
                    LocalFree(created);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(source);
            }
        }

        /// <inheritdoc />
        public bool RenameScheme(Guid schemeGuid, string name)
        {
            ArgumentNullException.ThrowIfNull(name);

            IntPtr scheme = AllocGuid(schemeGuid);
            IntPtr buffer = IntPtr.Zero;

            try
            {
                // 长度按字节计，且必须把结尾符算进去：API 不做截断，
                // 少 2 字节会让名字丢掉最后一个字符，而返回值仍然是 0。
                int bytes = Encoding.Unicode.GetByteCount(name) + sizeof(char);
                byte[] encoded = Encoding.Unicode.GetBytes(name + '\0');

                buffer = Marshal.AllocHGlobal(bytes);
                Marshal.Copy(encoded, 0, buffer, bytes);

                return PowerWriteFriendlyName(
                    IntPtr.Zero, scheme, IntPtr.Zero, IntPtr.Zero, buffer, (uint)bytes) == ERROR_SUCCESS;
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(buffer);

                Marshal.FreeHGlobal(scheme);
            }
        }

        /// <inheritdoc />
        public string? ReadSchemeDescription(Guid schemeGuid)
        {
            try
            {
                using RegistryKey? baseKey = RegistryKey.OpenBaseKey(
                    RegistryHive.LocalMachine, RegistryView.Registry64);

                using RegistryKey? key = baseKey?.OpenSubKey(
                    $@"{SchemesKeyPath}\{schemeGuid:D}");

                return key?.GetValue(DescriptionValueName) as string;
            }
            catch (Exception)
            {
                // 读不到说明不该让新建失败：说明只是控制面板里的一行字。
                return null;
            }
        }

        /// <summary><inheritdoc /> 走 <c>PowerWriteDescription</c> 而不是直接写注册表：这些键的 ACL 只给了 Administrators 读权限（全权在 SYSTEM 手上），提权进程直接 SetValue 会静默失败；</summary>
        public bool WriteSchemeDescription(Guid schemeGuid, string description)
        {
            ArgumentNullException.ThrowIfNull(description);

            IntPtr scheme = AllocGuid(schemeGuid);
            IntPtr buffer = IntPtr.Zero;

            try
            {
                int bytes = Encoding.Unicode.GetByteCount(description) + sizeof(char);
                byte[] encoded = Encoding.Unicode.GetBytes(description + '\0');

                buffer = Marshal.AllocHGlobal(bytes);
                Marshal.Copy(encoded, 0, buffer, bytes);

                return PowerWriteDescription(
                    IntPtr.Zero, scheme, IntPtr.Zero, IntPtr.Zero, buffer, (uint)bytes) == ERROR_SUCCESS;
            }
            catch (Exception)
            {
                // 旧系统上若没导出这个入口，说明文字保持派生源的那份即可。
                return false;
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(buffer);

                Marshal.FreeHGlobal(scheme);
            }
        }

        /// <inheritdoc />
        public bool DeleteScheme(Guid schemeGuid)
        {
            IntPtr scheme = AllocGuid(schemeGuid);

            try
            {
                return PowerDeleteScheme(IntPtr.Zero, scheme) == ERROR_SUCCESS;
            }
            finally
            {
                Marshal.FreeHGlobal(scheme);
            }
        }

        /// <inheritdoc />
        /// <remarks>powrprof 没有导入接口，只能调 powercfg；它只认绝对路径，相对路径返回 0x3。</remarks>
        public bool ImportScheme(string powPath)
        {
            if (string.IsNullOrWhiteSpace(powPath))
                return false;

            string absolute;
            try
            {
                absolute = System.IO.Path.GetFullPath(powPath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.IO.PathTooLongException)
            {
                return false;
            }

            if (!System.IO.File.Exists(absolute))
                return false;

            ProcessStartInfo startInfo = new("powercfg.exe", $"-import \"{absolute}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using Process? process = Process.Start(startInfo);
            if (process is null)
                return false;

            if (!process.WaitForExit(20000))
            {
                try
                {
                    process.Kill();
                }
                catch (Exception)
                {
                    // 进程已退出或无权结束；等待超时本身已经说明导入失败。
                }

                return false;
            }

            return process.ExitCode == 0;
        }

        /// <summary>把 <c>PowerReadFriendlyName</c> 写出的 UTF-16 缓冲区解析成字符串。</summary>
        internal static string? ParseFriendlyName(IntPtr buffer, uint byteCount)
        {
            if (buffer == IntPtr.Zero || byteCount < sizeof(char))
                return null;

            int chars = (int)(byteCount / sizeof(char));
            string raw = Marshal.PtrToStringUni(buffer, chars) ?? string.Empty;

            // 带长度参数的重载是「复制指定个数的字符」，不会在零结尾处停下 ——
            // 而 API 写出的长度是**含**结尾符的。不截断的话，方案名会带上一个
            // 看不见的 U+0000：界面上看不出异常，但它与任何字面量都不相等，
            // 表现为「明明显示的是平衡，却匹配不上」。
            int end = raw.IndexOf('\0');
            if (end >= 0)
                raw = raw[..end];

            // 全是空白等同于没名字：界面上显示一串空格比显示「未知」更糟。
            return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
        }

        /// <inheritdoc />
        public IReadOnlyList<(Guid Guid, string? Name)> EnumerateSchemes()
        {
            List<(Guid Guid, string? Name)> schemes = new();
            HashSet<Guid> seen = new();

            // Index 从 0 递增到系统返回 ERROR_NO_MORE_ITEMS 为止。
            // 上限 256 是防御：某些第三方电源管理软件会让索引永不终止，
            // 无限循环会把 Worker 的一次普通查询变成卡死。
            for (uint index = 0; index < MaxSchemeCount; index++)
            {
                uint size = (uint)Marshal.SizeOf<Guid>();
                IntPtr buffer = Marshal.AllocHGlobal((int)size);

                try
                {
                    uint result = PowerEnumerate(
                        IntPtr.Zero,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        AccessScheme,
                        index,
                        buffer,
                        ref size);

                    if (result != ERROR_SUCCESS)
                        break;

                    Guid guid = Marshal.PtrToStructure<Guid>(buffer);

                    if (guid == Guid.Empty || !seen.Add(guid))
                        continue;

                    schemes.Add((guid, ReadFriendlyName(guid)));
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            return schemes;
        }

        /// <inheritdoc />
        public (bool HasBattery, bool? OnAcPower) ReadPowerSupply()
        {
            if (!GetSystemPowerStatus(out SYSTEM_POWER_STATUS status))
                return (false, null);

            // 255（未知）按「没有电池」处理：这一位读不准时，界面上多出一个
            // 改不动的电池策略比少一个更糟。台式机上这个值通常是 128（无电池）。
            bool hasBattery = status.BatteryFlag is not (BatteryFlagNoBattery or BatteryFlagUnknown);

            // ACLineStatus：0 = 用电池，1 = 交流电，255 = 未知。
            bool? onAc = status.ACLineStatus switch
            {
                AcLineOffline => false,
                AcLineOnline => true,
                _ => null,
            };

            return (hasBattery, onAc);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte Reserved1;
            public uint BatteryLifeTime;
            public uint BatteryFullLifeTime;
        }

        /// <summary>释放 <see cref="AllocGuid"/> 分配的非托管 GUID 缓冲。</summary>
        private static void FreeGuid(IntPtr value)
        {
            if (value != IntPtr.Zero)
                Marshal.FreeHGlobal(value);
        }

        /// <summary>把 <see cref="Guid"/> 复制到非托管堆，返回其地址；调用方负责释放。</summary>
        private static IntPtr AllocGuid(Guid value)
        {
            IntPtr buffer = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
            Marshal.StructureToPtr(value, buffer, fDeleteOld: false);
            return buffer;
        }

        // ---------------- P/Invoke ----------------

        /// <summary><see cref="PowerEnumerate"/> 的 <c>AccessFlags</c>：枚举方案本身。</summary>
        private const uint AccessScheme = 16;

        /// <summary>枚举方案下的设置子组。</summary>
        private const uint AccessSubgroup = 17;

        /// <summary>枚举子组下的设置项。</summary>
        private const uint AccessIndividualSetting = 18;

        private const int MaxSchemeCount = 256;

        private const byte BatteryFlagNoBattery = 128;
        private const byte BatteryFlagUnknown = 255;

        private const byte AcLineOffline = 0;
        private const byte AcLineOnline = 1;

        /// <summary>
        /// 取当前活动电源方案的 GUID。成功时由系统用 <c>LocalAlloc</c> 分配，调用方必须 <c>LocalFree</c>。
        /// </summary>
        [LibraryImport("powrprof.dll")]
        private static partial uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

        /// <summary>把指定方案设为活动方案。改过的设置项要重新激活一次才生效。</summary>
        [LibraryImport("powrprof.dll")]
        private static partial uint PowerSetActiveScheme(IntPtr userRootPowerKey, IntPtr schemeGuid);

        /// <summary>读某个设置项的交流电（AC）取值。</summary>
        [LibraryImport("powrprof.dll")]
        private static partial uint PowerReadACValueIndex(
            IntPtr rootPowerKey,
            IntPtr schemeGuid,
            IntPtr subGroupOfPowerSettingsGuid,
            IntPtr powerSettingGuid,
            out uint acValueIndex);

        /// <summary>写某个设置项的交流电（AC）取值。只改方案里的值，不触发激活。</summary>
        [LibraryImport("powrprof.dll")]
        private static partial uint PowerWriteACValueIndex(
            IntPtr rootPowerKey,
            IntPtr schemeGuid,
            IntPtr subGroupOfPowerSettingsGuid,
            IntPtr powerSettingGuid,
            uint acValueIndex);

        /// <summary>读某个设置项的电池（DC）取值。</summary>
        [LibraryImport("powrprof.dll")]
        private static partial uint PowerReadDCValueIndex(
            IntPtr rootPowerKey,
            IntPtr schemeGuid,
            IntPtr subGroupOfPowerSettingsGuid,
            IntPtr powerSettingGuid,
            out uint dcValueIndex);

        /// <summary>写某个设置项的电池（DC）取值。只改方案里的值，不触发激活。</summary>
        [LibraryImport("powrprof.dll")]
        private static partial uint PowerWriteDCValueIndex(
            IntPtr rootPowerKey,
            IntPtr schemeGuid,
            IntPtr subGroupOfPowerSettingsGuid,
            IntPtr powerSettingGuid,
            uint dcValueIndex);

        /// <summary>读某个设置项的系统默认 AC 值。只对内置方案有效，自定义方案返回 2。</summary>
        [LibraryImport("powrprof.dll")]
        private static partial uint PowerReadACDefaultIndex(
            IntPtr rootPowerKey,
            IntPtr schemePersonalityGuid,
            IntPtr subGroupOfPowerSettingsGuid,
            IntPtr powerSettingGuid,
            out uint acDefaultIndex);

        /// <summary>读某个设置项的系统默认 DC 值。</summary>
        [LibraryImport("powrprof.dll")]
        private static partial uint PowerReadDCDefaultIndex(
            IntPtr rootPowerKey,
            IntPtr schemePersonalityGuid,
            IntPtr subGroupOfPowerSettingsGuid,
            IntPtr powerSettingGuid,
            out uint dcDefaultIndex);

        /// <summary>按索引枚举电源数据。</summary>
        [LibraryImport("powrprof.dll")]
        private static partial uint PowerEnumerate(
            IntPtr rootPowerKey,
            IntPtr schemeGuid,
            IntPtr subGroupOfPowerSettingsGuid,
            uint accessFlags,
            uint index,
            IntPtr buffer,
            ref uint bufferSize);

        /// <summary>
        /// 以现有方案为模板复制出新方案。成功时用 <c>LocalAlloc</c> 分配新 GUID，调用方必须 <c>LocalFree</c>。
        /// </summary>
        [LibraryImport("powrprof.dll")]
        private static partial uint PowerDuplicateScheme(
            IntPtr rootPowerKey,
            IntPtr sourceSchemeGuid,
            out IntPtr destinationSchemeGuid);

        /// <summary>写方案 / 设置项的显示名。</summary>
        [LibraryImport("powrprof.dll")]
        private static partial uint PowerWriteFriendlyName(
            IntPtr rootPowerKey,
            IntPtr schemeGuid,
            IntPtr subGroupOfPowerSettingsGuid,
            IntPtr powerSettingGuid,
            IntPtr buffer,
            uint bufferSize);

        /// <summary>写方案 / 设置项的说明文字。缓冲区是 UTF-16 字节流，长度按字节计。</summary>
        [LibraryImport("powrprof.dll")]
        private static partial uint PowerWriteDescription(
            IntPtr rootPowerKey,
            IntPtr schemeGuid,
            IntPtr subGroupOfPowerSettingsGuid,
            IntPtr powerSettingGuid,
            IntPtr buffer,
            uint bufferSize);

        /// <summary>删除方案。</summary>
        [LibraryImport("powrprof.dll")]
        private static partial uint PowerDeleteScheme(IntPtr rootPowerKey, IntPtr schemeGuid);

        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

        /// <summary>
        /// 读方案 / 设置项的显示名。子组与设置项都传 null 时读的是方案名。
        /// 缓冲区是 UTF-16 字节流，长度由 <paramref name="bufferSize"/> 进出。
        /// </summary>
        [LibraryImport("powrprof.dll", EntryPoint = "PowerReadFriendlyName")]
        private static partial uint PowerReadFriendlyName(
            IntPtr rootPowerKey,
            IntPtr schemeGuid,
            IntPtr subGroupOfPowerSettingsGuid,
            IntPtr powerSettingGuid,
            IntPtr buffer,
            ref uint bufferSize);

        /// <summary>释放系统分配的内存（与 <c>LocalAlloc</c> 配对）。</summary>
        [LibraryImport("kernel32.dll")]
        private static partial IntPtr LocalFree(IntPtr memory);
    }
}
