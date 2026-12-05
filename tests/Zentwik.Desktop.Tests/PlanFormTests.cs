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
/// 方案表单的解析逻辑。FMax 与 Intel 电压此前没有输入入口，守卫又强制要求 CO，
/// 所以「只建一个 FMax 方案」在界面上根本做不到。这里钉住放宽后的四种合法组合与两类错误。
/// </summary>
public sealed class PlanFormTests
{
    private static MainViewModel NewForm()
    {
        var viewModel = new MainViewModel(LocalizationCatalog.CreateDefault())
        {
            NewPlanKind = "cpuTuning",
            NewPlanId = "plan-1",
            NewPlanName = "测试方案",
        };

        // 核数来自设备回读；测试里手动灌一组 2 CCD × 2 核的拓扑。
        for (var core = 0; core < 4; core++)
        {
            viewModel.CoreOffsets.Add(new CoreOffsetRow(core, 0, core < 2 ? 0 : 1));
        }

        return viewModel;
    }

    [Fact]
    public void Co_Only_Still_Works()
    {
        var viewModel = NewForm();
        foreach (var core in new[] { 0, 1, 2, 3 })
        {
            viewModel.SetPlanCoreOffset(core, -10);
        }

        var plan = Assert.IsType<CpuTuningPlan>(viewModel.BuildPlanFromForm());

        // 全核一致 → 记成 DefaultOffset，应用时可走 0x07 快速路径。
        Assert.Equal(-10, plan.DefaultOffset);
        Assert.Empty(plan.Cores);
        Assert.Null(plan.FMaxLimitMhz);
    }

    [Fact]
    public void FMax_Only_Captures_Current_Co()
    {
        var viewModel = NewForm();
        viewModel.NewPlanFMax = "4200";

        var plan = Assert.IsType<CpuTuningPlan>(viewModel.BuildPlanFromForm());

        // 新模型：方案就是左侧面板当前值的快照，所以只改 FMax 也会带上逐核 CO（这里全 0）。
        Assert.Equal(4200, plan.FMaxLimitMhz);
        Assert.Equal(0, plan.DefaultOffset);
        Assert.Empty(plan.Cores);
    }

    [Fact]
    public void Intel_Voltage_Only_Builds_Plan_Without_Co()
    {
        var viewModel = NewForm();
        viewModel.NewPlanIntelVoltage = "-50";

        var plan = Assert.IsType<CpuTuningPlan>(viewModel.BuildPlanFromForm());

        Assert.Equal(-50, plan.IntelVoltageOffsetMillivolts);
        Assert.Null(plan.FMaxLimitMhz);
    }

    [Fact]
    public void Co_And_FMax_And_Intel_Together()
    {
        var viewModel = NewForm();
        viewModel.SetPlanCoreOffset(0, -15);
        viewModel.SetPlanCoreOffset(2, -25);
        viewModel.NewPlanFMax = "4450";
        viewModel.NewPlanIntelVoltage = "-25";

        var plan = Assert.IsType<CpuTuningPlan>(viewModel.BuildPlanFromForm());

        // 有差异 → 逐核列出，不走 0x07 快速路径。
        Assert.Null(plan.DefaultOffset);
        Assert.Equal(4, plan.Cores.Count);
        Assert.Equal(-15, plan.Cores.Single(core => core.CoreIndex == 0).Offset);
        Assert.Equal(4450, plan.FMaxLimitMhz);
        Assert.Equal(-25, plan.IntelVoltageOffsetMillivolts);
    }

    [Fact]
    public void No_Cores_And_Nothing_Else_Is_Rejected()
    {
        var viewModel = NewForm();
        viewModel.CoreOffsets.Clear();
        viewModel.SetPlanCoreOffset(0, -5);   // 动过网格但没有拓扑

        Assert.Throws<ArgumentException>(() => viewModel.BuildPlanFromForm());
    }

    [Theory]
    [InlineData("4.2k")]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-100")]
    public void Invalid_FMax_Is_Rejected(string value)
    {
        var viewModel = NewForm();
        viewModel.NewPlanFMax = value;

        Assert.Throws<FormatException>(() => viewModel.BuildPlanFromForm());
    }

    [Theory]
    [InlineData("12.5")]
    [InlineData("低")]
    public void Invalid_Intel_Voltage_Is_Rejected(string value)
    {
        var viewModel = NewForm();
        viewModel.NewPlanIntelVoltage = value;

        Assert.Throws<FormatException>(() => viewModel.BuildPlanFromForm());
    }

    [Fact]
    public void Curve_Shaper_Mode_Builds_Cs_Plan_Without_Co()
    {
        var viewModel = NewForm();
        viewModel.SetPlanCoreOffset(0, -10);  // 先填 CO
        viewModel.IsCurveShaperMode = true;   // 切到 CS：CO 输入应被清空

        viewModel.SetCurveShaperValue(0, 0, -5);
        viewModel.SetCurveShaperValue(4, 2, 3);

        var plan = Assert.IsType<CpuTuningPlan>(viewModel.BuildPlanFromForm());

        Assert.NotNull(plan.CurveShaper);
        Assert.Equal(CurveShaperConfig.ValueCount, plan.CurveShaper!.Values.Count);
        Assert.Equal(-5, plan.CurveShaper[0, 0]);
        Assert.Equal(3, plan.CurveShaper[4, 2]);
        Assert.Null(plan.DefaultOffset);
        Assert.Empty(plan.Cores);
        Assert.Equal(0, viewModel.PlanCoreOffset(0));
    }

    [Fact]
    public void Switching_Back_To_Co_Clears_Curve_Shaper()
    {
        var viewModel = NewForm();
        viewModel.IsCurveShaperMode = true;
        viewModel.SetCurveShaperValue(1, 1, -20);

        viewModel.IsCurveShaperMode = false;

        Assert.All(viewModel.CurveShaperValues, static value => Assert.Equal(0, value));
    }

    [Fact]
    public void Switching_Plan_Kind_Clears_Cpu_Only_Inputs()
    {
        var viewModel = NewForm();
        viewModel.NewPlanFMax = "4200";
        viewModel.NewPlanIntelVoltage = "-30";

        viewModel.NewPlanKind = "power";

        Assert.Equal(string.Empty, viewModel.NewPlanFMax);
        Assert.Equal(string.Empty, viewModel.NewPlanIntelVoltage);
    }
}
