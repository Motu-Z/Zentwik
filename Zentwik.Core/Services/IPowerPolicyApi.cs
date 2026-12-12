using System;
using System.Collections.Generic;

namespace Zentwik.Core.Services
{
    /// <summary>电源策略的底层访问通道（Windows <c>powrprof.dll</c> 的薄封装）。而真正碰注册表与 P/Invoke 的部分只有五个调用。</summary>
    public interface IPowerPolicyApi
    {
        /// <summary>
        /// 当前活动电源方案的 GUID。读取失败或指针为空时返回 null。
        /// </summary>
        Guid? GetActiveScheme();

        /// <summary>
        /// 把指定方案设为活动方案。返回是否成功（Win32 结果码为 0）。
        /// </summary>
        bool SetActiveScheme(Guid schemeGuid);

        /// <summary>读取某个设置项的交流电（AC）取值。</summary>
        (uint Result, uint Value) ReadAcValueIndex(Guid schemeGuid, Guid subgroup, Guid setting);

        /// <summary>
        /// 写入某个设置项的交流电（AC）取值。返回 Win32 结果码，0 = 成功。
        /// </summary>
        uint WriteAcValueIndex(Guid schemeGuid, Guid subgroup, Guid setting, uint value);

        /// <summary>
        /// 读取某个设置项的电池（DC）取值。语义与 AC 版相同。
        /// </summary>
        (uint Result, uint Value) ReadDcValueIndex(Guid schemeGuid, Guid subgroup, Guid setting);

        /// <summary>
        /// 写入某个设置项的电池（DC）取值。返回 Win32 结果码，0 = 成功。
        /// </summary>
        uint WriteDcValueIndex(Guid schemeGuid, Guid subgroup, Guid setting, uint value);

        /// <summary>读取某个设置项的交流电（AC）系统默认值（<c>PowerReadACDefaultIndex</c>）。这个失败不是错误，而是「这份方案没有系统默认值」的唯一判据 —— 不要为它另设一份 GUID 白名单。</summary>
        (uint Result, uint Value) ReadAcDefaultIndex(Guid schemeGuid, Guid subgroup, Guid setting);

        /// <summary>读取某个设置项的电池（DC）系统默认值。语义与 AC 版相同。</summary>
        (uint Result, uint Value) ReadDcDefaultIndex(Guid schemeGuid, Guid subgroup, Guid setting);

        /// <summary>
        /// 方案的显示名（如「平衡」「高性能」）。读取失败返回 null。
        /// </summary>
        string? ReadFriendlyName(Guid schemeGuid);

        /// <summary>本机已有的全部电源方案（GUID + 名称）。</summary>
        IReadOnlyList<(Guid Guid, string? Name)> EnumerateSchemes();

        /// <summary>以现有方案为模板复制出一份新方案，返回新方案的 GUID；复制出来的方案**继承源方案的名字**，不改名会出现两张同名卡片 —— 调用方必须紧接着改名。</summary>
        Guid? DuplicateScheme(Guid sourceSchemeGuid);

        /// <summary>
        /// 某个方案下全部设置子组的 GUID。枚举失败返回空集合。
        /// </summary>
        IReadOnlyList<Guid> EnumerateSubgroups(Guid schemeGuid);

        /// <summary>
        /// 某个方案、某个子组下全部设置项的 GUID。枚举失败返回空集合。
        /// </summary>
        IReadOnlyList<Guid> EnumerateSettings(Guid schemeGuid, Guid subgroup);

        /// <summary>改方案显示名。返回是否成功。</summary>
        bool RenameScheme(Guid schemeGuid, string name);

        /// <summary>方案的说明文字（系统控制面板里名字下面那一行）。所以新建时必须连同说明一起搬。</summary>
        string? ReadSchemeDescription(Guid schemeGuid);

        /// <summary>改写方案的说明文字。写的是 HKLM，只有提权进程能成功；</summary>
        bool WriteSchemeDescription(Guid schemeGuid, string description);

        /// <summary>删除方案。返回是否成功。删除活动方案后，系统会自行回落到别的方案 —— 这一点不由我们决定， 删除后必须重新枚举才能知道当前生效的是哪个。</summary>
        bool DeleteScheme(Guid schemeGuid);

        /// <summary>
        /// 从 .pow 文件导入一份方案。系统会分配新 GUID，调用方只能靠导入前后的方案差集认出新方案。
        /// powrprof 没有导入接口，只能调 powercfg，且必须是绝对路径。
        /// </summary>
        bool ImportScheme(string powPath);

        /// <summary>供电事实：本机有没有电池，以及此刻是否在用交流电。</summary>
        (bool HasBattery, bool? OnAcPower) ReadPowerSupply();
    }
}
