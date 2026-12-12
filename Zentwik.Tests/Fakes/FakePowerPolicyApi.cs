using System;
using System.Collections.Generic;
using Zentwik.Core.Services;

namespace Zentwik.Tests.Fakes
{
    /// <summary>IPowerPolicyApi 可编程替身：写入后立刻读回，让测试能断言「读到的就是刚写的」。</summary>
    public sealed class FakePowerPolicyApi : IPowerPolicyApi
    {
        /// <summary>「平衡」方案，与真实系统上的默认方案同一个 GUID。</summary>
        public static readonly Guid BalancedScheme = new("381b4222-f694-41f0-9685-ff5bb260df2e");

        /// <summary>当前活动方案。置 null 用来模拟「取不到方案」的降级路径。</summary>
        public Guid? ActiveScheme { get; set; } = BalancedScheme;

        /// <summary>前 N 次 GetActiveScheme 正常返回，之后返回 null，模拟写入成功但重读时方案已失效。</summary>
        public int SchemeAvailableCalls { get; set; } = int.MaxValue;

        /// <summary>方案显示名。置 null 用来模拟「读得到方案、读不到名字」。</summary>
        public string? SchemeName { get; set; } = "平衡";

        /// <summary><see cref="SetActiveScheme"/> 的返回值。false 模拟激活失败。</summary>
        public bool SetActiveSchemeSucceeds { get; set; } = true;

        /// <summary>设置项 GUID → 当前 AC 值。没登记过的项读出来是 0（系统的默认值语义）。</summary>
        public Dictionary<Guid, uint> AcValues { get; } = new();

        /// <summary>设置项 GUID → 当前 DC 值。与 AC 分开存，模拟插电 / 电池两套值不同。</summary>
        public Dictionary<Guid, uint> DcValues { get; } = new();

        /// <summary>本机是否有电池，默认 false；名字不能叫 HasBattery，会与接口方法撞名。</summary>
        public bool HasBatteryHardware { get; set; }

        /// <summary>此刻是否在用交流电。null = 读不到。</summary>
        public bool? OnAcPower { get; set; } = true;

        /// <summary>
        /// 枚举出来的方案列表。默认只有「平衡」。
        /// </summary>
        public List<(Guid Guid, string? Name)> Schemes { get; } =
            new() { (BalancedScheme, "平衡") };

        /// <summary>本机不支持的设置项：读返回 87，写也返回 87。</summary>
        public HashSet<Guid> Unsupported { get; } = new();

        /// <summary><see cref="SetActiveScheme"/> 收到的方案 GUID 序列（一次激活一条）。</summary>
        public List<Guid> CalledGuids { get; } = new();

        /// <summary>成功写入的 (设置项, 值) 序列，用来钉住 C-State 的 1/0 映射。</summary>
        public List<(Guid Setting, uint Value)> Writes { get; } = new();

        /// <summary><see cref="GetActiveScheme"/> 被调用的次数。</summary>
        public int GetSchemeCalls { get; private set; }

        public Guid? GetActiveScheme()
        {
            GetSchemeCalls++;
            return GetSchemeCalls <= SchemeAvailableCalls ? ActiveScheme : null;
        }

        public bool SetActiveScheme(Guid schemeGuid)
        {
            CalledGuids.Add(schemeGuid);
            return SetActiveSchemeSucceeds;
        }

        public (uint Result, uint Value) ReadAcValueIndex(Guid schemeGuid, Guid subgroup, Guid setting)
        {
            if (Unsupported.Contains(setting))
                return (87, 0);

            if (SchemeValues.TryGetValue((schemeGuid, setting), out (uint Ac, uint Dc) scoped))
                return (0, scoped.Ac);

            return (0, AcValues.TryGetValue(setting, out uint value) ? value : 0u);
        }

        public (uint Result, uint Value) ReadDcValueIndex(Guid schemeGuid, Guid subgroup, Guid setting)
        {
            if (Unsupported.Contains(setting))
                return (87, 0);

            if (SchemeValues.TryGetValue((schemeGuid, setting), out (uint Ac, uint Dc) scoped))
                return (0, scoped.Dc);

            return (0, DcValues.TryGetValue(setting, out uint value) ? value : 0u);
        }

