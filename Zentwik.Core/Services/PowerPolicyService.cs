using System;
using System.Collections.Generic;

namespace Zentwik.Core.Services
{
    /// <summary>电源策略的读写服务：范围校验、错误聚合、快照组装；碰系统只经 IPowerPolicyApi。</summary>
    public sealed class PowerPolicyService
    {
        // ---------------- 设置项 GUID ----------------
        // 这些不是随手抄来的常量：已在本机注册表
        // HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings 下逐项核对过
        // （子组目录 → 设置项目录 → FriendlyName）。
        //
        // 注册表里那份清单只包含「本机暴露的」设置项，而且每台机器不一样。
        // 按名字模糊匹配会在中英文系统、不同主板 BIOS 上匹到不同的项 ——
        // 一个「最大处理器状态」被读成「最小处理器状态」的 bug，从功耗上看不出来。
        // GUID 是稳定的契约，名字只是给人看的。

        public static readonly Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");

        /// <summary>「PCI Express」子组。</summary>
        public static readonly Guid SubPciExpress = new("501a4d13-42af-4429-9fd1-a8218c268e20");

        /// <summary>EPP：Processor energy performance preference policy，0-100。</summary>
        public static readonly Guid SettingEpp = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");

        /// <summary>Processor performance boost mode，0-4。</summary>
        public static readonly Guid SettingBoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");

        /// <summary>Maximum processor state，0-100（本工具只开放 50-100）。</summary>
        public static readonly Guid SettingMaxProcessorState = new("bc5038f7-23e0-4960-96da-33abaf5935ec");

        /// <summary>Minimum processor state，0-100。</summary>
        public static readonly Guid SettingMinProcessorState = new("893dee8e-2bef-41e0-89c6-b55d0929964c");

        /// <summary>System cooling policy：0 = 被动，1 = 主动。</summary>
        public static readonly Guid SettingCoolingPolicy = new("94d3a615-a899-4ac5-ae2b-e4d8f634367f");

        /// <summary>Processor performance core parking min cores（CPMINCORES），0-100。</summary>
        public static readonly Guid SettingCoreParkingMin = new("0cc5b647-c1df-4637-891a-dec35c318583");

        /// <summary>Processor idle disable：1 = 禁用空闲（关 C-State），0 = 允许空闲。</summary>
        public static readonly Guid SettingIdleDisable = new("5d76a2ca-e8c0-402f-a133-2158492d58ad");

        /// <summary>Link State Power Management（ASPM），0-2。</summary>
        public static readonly Guid SettingAspm = new("ee12f906-d277-404b-b6da-e5fa1a576df5");

        // ---------------- 固定文案 ----------------
        // 三句话分属三个不同的失败点，措辞刻意不同：
        //   · 读不到活动方案 → 说明「拿不到对象」，五项都无从谈起；
        //   · 写不进去       → 说明「拿不到对象」，但这次是写操作；
        //   · 激活失败       → 说明「值已经写进去了，但没生效」，用户该做的是重启而不是重试。

        /// <summary>读 / 写时取不到活动方案。</summary>
        public const string NoActiveSchemeMessage = "无法读取当前电源方案";

        /// <summary>快照降级时每项携带的原因。</summary>
        public const string NoActiveSchemeForSnapshotMessage = "无法获取当前电源方案";

        /// <summary>值已写入但重新激活失败。</summary>
        public const string ActivateFailedMessage = "激活失败，请重启系统后生效";

        /// <summary><c>apply-power-policy</c> 收到一份什么都没填的请求。</summary>
        public const string EmptyPayloadMessage = "没有要修改的字段";

        /// <summary>切换方案时给了空 GUID。</summary>
        public const string EmptySchemeIdMessage = "方案 Id 为空";

        /// <summary>要切换的方案不在本机方案列表里。</summary>
        public const string SchemeNotFoundMessage = "方案不存在";

        /// <summary>方案名为空。</summary>
        public const string EmptySchemeNameMessage = "方案名不能为空";

        /// <summary>方案名超长。</summary>
        public const string SchemeNameTooLongMessage = "方案名不能超过 24 个字符";

        /// <summary>本机已有同名方案。</summary>
        public const string SchemeNameExistsMessage = "已存在同名方案";

        /// <summary>复制方案本身失败。</summary>
        public const string CreateSchemeFailedMessage = "无法创建电源方案";

        /// <summary>复制成功但改名失败（此时新建的那份已被回滚删除）。</summary>
        public const string RenameSchemeFailedMessage = "方案改名失败";

