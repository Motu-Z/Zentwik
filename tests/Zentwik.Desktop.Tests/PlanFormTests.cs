using Xunit;
using Zentwik.Desktop.ViewModels;
using Zentwik.Domain.Plans;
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
        return viewModel;
    }

    [Fact]
    public void Co_Only_Still_Works()
    {
        var viewModel = NewForm();
        viewModel.NewPlanSpec = "default=-20,0=-10";

        var plan = Assert.IsType<CpuTuningPlan>(viewModel.BuildPlanFromForm());

        Assert.Equal(-20, plan.DefaultOffset);
        Assert.Null(plan.FMaxLimitMhz);
        Assert.Null(plan.IntelVoltageOffsetMillivolts);
    }

    [Fact]
    public void FMax_Only_Builds_Plan_Without_Co()
    {
        var viewModel = NewForm();
        viewModel.NewPlanFMax = "4200";

        var plan = Assert.IsType<CpuTuningPlan>(viewModel.BuildPlanFromForm());

        Assert.Equal(4200, plan.FMaxLimitMhz);
        Assert.Null(plan.DefaultOffset);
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
        viewModel.NewPlanSpec = "0=-15";
        viewModel.NewPlanFMax = "4450";
        viewModel.NewPlanIntelVoltage = "-25";

        var plan = Assert.IsType<CpuTuningPlan>(viewModel.BuildPlanFromForm());

        Assert.Equal(-15, Assert.Single(plan.Cores).Offset);
        Assert.Equal(4450, plan.FMaxLimitMhz);
        Assert.Equal(-25, plan.IntelVoltageOffsetMillivolts);
    }

    [Fact]
    public void All_Empty_Is_Rejected()
    {
        var viewModel = NewForm();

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
        viewModel.NewPlanSpec = "0=-10";   // 先填 CO
        viewModel.IsCurveShaperMode = true; // 切到 CS：CO 输入应被清空

        viewModel.SetCurveShaperValue(0, 0, -5);
        viewModel.SetCurveShaperValue(4, 2, 3);

        var plan = Assert.IsType<CpuTuningPlan>(viewModel.BuildPlanFromForm());

        Assert.NotNull(plan.CurveShaper);
        Assert.Equal(CurveShaperConfig.ValueCount, plan.CurveShaper!.Values.Count);
        Assert.Equal(-5, plan.CurveShaper[0, 0]);
        Assert.Equal(3, plan.CurveShaper[4, 2]);
        Assert.Null(plan.DefaultOffset);
        Assert.Empty(plan.Cores);
        Assert.Equal(string.Empty, viewModel.NewPlanSpec);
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
