using System;
using System.IO;
using Xunit;
using Zentwik.Core.Services;
using Zentwik.Tests.Fakes;

namespace Zentwik.Tests
{
    /// <summary>导入基线与应用前值：两种恢复都走同一份按方案 GUID 存的记录。</summary>
    public sealed class PowerSchemeBaselineTests
    {
        private static PowerSchemeBaselineStore NewStore()
            => new(Path.Combine(Path.GetTempPath(), $"zentwik-baseline-{Guid.NewGuid():N}.json"));

        private static FakePowerPolicyApi BuildApi()
        {
            FakePowerPolicyApi api = new();
            api.AcValues[PowerPolicyService.SettingEpp] = 50;
            api.AcValues[PowerPolicyService.SettingBoostMode] = 2;
            api.AcValues[PowerPolicyService.SettingMaxProcessorState] = 100;
            api.AcValues[PowerPolicyService.SettingMinProcessorState] = 5;
            api.AcValues[PowerPolicyService.SettingCoolingPolicy] = 1;
            api.AcValues[PowerPolicyService.SettingCoreParkingMin] = 100;
            api.AcValues[PowerPolicyService.SettingAspm] = 1;
            api.AcValues[PowerPolicyService.SettingIdleDisable] = 0;
            return api;
        }

        [Fact]
        public void CustomScheme_RestoreDefaults_UsesImportBaseline()
        {
            FakePowerPolicyApi api = BuildApi();

            // 自定义 / 导入方案没有 DefaultPowerSchemeValues。
            api.HasSchemeDefaults = false;

            PowerPolicyService power = new(api, NewStore());

            (bool imported, Guid scheme, _) = power.ImportScheme(@"C:\temp\custom.pow");
            Assert.True(imported);
            Assert.NotEqual(Guid.Empty, scheme);

            // 导入后再改：恢复默认应写回导入时的值，而不是报「没有系统默认值」。
            api.AcValues[PowerPolicyService.SettingEpp] = 99;

            (bool success, int restored, _, string? error) = power.RestoreDefaults(scheme);

            Assert.True(success, error);
            Assert.True(restored > 0);
            Assert.Equal(50u, api.AcValues[PowerPolicyService.SettingEpp]);
        }

        [Fact]
        public void PreviousBaseline_KeepsFirstValue_AndRestoresIt()
        {
            FakePowerPolicyApi api = BuildApi();
            PowerPolicyService power = new(api, NewStore());
            Guid scheme = FakePowerPolicyApi.BalancedScheme;

            power.RecordBaselineOnce(scheme, PowerSchemeBaseline.PreviousKind);

            api.AcValues[PowerPolicyService.SettingEpp] = 90;
            power.RecordBaselineOnce(scheme, PowerSchemeBaseline.PreviousKind);

            (bool success, int restored, _, string? error) =
                power.RestoreBaseline(scheme, PowerSchemeBaseline.PreviousKind);

            Assert.True(success, error);
            Assert.True(restored > 0);
            Assert.Equal(50u, api.AcValues[PowerPolicyService.SettingEpp]);
            Assert.Equal(100u, api.AcValues[PowerPolicyService.SettingCoreParkingMin]);
        }

        [Fact]
        public void RestoreBaseline_WithoutRecord_ReportsNoError()
        {
            PowerPolicyService power = new(BuildApi(), NewStore());

            (bool success, int restored, int failed, string? error) =
                power.RestoreBaseline(FakePowerPolicyApi.BalancedScheme, PowerSchemeBaseline.PreviousKind);

            Assert.False(success);
            Assert.Equal(0, restored);
            Assert.Equal(0, failed);
            Assert.Null(error);
        }
    }
}