        /// <summary>删除方案的 Win32 调用失败。</summary>
        public const string DeleteSchemeFailedMessage = "删除方案失败";

        /// <summary>试图删除 Windows 内置方案。</summary>
        public const string BuiltInSchemeProtectedMessage = "内置方案不能删除";

        /// <summary>派生用的模板既不是内置预设、也不在本机方案列表里。</summary>
        public const string TemplateNotFoundMessage = "模板方案不存在";

        /// <summary>该方案没有系统默认值（自定义 / 导入方案）。</summary>
        public const string NoSchemeDefaultsMessage = "该方案没有系统默认值";

        /// <summary>导入时没给路径。</summary>
        public const string ImportPathEmptyMessage = "没有指定 .pow 文件";

        /// <summary>powercfg 导入失败。</summary>
        public const string ImportFailedMessage = "导入 .pow 失败，请确认文件有效且以管理员身份运行";

        /// <summary>命令成功但方案列表没多出新方案。</summary>
        public const string ImportNoNewSchemeMessage = "导入命令返回成功，但系统里没有多出方案";

        /// <summary>基线里出现了本工具不管理的设置项。</summary>
        public const string UnsupportedBaselineSettingMessage = "基线里有不支持的设置项";

        /// <summary>方案名长度上限。</summary>
        public const int MaxSchemeNameLength = 24;

        // ---------------- 参数名（只给错误文案用） ----------------
        // 它们只出现在 IPC 的 Message 与错误日志里，供开发者与排障时定位。
        // 面向普通用户的界面**必须**另写通俗解释（副标题 / Tooltip），
        // 不得把「ASPM」「EPP」这类裸术语直接摆在界面上 —— 详见契约文档末尾的备注。
        //
        // 中文名单独出现时无法与 `powercfg /q` 的输出、以及各种主板文档对上；
        // 括号里的缩写是这些项在系统与硬件资料里的唯一通用标识。

        /// <summary>EPP 的参数名。</summary>
        public const string LabelEpp = "能效偏好（EPP）";

        /// <summary>Boost 的参数名。</summary>
        public const string LabelBoostMode = "升频模式（Boost）";

        /// <summary>最大处理器状态的参数名。</summary>
        public const string LabelMaxProcessorState = "最大处理器状态";

        /// <summary>最小处理器状态的参数名。</summary>
        public const string LabelMinProcessorState = "最小处理器状态";

        /// <summary>系统散热方式的参数名。</summary>
        public const string LabelCoolingPolicy = "系统散热方式";

        /// <summary>核心停泊的参数名。</summary>
        public const string LabelCoreParkingMin = "核心停泊最小核心数（CPMINCORES）";

        /// <summary>C-State 总开关的参数名。</summary>
        public const string LabelIdleDisable = "空闲禁用（C-State）";

        /// <summary>ASPM 的参数名。</summary>
        public const string LabelAspm = "ASPM";

        /// <summary>
        /// 可恢复默认值的设置项：八项，AC / DC 各一份。与界面能改的范围一致。
        /// </summary>
        private static readonly (Guid Subgroup, Guid Setting, string Label)[] RestorableSettings =
        {
            (SubProcessor, SettingEpp, LabelEpp),
            (SubProcessor, SettingBoostMode, LabelBoostMode),
            (SubProcessor, SettingMaxProcessorState, LabelMaxProcessorState),
            (SubProcessor, SettingMinProcessorState, LabelMinProcessorState),
            (SubProcessor, SettingCoolingPolicy, LabelCoolingPolicy),
            (SubProcessor, SettingCoreParkingMin, LabelCoreParkingMin),
            (SubProcessor, SettingIdleDisable, LabelIdleDisable),
            (SubPciExpress, SettingAspm, LabelAspm),
        };

        private readonly IPowerPolicyApi _api;

        private readonly PowerSchemeBaselineStore? _baselines;

        public PowerPolicyService(IPowerPolicyApi api, PowerSchemeBaselineStore? baselines = null)
        {
            ArgumentNullException.ThrowIfNull(api);
            _api = api;
            _baselines = baselines;
        }

        // ==================== 读 ====================

        /// <summary>读一份完整快照。</summary>
        public PowerPolicySnapshot ReadSnapshot()
        {
            Guid? active = _api.GetActiveScheme();
            if (active is null)
                return PowerPolicySnapshot.Unavailable(NoActiveSchemeForSnapshotMessage);

            return ReadSnapshot(active.Value);
        }

