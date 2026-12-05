using Zentwik.Core;
using Zentwik.Core.Plans;
using Zentwik.Core.State;
using Zentwik.Core.Scenes;
using Zentwik.Core.Power;
using Zentwik.Core.Processes;
using Zentwik.Core.Diagnostics;
using Xunit;
using Zentwik.Desktop.ViewModels;
using Zentwik.Contracts.Model;
using Zentwik.Localization;

namespace Zentwik.Desktop.Tests;

/// <summary>
/// 场景触发类型下拉的数据源。后端（Domain 常量、ClientSession 校验、SceneEngine 边沿判定）
/// 早已支持 processExited，缺的一直是视图模型的这一份列表——漏一项就等于界面上选不到。
/// </summary>
public sealed class TriggerKindsTests
{
    [Fact]
    public void Trigger_Kinds_Cover_All_Domain_Kinds_In_Fixed_Order()
    {
        var viewModel = new MainViewModel(LocalizationCatalog.CreateDefault());

        Assert.Equal(
            [
                SceneTriggerKinds.Manual,
                SceneTriggerKinds.Process,
                SceneTriggerKinds.ProcessExited,
                SceneTriggerKinds.PowerSource,
            ],
            viewModel.TriggerKinds);
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("zh-TW")]
    [InlineData("en-US")]
    public void Every_Trigger_Kind_Has_A_Display_Text(string culture)
    {
        var catalog = LocalizationCatalog.CreateDefault();
        catalog.CurrentCulture = culture;
        var viewModel = new MainViewModel(catalog);

        // 下拉按 TriggerKinds 的索引反查取值，所以每个类型都必须有对应文案，缺一个就会抛异常。
        foreach (var kind in viewModel.TriggerKinds)
        {
            Assert.False(string.IsNullOrWhiteSpace(catalog["scenes.trigger." + kind.ToLowerInvariant()]));
        }
    }
}