        /// <summary>设置项 GUID → 系统默认 AC 值；未登记返回 2，与真实系统同一返回码。</summary>
        public Dictionary<Guid, uint> AcDefaults { get; } = new();

        /// <summary>设置项 GUID → 系统默认 DC 值。</summary>
        public Dictionary<Guid, uint> DcDefaults { get; } = new();

        /// <summary>整份方案是否有系统默认值；false 模拟自定义 / 导入方案。</summary>
        public bool HasSchemeDefaults { get; set; } = true;

        public (uint Result, uint Value) ReadAcDefaultIndex(Guid schemeGuid, Guid subgroup, Guid setting)
            => ReadDefault(setting, dc: false);

        public (uint Result, uint Value) ReadDcDefaultIndex(Guid schemeGuid, Guid subgroup, Guid setting)
            => ReadDefault(setting, dc: true);

        private (uint Result, uint Value) ReadDefault(Guid setting, bool dc)
        {
            if (!HasSchemeDefaults)
                return ((uint)2, 0u);

            if (Unsupported.Contains(setting))
                return (87u, 0u);

            Dictionary<Guid, uint> table = dc ? DcDefaults : AcDefaults;
            return table.TryGetValue(setting, out uint value) ? (0u, value) : (2u, 0u);
        }

        public uint WriteAcValueIndex(Guid schemeGuid, Guid subgroup, Guid setting, uint value)
        {
            if (Unsupported.Contains(setting))
                return 87;

            AcValues[setting] = value;

            (uint Ac, uint Dc) scoped = SchemeValues.TryGetValue((schemeGuid, setting), out (uint Ac, uint Dc) existing)
                ? existing
                : (0u, 0u);

            SchemeValues[(schemeGuid, setting)] = (value, scoped.Dc);

            Writes.Add((setting, value));
            return 0;
        }

        public uint WriteDcValueIndex(Guid schemeGuid, Guid subgroup, Guid setting, uint value)
        {
            if (Unsupported.Contains(setting))
                return 87;

            DcValues[setting] = value;

            (uint Ac, uint Dc) scoped = SchemeValues.TryGetValue((schemeGuid, setting), out (uint Ac, uint Dc) existing)
                ? existing
                : (0u, 0u);

            SchemeValues[(schemeGuid, setting)] = (scoped.Ac, value);

            Writes.Add((setting, value));
            return 0;
        }

        public string? ReadFriendlyName(Guid schemeGuid) => SchemeName;

        public string? ReadSchemeDescription(Guid schemeGuid)
            => Descriptions.TryGetValue(schemeGuid, out string? description) ? description : null;

        public bool WriteSchemeDescription(Guid schemeGuid, string description)
        {
            if (!WriteDescriptionSucceeds)
                return false;

            Descriptions[schemeGuid] = description;
            return true;
        }

        /// <summary>下一次 <see cref="WriteSchemeDescription"/> 是否失败（模拟非提权进程写 HKLM）。</summary>
        public bool WriteDescriptionSucceeds { get; set; } = true;

        public IReadOnlyList<(Guid Guid, string? Name)> EnumerateSchemes() => Schemes;

        /// <summary>子组 GUID → 设置项 GUID，驱动「新建方案搬模板设置」。</summary>
        public Dictionary<Guid, List<Guid>> SettingTree { get; } = new();

        /// <summary>按方案区分的设置树：真实系统里每个方案的设置项各一份，共用全局树会让模板叠加出错。</summary>
        public Dictionary<Guid, Dictionary<Guid, List<Guid>>> SchemeTrees { get; } = new();

        /// <summary>方案专属取值：方案 GUID → 设置项 GUID → (AC, DC)。</summary>
        public Dictionary<(Guid Scheme, Guid Setting), (uint Ac, uint Dc)> SchemeValues { get; } = new();

        /// <summary>方案 GUID → 说明文字。派生不会自动带过来，要 Service 显式搬。</summary>
        public Dictionary<Guid, string> Descriptions { get; } = new();

        public IReadOnlyList<Guid> EnumerateSubgroups(Guid schemeGuid)
        {
            if (SchemeTrees.TryGetValue(schemeGuid, out Dictionary<Guid, List<Guid>>? tree))
                return new List<Guid>(tree.Keys);

            return new List<Guid>(SettingTree.Keys);
        }