        /// <summary>读指定方案的完整快照。</summary>
        public PowerPolicySnapshot ReadSnapshot(Guid scheme)
        {
            if (scheme == Guid.Empty)
                return PowerPolicySnapshot.Unavailable(NoActiveSchemeForSnapshotMessage);

            string? name = _api.ReadFriendlyName(scheme);
            (bool hasBattery, bool? onAc) = _api.ReadPowerSupply();

            PowerPolicySnapshot snapshot = new()
            {
                ActiveSchemeGuid = scheme,
                ActiveSchemeName = string.IsNullOrWhiteSpace(name)
                    ? PowerPolicySnapshot.UnknownSchemeName
                    : name!,
                HasBattery = hasBattery,
                OnAcPower = onAc,
            };

            (snapshot.EppSupported, snapshot.Epp, snapshot.EppError) =
                ReadIndex(scheme, SubProcessor, SettingEpp, dc: false, LabelEpp);

            (snapshot.BoostModeSupported, snapshot.BoostMode, snapshot.BoostModeError) =
                ReadIndex(scheme, SubProcessor, SettingBoostMode, dc: false, LabelBoostMode);

            (snapshot.MaxProcessorStateSupported, snapshot.MaxProcessorState, snapshot.MaxProcessorStateError) =
                ReadIndex(scheme, SubProcessor, SettingMaxProcessorState, dc: false, LabelMaxProcessorState);

            (snapshot.MinProcessorStateSupported, snapshot.MinProcessorState, snapshot.MinProcessorStateError) =
                ReadIndex(scheme, SubProcessor, SettingMinProcessorState, dc: false, LabelMinProcessorState);

            (snapshot.CoolingPolicySupported, snapshot.CoolingPolicy, snapshot.CoolingPolicyError) =
                ReadIndex(scheme, SubProcessor, SettingCoolingPolicy, dc: false, LabelCoolingPolicy);

            (snapshot.CoreParkingMinSupported, snapshot.CoreParkingMin, snapshot.CoreParkingMinError) =
                ReadIndex(scheme, SubProcessor, SettingCoreParkingMin, dc: false, LabelCoreParkingMin);

            (snapshot.AspmSupported, snapshot.Aspm, snapshot.AspmError) =
                ReadIndex(scheme, SubPciExpress, SettingAspm, dc: false, LabelAspm);

            ReadIdleDisable(scheme, dc: false, out bool acIdleSupported, out bool? acIdle, out string? acIdleError);
            snapshot.IdleDisableSupported = acIdleSupported;
            snapshot.IdleDisable = acIdle;
            snapshot.IdleDisableError = acIdleError;

            if (!snapshot.HasBattery)
                return snapshot;

            (snapshot.DcEppSupported, snapshot.DcEpp, snapshot.DcEppError) =
                ReadIndex(scheme, SubProcessor, SettingEpp, dc: true, LabelEpp);

            (snapshot.DcBoostModeSupported, snapshot.DcBoostMode, snapshot.DcBoostModeError) =
                ReadIndex(scheme, SubProcessor, SettingBoostMode, dc: true, LabelBoostMode);

            (snapshot.DcMaxProcessorStateSupported, snapshot.DcMaxProcessorState, snapshot.DcMaxProcessorStateError) =
                ReadIndex(scheme, SubProcessor, SettingMaxProcessorState, dc: true, LabelMaxProcessorState);

            (snapshot.DcMinProcessorStateSupported, snapshot.DcMinProcessorState, snapshot.DcMinProcessorStateError) =
                ReadIndex(scheme, SubProcessor, SettingMinProcessorState, dc: true, LabelMinProcessorState);

            (snapshot.DcCoolingPolicySupported, snapshot.DcCoolingPolicy, snapshot.DcCoolingPolicyError) =
                ReadIndex(scheme, SubProcessor, SettingCoolingPolicy, dc: true, LabelCoolingPolicy);

            (snapshot.DcCoreParkingMinSupported, snapshot.DcCoreParkingMin, snapshot.DcCoreParkingMinError) =
                ReadIndex(scheme, SubProcessor, SettingCoreParkingMin, dc: true, LabelCoreParkingMin);

            (snapshot.DcAspmSupported, snapshot.DcAspm, snapshot.DcAspmError) =
                ReadIndex(scheme, SubPciExpress, SettingAspm, dc: true, LabelAspm);

            ReadIdleDisable(scheme, dc: true, out bool dcIdleSupported, out bool? dcIdle, out string? dcIdleError);
            snapshot.DcIdleDisableSupported = dcIdleSupported;
            snapshot.DcIdleDisable = dcIdle;
            snapshot.DcIdleDisableError = dcIdleError;

            return snapshot;
        }

