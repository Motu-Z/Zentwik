using System;
using System.Collections.Generic;

namespace Zentwik.Core.Services
{
    /// <summary>
    /// 电源策略的读写服务：范围校验、错误聚合、快照组装。
    ///
    /// 这一层要判的是「值合不合法」「这一项本机支不支持」「失败了该怎么措辞」——
    /// 全是纯逻辑，全部可以用假数据驱动。真正碰系统的只有
    /// <see cref="IPowerPolicyApi"/> 的五个方法。把两者分开之后，
    /// 「主板不支持 Boost 4」这种在开发机上不一定复现得出来的分支也能被测试钉住。
    ///
    /// 每项设置都有 AC（交流电）与 DC（电池）两份值。本工具面向的是插着电的台式机，
    /// 界面上的滑块也只表达「现在这一套」；同时读写两份会让「我改了但没生效」
    /// 变成常态（用户拔了电就换了另一份）。DC 值不在本批范围内。
    ///
    /// <c>PowerWriteACValueIndex</c> 只改方案里的存储值，系统不会立刻按新值调度。
    /// 必须对同一个方案再调一次 <c>PowerSetActiveScheme</c>，让电源管理器重新加载。
    /// 少了这一步，用户会看到「界面显示已改、实际功耗曲线没变」——
    /// 而且重启后才生效，看起来像程序没保存。
    /// </summary>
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

        /// <summary>
        /// 快照降级时每项携带的原因。
        ///
        /// 与 <see cref="NoActiveSchemeMessage"/> 是同一件事的两种说法：
        /// 一个是「本次操作失败」的结果文案，一个是「这一项为什么读不到」的
        /// 逐项说明。合成一句会让快照在界面上显示成「读取失败」，
        /// 而它其实是一次成功的读取 —— 只是这台机器当前没有可用的方案。
        /// </summary>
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


    }
}
