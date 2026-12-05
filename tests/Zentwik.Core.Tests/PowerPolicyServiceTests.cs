using Xunit;
using Zentwik.Contracts.Dto;
using Zentwik.Contracts.Protocol;
using Zentwik.Core;
using Zentwik.Core.Power;
using Zentwik.Platform.Fakes;

namespace Zentwik.Core.Tests;

/// <summary>
/// 电源策略读写。重点钉三件事：AC/DC 各读各写互不串味、越界在本地就被拦、
/// 写完必须重新激活一次方案（只改存储值系统不会按新值调度）。
/// </summary>
public sealed class PowerPolicyServiceTests
{
    private static readonly Guid Scheme = new("381b4222-f694-41f0-9685-ff5bb260df2e");

    [Fact]
    public void Read_Returns_Ac_And_Dc_Separately()
    {
        var fake = new FakePowerPolicyService();
        fake.SetValue(Scheme, PowerPolicyService.SubProcessor, PowerPolicyService.Epp.Setting, ac: true, 30);
        fake.SetValue(Scheme, PowerPolicyService.SubProcessor, PowerPolicyService.Epp.Setting, ac: false, 60);

        var policy = new PowerPolicyService(fake).Read();

        var epp = policy.Items.Single(static item => item.Item == "epp");
        Assert.True(epp.AcSupported);
        Assert.Equal(30, epp.Ac);
        Assert.True(epp.DcSupported);
        Assert.Equal(60, epp.Dc);
        Assert.Equal(Scheme, policy.ActiveScheme);
    }

    [Fact]
    public void Read_Covers_All_Eight_Items()
    {
        var policy = new PowerPolicyService(new FakePowerPolicyService()).Read();

        Assert.Equal(
            ["epp", "boostMode", "maxProcessorState", "minProcessorState", "coolingPolicy", "coreParkingMin", "idleDisable", "aspm"],
            policy.Items.Select(static item => item.Item).ToArray());
    }

    /// <summary>读不到活动方案不是异常，是逐项带原因：界面上要区分「读失败」与「读到 0」。</summary>
    [Fact]
    public void Read_Without_Active_Scheme_Marks_Every_Item_With_A_Reason()
    {
        var fake = new FakePowerPolicyService { NoActiveScheme = true };

        var policy = new PowerPolicyService(fake).Read();

        Assert.Equal(Guid.Empty, policy.ActiveScheme);
        Assert.All(policy.Items, item =>
        {
            Assert.False(item.AcSupported);
            Assert.Null(item.Ac);
            Assert.False(string.IsNullOrWhiteSpace(item.AcError));
            Assert.False(item.DcSupported);
        });
    }

    [Fact]
    public void Read_Reports_Failure_Per_Side_Without_Failing_The_Snapshot()
    {
        var fake = new FakePowerPolicyService();
        fake.FailingReadSettings.Add(PowerPolicyService.Aspm.Setting);

        var policy = new PowerPolicyService(fake).Read();

        var aspm = policy.Items.Single(static item => item.Item == "aspm");
        Assert.False(aspm.AcSupported);
        Assert.Contains("ASPM", aspm.AcError ?? string.Empty, StringComparison.Ordinal);

        // 其它项照旧读得到：一项失败不牵连整份快照。
        Assert.True(policy.Items.Single(static item => item.Item == "epp").AcSupported);
    }

    [Fact]
    public void Apply_Writes_Only_The_Selected_Side()
    {
        var fake = new FakePowerPolicyService();
        var service = new PowerPolicyService(fake);

        var result = service.Apply(new PowerPolicyApplyRequest(
            [new PowerPolicyChange("epp", 40, Ac: true, Dc: false)]));

        var write = Assert.Single(result.Writes);
        Assert.Equal("ac", write.Side);
        Assert.True(write.Success);

        fake.TryReadValue(Scheme, PowerPolicyService.SubProcessor, PowerPolicyService.Epp.Setting, true, out var ac, out _);
        fake.TryReadValue(Scheme, PowerPolicyService.SubProcessor, PowerPolicyService.Epp.Setting, false, out var dc, out _);
        Assert.Equal(40u, ac);
        Assert.Equal(0u, dc);
    }

    [Fact]
    public void Apply_Can_Write_Both_Sides_In_One_Request()
    {
        var fake = new FakePowerPolicyService();

        var result = new PowerPolicyService(fake).Apply(new PowerPolicyApplyRequest(
            [new PowerPolicyChange("aspm", 2, Ac: true, Dc: true)]));

        Assert.Equal(["ac", "dc"], result.Writes.Select(static write => write.Side).ToArray());
        Assert.All(result.Writes, static write => Assert.True(write.Success));
    }

    /// <summary>只改存储值系统不会立刻按新值调度，必须对同一个方案再激活一次。</summary>
    [Fact]
    public void Apply_Reactivates_The_Active_Scheme_Once()
    {
        var fake = new FakePowerPolicyService();

        var result = new PowerPolicyService(fake).Apply(new PowerPolicyApplyRequest(
        [
            new PowerPolicyChange("epp", 20),
            new PowerPolicyChange("boostMode", 3),
        ]));

        Assert.True(result.Reactivated);
        Assert.Null(result.ReactivateError);
        Assert.Equal(1, fake.SetActiveCalls);
    }