        /// <summary>
        /// 读一项，把「支持与否」与「错误原因」一起回出去。
        /// </summary>
        private (bool Supported, int? Value, string? Error) ReadIndex(
            Guid scheme, Guid subgroup, Guid setting, bool dc, string label)
        {
            (uint result, uint value) = dc
                ? _api.ReadDcValueIndex(scheme, subgroup, setting)
                : _api.ReadAcValueIndex(scheme, subgroup, setting);

            return result == 0
                ? (true, (int)value, null)
                : (false, null, DescribeReadFailure(label, result));
        }

        /// <summary>C-State 是唯一以布尔表达的设置项，单独走一条。非 0 一律当「已禁用」：这一项只有 0 / 1 两个合法值，出现别的值说明读到的不是我们要的东西，但把它当「允许空闲」 会掩盖问题，当「已禁用」至少与「非 0」字面一致。</summary>
        private void ReadIdleDisable(
            Guid scheme, bool dc, out bool supported, out bool? value, out string? error)
        {
            (uint result, uint raw) = dc
                ? _api.ReadDcValueIndex(scheme, SubProcessor, SettingIdleDisable)
                : _api.ReadAcValueIndex(scheme, SubProcessor, SettingIdleDisable);

            supported = result == 0;
            value = supported ? raw != 0 : null;
            error = supported ? null : DescribeReadFailure(LabelIdleDisable, result);
        }

        // ==================== 写 ====================

        /// <summary>
        /// EPP，0-100。超出范围直接拒绝，不写系统。
        /// <paramref name="dc"/> 为 true 时写电池那一套。
        /// </summary>
        public (bool Success, string? Error) WriteEpp(int value, bool dc = false, Guid? target = null)
        {
            string label = ScopeLabel(LabelEpp, dc);

            if (value < 0 || value > 100)
                return (false, DescribeOutOfRange(label, 0, 100));

            return WriteCore(SubProcessor, SettingEpp, (uint)value, label, dc, target);
        }

        /// <summary>Boost 模式，0-4；错误码原样带出，不在本地提前判死。</summary>
        public (bool Success, string? Error) WriteBoostMode(int value, bool dc = false, Guid? target = null)
        {
            string label = ScopeLabel(LabelBoostMode, dc);

            if (value < 0 || value > 4)
                return (false, DescribeOutOfRange(label, 0, 4));

            return WriteCore(SubProcessor, SettingBoostMode, (uint)value, label, dc, target);
        }

        /// <summary>最大处理器状态，50-100。</summary>
        public (bool Success, string? Error) WriteMaxProcessorState(int value, bool dc = false, Guid? target = null)
        {
            string label = ScopeLabel(LabelMaxProcessorState, dc);

            if (value < 50 || value > 100)
                return (false, DescribeOutOfRange(label, 50, 100));

            return WriteCore(SubProcessor, SettingMaxProcessorState, (uint)value, label, dc, target);
        }

        /// <summary>最小处理器状态，0-100。</summary>
        public (bool Success, string? Error) WriteMinProcessorState(int value, bool dc = false, Guid? target = null)
        {
            string label = ScopeLabel(LabelMinProcessorState, dc);

            if (value < 0 || value > 100)
                return (false, DescribeOutOfRange(label, 0, 100));

            return WriteCore(SubProcessor, SettingMinProcessorState, (uint)value, label, dc, target);
        }

        /// <summary>系统散热方式，0 = 被动（降温优先），1 = 主动（风扇优先）。</summary>
        public (bool Success, string? Error) WriteCoolingPolicy(int value, bool dc = false, Guid? target = null)
        {
            string label = ScopeLabel(LabelCoolingPolicy, dc);

            if (value < 0 || value > 1)
                return (false, DescribeOutOfRange(label, 0, 1));

            return WriteCore(SubProcessor, SettingCoolingPolicy, (uint)value, label, dc, target);
        }

        /// <summary>核心停泊最小核心数，0-100。</summary>
        public (bool Success, string? Error) WriteCoreParkingMin(int value, bool dc = false, Guid? target = null)
        {
            string label = ScopeLabel(LabelCoreParkingMin, dc);

            if (value < 0 || value > 100)
                return (false, DescribeOutOfRange(label, 0, 100));

            return WriteCore(SubProcessor, SettingCoreParkingMin, (uint)value, label, dc, target);
        }

        /// <summary>ASPM，0-2（0 关闭 / 1 中等节能 / 2 最大节能）。</summary>
        public (bool Success, string? Error) WriteAspm(int value, bool dc = false, Guid? target = null)
        {
            string label = ScopeLabel(LabelAspm, dc);

            if (value < 0 || value > 2)
                return (false, DescribeOutOfRange(label, 0, 2));

            return WriteCore(SubPciExpress, SettingAspm, (uint)value, label, dc, target);
        }