        public IReadOnlyList<Guid> EnumerateSettings(Guid schemeGuid, Guid subgroup)
        {
            Dictionary<Guid, List<Guid>> tree = SettingTree;

            if (SchemeTrees.TryGetValue(schemeGuid, out Dictionary<Guid, List<Guid>>? scoped))
                tree = scoped;

            return tree.TryGetValue(subgroup, out List<Guid>? settings)
                ? settings
                : Array.Empty<Guid>();
        }

        public (bool HasBattery, bool? OnAcPower) ReadPowerSupply()
            => (HasBatteryHardware, OnAcPower);

        // ---------------- 方案增删改 ----------------

        private int _duplicateCounter;

        /// <summary>下一次 <see cref="DuplicateScheme"/> 是否失败（模拟模板不存在或系统拒绝）。</summary>
        public bool DuplicateSchemeFails { get; set; }

        /// <summary>模拟「从隐藏模板派生的方案不在枚举里」，只对非平衡源生效。</summary>
        public bool HideDuplicatedScheme { get; set; }

        /// <summary>下一次 <see cref="RenameScheme"/> 是否失败。</summary>
        public bool RenameSchemeSucceeds { get; set; } = true;

        /// <summary>下一次 <see cref="DeleteScheme"/> 是否失败。</summary>
        public bool DeleteSchemeSucceeds { get; set; } = true;

        /// <summary>最近一次派生用的模板 GUID。</summary>
        public Guid LastDuplicateSource { get; private set; }

        /// <summary>最近一次改名的目标 GUID。</summary>
        public Guid LastRenameTarget { get; private set; }

        /// <summary>最近一次删除的目标 GUID。</summary>
        public Guid LastDeleteTarget { get; private set; }

        public Guid? DuplicateScheme(Guid sourceSchemeGuid)
        {
            LastDuplicateSource = sourceSchemeGuid;

            if (DuplicateSchemeFails)
                return null;

            // 这是真实系统的行为（实测：复制「平衡」得到的新方案也叫「平衡」）。
            // 替身不模拟这一点，Service 里「改名失败要回滚」那条分支就测不出来 ——
            // 因为替身一复制就给了个不同的名字，看起来本来就不需要改名。
            string? sourceName = null;
            foreach ((Guid guid, string? name) in Schemes)
            {
                if (guid == sourceSchemeGuid)
                {
                    sourceName = name;
                    break;
                }
            }

            Guid created = new($"00000000-0000-0000-0000-{++_duplicateCounter:D12}");

            if (!HideDuplicatedScheme || sourceSchemeGuid == BalancedScheme)
                Schemes.Add((created, sourceName));

            return created;
        }

        public bool RenameScheme(Guid schemeGuid, string name)
        {
            LastRenameTarget = schemeGuid;

            if (!RenameSchemeSucceeds)
                return false;

            for (int i = 0; i < Schemes.Count; i++)
            {
                if (Schemes[i].Guid == schemeGuid)
                    Schemes[i] = (schemeGuid, name);
            }

            return true;
        }

        public bool DeleteScheme(Guid schemeGuid)
        {
            LastDeleteTarget = schemeGuid;

            if (!DeleteSchemeSucceeds)
                return false;

            Schemes.RemoveAll(s => s.Guid == schemeGuid);
            return true;
        }

        /// <summary>下一次 <see cref="ImportScheme"/> 是否成功。</summary>
        public bool ImportSchemeSucceeds { get; set; } = true;

        /// <summary>最近一次导入的路径。</summary>
        public string? LastImportPath { get; private set; }

        /// <summary>导入出来的方案 GUID；失败时为 <see cref="Guid.Empty"/>。</summary>
        public Guid LastImportedScheme { get; private set; }

        public bool ImportScheme(string powPath)
        {
            LastImportPath = powPath;

            if (!ImportSchemeSucceeds)
                return false;

            // 与真实系统一致：导入品是新 GUID、名字取自文件、设置项照抄「平衡」。
            LastImportedScheme = new Guid($"11111111-0000-0000-0000-{Schemes.Count:D12}");
            Schemes.Add((LastImportedScheme, "导入的方案"));
            return true;
        }
    }
}