    /// <summary>值写进去了但没生效，与「写失败」是两回事：必须分开报。</summary>
    [Fact]
    public void Apply_Reports_Reactivation_Failure_Separately()
    {
        var fake = new FakePowerPolicyService { ActivateFails = true };

        var result = new PowerPolicyService(fake).Apply(new PowerPolicyApplyRequest(
            [new PowerPolicyChange("epp", 20)]));

        Assert.True(Assert.Single(result.Writes).Success);
        Assert.False(result.Reactivated);
        Assert.False(string.IsNullOrWhiteSpace(result.ReactivateError));
    }

    [Fact]
    public void Apply_Rejects_Unknown_Item()
    {
        var fake = new FakePowerPolicyService();

        var ex = Assert.Throws<CoreException>(() =>
            new PowerPolicyService(fake).Apply(new PowerPolicyApplyRequest(
                [new PowerPolicyChange("eppp", 20)])));

        Assert.Equal(ErrorCodes.PowerPolicyUnknownItem, ex.Code);
        Assert.Equal(0, fake.SetActiveCalls);
    }

    /// <summary>最大处理器状态的下限刻意收在 50：设更低会让整机卡到连界面都拖不动。</summary>
    [Theory]
    [InlineData("maxProcessorState", 49)]
    [InlineData("maxProcessorState", 101)]
    [InlineData("boostMode", 5)]
    [InlineData("aspm", 3)]
    [InlineData("coolingPolicy", 2)]
    [InlineData("epp", -1)]
    public void Apply_Rejects_Out_Of_Range(string item, int value)
    {
        var fake = new FakePowerPolicyService();

        var ex = Assert.Throws<CoreException>(() =>
            new PowerPolicyService(fake).Apply(new PowerPolicyApplyRequest(
                [new PowerPolicyChange(item, value)])));

        Assert.Equal(ErrorCodes.PowerPolicyInvalid, ex.Code);
        Assert.Equal(0, fake.SetActiveCalls);
    }

    /// <summary>整条请求一起拒绝：半份生效的电源策略比完全没生效更难排查。</summary>
    [Fact]
    public void Apply_Rejects_The_Whole_Request_When_One_Item_Is_Invalid()
    {
        var fake = new FakePowerPolicyService();

        Assert.Throws<CoreException>(() =>
            new PowerPolicyService(fake).Apply(new PowerPolicyApplyRequest(
            [
                new PowerPolicyChange("epp", 30),
                new PowerPolicyChange("boostMode", 9),
            ])));

        fake.TryReadValue(Scheme, PowerPolicyService.SubProcessor, PowerPolicyService.Epp.Setting, true, out var ac, out _);
        Assert.Equal(0u, ac);
        Assert.Equal(0, fake.SetActiveCalls);
    }

    [Fact]
    public void Apply_Rejects_Change_Without_Any_Side()
    {
        var fake = new FakePowerPolicyService();

        var ex = Assert.Throws<CoreException>(() =>
            new PowerPolicyService(fake).Apply(new PowerPolicyApplyRequest(
                [new PowerPolicyChange("epp", 20, Ac: false, Dc: false)])));

        Assert.Equal(ErrorCodes.PowerPolicyInvalid, ex.Code);
    }

    [Fact]
    public void Apply_Rejects_Empty_Request()
    {
        var fake = new FakePowerPolicyService();

        var ex = Assert.Throws<CoreException>(() =>
            new PowerPolicyService(fake).Apply(new PowerPolicyApplyRequest([])));

        Assert.Equal(ErrorCodes.PayloadInvalid, ex.Code);
    }

    [Fact]
    public void Apply_Without_Active_Scheme_Reports_Hardware_Unavailable()
    {
        var fake = new FakePowerPolicyService { NoActiveScheme = true };

        var ex = Assert.Throws<CoreException>(() =>
            new PowerPolicyService(fake).Apply(new PowerPolicyApplyRequest(
                [new PowerPolicyChange("epp", 20)])));

        Assert.Equal(ErrorCodes.HardwareUnavailable, ex.Code);
    }

    /// <summary>写入被系统拒绝时原样带出原因，而不是编一句「写入失败」。</summary>
    [Fact]
    public void Apply_Surfaces_Write_Rejection_Per_Side()
    {
        var fake = new FakePowerPolicyService();
        fake.FailingWriteSettings.Add(PowerPolicyService.BoostMode.Setting);

        var result = new PowerPolicyService(fake).Apply(new PowerPolicyApplyRequest(
            [new PowerPolicyChange("boostMode", 3, Ac: true, Dc: true)]));

        Assert.All(result.Writes, write =>
        {
            Assert.False(write.Success);
            Assert.Null(write.Value);
            Assert.Contains("模拟写入被拒", write.Error ?? string.Empty, StringComparison.Ordinal);
        });
    }
}