        /// <summary>C-State 总开关。接口照抄系统语义（idleDisable = true 就是禁用），而不是翻成「启用」—— 一旦翻转，调用方每次读这段代码都要在脑子里做一次取反， 而取反错一次就是「想让 CPU 降频却把它锁在了最高频」。</summary>
        public (bool Success, string? Error) WriteIdleDisable(bool disabled, bool dc = false, Guid? target = null)
            => WriteCore(
                SubProcessor,
                SettingIdleDisable,
                disabled ? 1u : 0u,
                ScopeLabel(LabelIdleDisable, dc),
                dc,
                target);

        /// <summary>区分 AC / DC 的错误文案前缀。</summary>
        private static string ScopeLabel(string label, bool dc)
            => dc ? $"电池{label}" : label;

        // ==================== 导入与基线 ====================

        /// <summary>导入 .pow 并立刻把八项取值记成基线。系统分配新 GUID，只能靠导入前后的方案差集认出来。</summary>
        public (bool Success, Guid Scheme, string? Error) ImportScheme(string powPath)
        {
            if (string.IsNullOrWhiteSpace(powPath))
                return (false, Guid.Empty, ImportPathEmptyMessage);

            HashSet<Guid> before = new();
            foreach ((Guid guid, string? _) in _api.EnumerateSchemes())
                before.Add(guid);

            if (!_api.ImportScheme(powPath))
                return (false, Guid.Empty, ImportFailedMessage);

            Guid imported = Guid.Empty;
            string? importedName = null;
            foreach ((Guid guid, string? name) in _api.EnumerateSchemes())
            {
                if (before.Contains(guid))
                    continue;

                imported = guid;
                importedName = name;
                break;
            }

            if (imported == Guid.Empty)
                return (false, Guid.Empty, ImportNoNewSchemeMessage);

            RecordBaseline(imported, importedName, PowerSchemeBaseline.ImportKind);
            return (true, imported, null);
        }

        /// <summary>记一条基线。<paramref name="kind"/> 为 <c>import</c>（导入时）或 <c>previous</c>（首次应用前）。</summary>
        public bool RecordBaseline(Guid scheme, string? name, string kind)
        {
            if (_baselines is null || scheme == Guid.Empty)
                return false;

            PowerPolicySnapshot snapshot = ReadSnapshot(scheme);
            if (snapshot.ActiveSchemeGuid == Guid.Empty)
                return false;

            _baselines.Save(new PowerSchemeBaseline
            {
                Scheme = scheme,
                Kind = kind,
                Name = name ?? snapshot.ActiveSchemeName,
                ImportedAt = DateTimeOffset.Now,
                Values = BuildBaselineValues(snapshot)
            });

            return true;
        }

        /// <summary>同一方案同一类型只记第一次：前值必须是「改动之前」的值。</summary>
        public void RecordBaselineOnce(Guid scheme, string kind)
        {
            if (_baselines?.TryGet(scheme, kind) is null)
                RecordBaseline(scheme, null, kind);
        }

        /// <summary>按基线写回八项。没有基线时返回 Success=false 且 Error=null，调用方自行决定提示。</summary>
        public (bool Success, int Restored, int Failed, string? Error) RestoreBaseline(Guid scheme, string kind)
        {
            PowerSchemeBaseline? baseline = _baselines?.TryGet(scheme, kind);
            if (baseline is null)
                return (false, 0, 0, null);

            int restored = 0;
            int failed = 0;
            List<string> errors = new();

            foreach (PowerSchemeBaselineValue value in baseline.Values)
            {
                if (value.Ac is int ac)
                    ApplyBaselineValue(scheme, value.Setting, ac, dc: false, ref restored, ref failed, errors);

                if (value.Dc is int dc)
                    ApplyBaselineValue(scheme, value.Setting, dc, dc: true, ref restored, ref failed, errors);
            }

            if (failed > 0)
                return (false, restored, failed, string.Join("，", errors));

            return (restored > 0, restored, 0, null);
        }

        private void ApplyBaselineValue(
            Guid scheme,
            Guid setting,
            int value,
            bool dc,
            ref int restored,
            ref int failed,
            List<string> errors)
        {
            (bool success, string? error) = setting == SettingEpp
                ? WriteEpp(value, dc, scheme)
                : setting == SettingBoostMode
                    ? WriteBoostMode(value, dc, scheme)
                    : setting == SettingMaxProcessorState
                        ? WriteMaxProcessorState(value, dc, scheme)
                        : setting == SettingMinProcessorState
                            ? WriteMinProcessorState(value, dc, scheme)
                            : setting == SettingCoolingPolicy
                                ? WriteCoolingPolicy(value, dc, scheme)
                                : setting == SettingCoreParkingMin
                                    ? WriteCoreParkingMin(value, dc, scheme)
                                    : setting == SettingAspm
                                        ? WriteAspm(value, dc, scheme)
                                        : setting == SettingIdleDisable
                                            ? WriteIdleDisable(value != 0, dc, scheme)
                                            : (false, UnsupportedBaselineSettingMessage);

            if (success)
            {
                restored++;
                return;
            }

            failed++;
            if (errors.Count < MaxBaselineErrors && !string.IsNullOrEmpty(error))
                errors.Add(error!);
        }

        private const int MaxBaselineErrors = 4;

        private static List<PowerSchemeBaselineValue> BuildBaselineValues(PowerPolicySnapshot snapshot) => new()
        {
            new() { Subgroup = SubProcessor, Setting = SettingEpp, Ac = snapshot.Epp, Dc = snapshot.DcEpp },
            new() { Subgroup = SubProcessor, Setting = SettingBoostMode, Ac = snapshot.BoostMode, Dc = snapshot.DcBoostMode },
            new() { Subgroup = SubProcessor, Setting = SettingMaxProcessorState, Ac = snapshot.MaxProcessorState, Dc = snapshot.DcMaxProcessorState },
            new() { Subgroup = SubProcessor, Setting = SettingMinProcessorState, Ac = snapshot.MinProcessorState, Dc = snapshot.DcMinProcessorState },
            new() { Subgroup = SubProcessor, Setting = SettingCoolingPolicy, Ac = snapshot.CoolingPolicy, Dc = snapshot.DcCoolingPolicy },
            new() { Subgroup = SubProcessor, Setting = SettingCoreParkingMin, Ac = snapshot.CoreParkingMin, Dc = snapshot.DcCoreParkingMin },
            new() { Subgroup = SubPciExpress, Setting = SettingAspm, Ac = snapshot.Aspm, Dc = snapshot.DcAspm },
            new()
            {
                Subgroup = SubProcessor,
                Setting = SettingIdleDisable,
                Ac = snapshot.IdleDisable is bool ac ? (ac ? 1 : 0) : null,
                Dc = snapshot.DcIdleDisable is bool dc ? (dc ? 1 : 0) : null
            },
        };

        // ==================== 恢复系统默认 ====================

        /// <summary>把某个方案的八项 × AC/DC 写回系统默认值。必须点名 —— 默认值 per-scheme，落到活动方案会改错对象。</summary>
        public (bool Success, int Restored, int Skipped, string? Error) RestoreDefaults(Guid scheme)
        {
            if (scheme == Guid.Empty)
                return (false, 0, 0, NoActiveSchemeMessage);

            int restored = 0;
            int skipped = 0;
            List<string> errors = new();

            foreach ((Guid subgroup, Guid setting, string label) in RestorableSettings)
            {
                RestoreOne(scheme, subgroup, setting, label, dc: false, ref restored, ref skipped, errors);
                RestoreOne(scheme, subgroup, setting, label, dc: true, ref restored, ref skipped, errors);
            }

            if (errors.Count > 0)
                return (false, restored, skipped, string.Join("，", errors));

            // 一项都没读到默认值：自定义 / 导入方案没有 DefaultPowerSchemeValues，改回导入基线。
            if (restored == 0)
            {
                (bool baselineOk, int baselineRestored, int baselineFailed, string? baselineError) =
                    RestoreBaseline(scheme, PowerSchemeBaseline.ImportKind);

                if (baselineOk)
                    return (true, baselineRestored, baselineFailed, null);

                return (false, 0, skipped, baselineError ?? NoSchemeDefaultsMessage);
            }

            return (true, restored, skipped, null);
        }

        private void RestoreOne(
            Guid scheme,
            Guid subgroup,
            Guid setting,
            string label,
            bool dc,
            ref int restored,
            ref int skipped,
            List<string> errors)
        {
            (uint readResult, uint value) = dc
                ? _api.ReadDcDefaultIndex(scheme, subgroup, setting)
                : _api.ReadAcDefaultIndex(scheme, subgroup, setting);

            if (readResult != 0)
            {
                skipped++;
                return;
            }

            uint writeResult = dc
                ? _api.WriteDcValueIndex(scheme, subgroup, setting, value)
                : _api.WriteAcValueIndex(scheme, subgroup, setting, value);

            if (writeResult == 0)
                restored++;
            else
                errors.Add($"{ScopeLabel(label, dc)}恢复失败（错误 {writeResult}）");
        }

        /// <summary>重新激活当前方案，让刚写进去的值真正生效。</summary>
        public (bool Success, string? Error) RefreshActiveScheme()
        {
            Guid? active = _api.GetActiveScheme();
            if (active is null)
                return (false, NoActiveSchemeMessage);

            return _api.SetActiveScheme(active.Value)
                ? (true, null)
                : (false, ActivateFailedMessage);
        }

        /// <summary>当前活动方案 GUID。取不到时返回 <see cref="Guid.Empty"/>。</summary>
        public Guid GetActiveScheme()
            => _api.GetActiveScheme() ?? Guid.Empty;

        /// <summary>
        /// 本机全部电源方案。名字读不到的用「未知」占位。
        /// </summary>
        public IReadOnlyList<(Guid Guid, string Name)> ListSchemes()
        {
            List<(Guid Guid, string Name)> result = new();

            foreach ((Guid guid, string? name) in _api.EnumerateSchemes())
            {
                result.Add((
                    guid,
                    string.IsNullOrWhiteSpace(name) ? PowerPolicySnapshot.UnknownSchemeName : name));
            }

            return result;
        }

        /// <summary>切换活动方案。先核对方案确实存在：<c>PowerSetActiveScheme</c> 对不存在的 GUID 在某些系统上返回 0（成功），方案却没有任何变化 —— 界面会显示 「已切换」而实际没动。</summary>
        public (bool Success, string? Error) SetActiveScheme(Guid guid)
        {
            if (guid == Guid.Empty)
                return (false, EmptySchemeIdMessage);

            if (!SchemeExists(guid))
                return (false, SchemeNotFoundMessage);

            return _api.SetActiveScheme(guid)
                ? (true, null)
                : (false, ActivateFailedMessage);
        }

        /// <summary>以某个模板派生一份新方案，改名为 <paramref name="name"/>。</summary>
        public (bool Success, Guid Created, string? Error) CreateScheme(Guid templateGuid, string name)
        {
            (string? trimmed, string? nameError) = NormalizeSchemeName(name);
            if (trimmed is null)
                return (false, Guid.Empty, nameError);

            if (!PowerSchemePresets.IsBuiltIn(templateGuid) && !SchemeExists(templateGuid))
                return (false, Guid.Empty, TemplateNotFoundMessage);

            if (NameExists(trimmed, Guid.Empty))
                return (false, Guid.Empty, SchemeNameExistsMessage);

            Guid? created = _api.DuplicateScheme(PowerSchemePresets.Balanced.Guid);
            if (created is null)
                return (false, Guid.Empty, CreateSchemeFailedMessage);

            // 卓越性能在微软的模板体系里是「高性能之上再压一层」：本机的模板键只显式写了
            // 硬盘与 PCIe 两项，单独搬它等于复制平衡。先铺高性能的底，再让模板自己的取值覆盖。
            if (templateGuid == PowerSchemePresets.UltimatePerformance.Guid)
                CopySettings(PowerSchemePresets.HighPerformance.Guid, created.Value);

            CopySettings(templateGuid, created.Value);

            if (!_api.RenameScheme(created.Value, trimmed))
            {
                _api.DeleteScheme(created.Value);
                return (false, Guid.Empty, RenameSchemeFailedMessage);
            }

            CopyDescription(templateGuid, created.Value);

            return (true, created.Value, null);
        }

        /// <summary>把模板的说明文字搬到新方案上。</summary>
        private void CopyDescription(Guid source, Guid target)
        {
            string? description = _api.ReadSchemeDescription(source);
            if (!string.IsNullOrWhiteSpace(description))
                _api.WriteSchemeDescription(target, description);
        }

        /// <summary>把一个方案的全部设置项取值复制到另一个方案（AC 与 DC 各一套）。</summary>
        private void CopySettings(Guid source, Guid target)
        {
            if (source == target)
                return;

            foreach (Guid subgroup in _api.EnumerateSubgroups(source))
            {
                foreach (Guid setting in _api.EnumerateSettings(source, subgroup))
                {
                    (uint acResult, uint acValue) = _api.ReadAcValueIndex(source, subgroup, setting);
                    if (acResult == 0)
                        _api.WriteAcValueIndex(target, subgroup, setting, acValue);

                    (uint dcResult, uint dcValue) = _api.ReadDcValueIndex(source, subgroup, setting);
                    if (dcResult == 0)
                        _api.WriteDcValueIndex(target, subgroup, setting, dcValue);
                }
            }
        }

        /// <summary>改方案显示名。同名（忽略大小写）视为冲突。</summary>
        public (bool Success, string? Error) RenameScheme(Guid guid, string name)
        {
            if (guid == Guid.Empty)
                return (false, EmptySchemeIdMessage);

            (string? trimmed, string? nameError) = NormalizeSchemeName(name);
            if (trimmed is null)
                return (false, nameError);

            if (!SchemeExists(guid))
                return (false, SchemeNotFoundMessage);

            if (NameExists(trimmed, guid))
                return (false, SchemeNameExistsMessage);

            return _api.RenameScheme(guid, trimmed)
                ? (true, null)
                : (false, RenameSchemeFailedMessage);
        }

        /// <summary>删除方案。内置的四个预设一律拒绝 —— 它们不是「用户建的东西」， 删掉之后系统里就再也派生不出对应模式的模板了。内置的四个预设一律拒绝 —— 它们不是「用户建的东西」， 删掉之后系统里就再也派生不出对应模式的模板了。</summary>
        public (bool Success, string? Error) DeleteScheme(Guid guid)
        {
            if (guid == Guid.Empty)
                return (false, EmptySchemeIdMessage);

            if (PowerSchemePresets.IsBuiltIn(guid))
                return (false, BuiltInSchemeProtectedMessage);

            if (!SchemeExists(guid))
                return (false, SchemeNotFoundMessage);

            if (_api.GetActiveScheme() == guid && !SwitchAwayFrom(guid))
                return (false, DeleteSchemeFailedMessage);

            return _api.DeleteScheme(guid)
                ? (true, null)
                : (false, DeleteSchemeFailedMessage);
        }

        /// <summary>把活动方案换到任意一个不是 <paramref name="exclude"/> 的方案上。</summary>
        private bool SwitchAwayFrom(Guid exclude)
        {
            foreach ((Guid candidate, _) in _api.EnumerateSchemes())
            {
                if (candidate == exclude)
                    continue;

                if (_api.SetActiveScheme(candidate))
                    return true;
            }

            return false;
        }

        /// <summary>方案名归一化：去首尾空白后判空、判长。</summary>
        private static (string? Name, string? Error) NormalizeSchemeName(string? name)
        {
            string trimmed = name?.Trim() ?? string.Empty;

            if (trimmed.Length == 0)
                return (null, EmptySchemeNameMessage);

            if (trimmed.Length > MaxSchemeNameLength)
                return (null, SchemeNameTooLongMessage);

            return (trimmed, null);
        }

        /// <summary>本机是否存在这个 GUID 的方案。</summary>
        private bool SchemeExists(Guid guid)
        {
            foreach ((Guid existing, _) in _api.EnumerateSchemes())
            {
                if (existing == guid)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// 除 <paramref name="except"/> 之外，是否已有同名方案。
        /// 忽略大小写：界面上两张卡片只有大小写不同，用户区分不出来。
        /// </summary>
        private bool NameExists(string name, Guid except)
        {
            foreach ((Guid guid, string? existing) in _api.EnumerateSchemes())
            {
                if (guid == except)
                    continue;

                if (string.Equals(existing?.Trim(), name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// 写入的唯一出口。取活动方案 → 写 → 把 Win32 错误码原样带出去。
        /// </summary>
        private (bool Success, string? Error) WriteCore(
            Guid subgroup, Guid setting, uint value, string label, bool dc, Guid? target)
        {
            // 写谁由调用方点名；没点名才落到「当前活动方案」。
            // 界面上编辑的是选中那一项，不是系统此刻在用的那一项 ——
            // 旧实现每次都现读活动方案，于是改 A 会写进 B，且没有任何提示。
            Guid scheme = target ?? _api.GetActiveScheme() ?? Guid.Empty;
            if (scheme == Guid.Empty)
                return (false, NoActiveSchemeMessage);

            uint result = dc
                ? _api.WriteDcValueIndex(scheme, subgroup, setting, value)
                : _api.WriteAcValueIndex(scheme, subgroup, setting, value);

            if (result == 0)
                return (true, null);

            return (false, $"{label}写入失败（错误 {result}）");
        }

        /// <summary>读取失败的原样文案。</summary>
        private static string DescribeReadFailure(string label, uint code)
            => $"{label}读取失败（错误 {code}）";

        /// <summary>范围校验失败的文案。</summary>
        private static string DescribeOutOfRange(string label, int min, int max)
            => $"{label}超出允许范围（{min}-{max}）";
    }
}
