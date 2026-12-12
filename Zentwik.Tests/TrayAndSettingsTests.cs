using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Xunit;
using Zentwik.Core.Helpers;
using Zentwik.Core.Serialization;
using Zentwik.Core.Services;
using Zentwik.Tests.Fakes;

namespace Zentwik.Tests
{
    /// <summary>托盘生命周期与规则 Id 的纯逻辑；NotifyIcon 只在 UI 进程，判定全在 Core 的 TrayPolicy。</summary>
    public sealed class TrayAndSettingsTests
    {
        // ==================== TrayPolicy：该不该有托盘 ====================

        /// <summary>条件 = 自启形态为后台 + 托盘，或关闭行为为收进托盘。</summary>
        [Theory]
        [InlineData(AutoStartMode.WorkerWithTray, CloseBehavior.Exit, true)]
        [InlineData(AutoStartMode.None, CloseBehavior.Tray, true)]
        [InlineData(AutoStartMode.WorkerWithTray, CloseBehavior.Tray, true)]
        [InlineData(AutoStartMode.WorkerWithUI, CloseBehavior.Tray, true)]
        [InlineData(AutoStartMode.None, CloseBehavior.Exit, false)]
        [InlineData(AutoStartMode.WorkerOnly, CloseBehavior.Exit, false)]
        [InlineData(AutoStartMode.WorkerOnly, CloseBehavior.WorkerOnly, false)]
        [InlineData(AutoStartMode.WorkerWithUI, CloseBehavior.WorkerOnly, false)]
        public void ShouldShowTray_IsTheOrOfBothSwitches(
            AutoStartMode mode, CloseBehavior behavior, bool expected)
            => Assert.Equal(expected, TrayPolicy.ShouldShowTray(mode, behavior));

        [Theory]
        [InlineData(true, false, TrayAction.Create)]
        [InlineData(true, true, TrayAction.None)]
        [InlineData(false, true, TrayAction.Dispose)]
        [InlineData(false, false, TrayAction.None)]
        public void Decide_MapsShouldShowAndExistsToAction(bool shouldShow, bool exists, TrayAction expected)
            => Assert.Equal(expected, TrayPolicy.Decide(shouldShow, exists));

        /// <summary>创建与撤销严格配对，同一状态重复调用不动资源。</summary>
        [Fact]
        public void TrayLifecycle_CreatesAndDisposesExactlyOncePerTransition()
        {
            bool exists = false;
            int created = 0;
            int disposed = 0;

            void Sync(bool shouldShow)
            {
                switch (TrayPolicy.Decide(shouldShow, exists))
                {
                    case TrayAction.Create:
                        created++;
                        exists = true;
                        break;

                    case TrayAction.Dispose:
                        disposed++;
                        exists = false;
                        break;
                }
            }

            Sync(true);
            Assert.True(exists);
            Assert.Equal(1, created);

            // 幂等：条件仍为真，不该再建一次。
            Sync(true);
            Assert.Equal(1, created);
            Assert.Equal(0, disposed);

            Sync(false);
            Assert.False(exists);
            Assert.Equal(1, disposed);

            // 幂等：条件仍为假，不该再撤一次。
            Sync(false);
            Assert.Equal(1, disposed);

            // 来回切三次：建 3 次、撤 2 次，最终处于「有」。
            Sync(true);
            Sync(false);
            Sync(true);

            Assert.Equal(3, created);
            Assert.Equal(2, disposed);
            Assert.True(exists);
        }

        [Fact]
        public void Describe_ReportsBothSwitchesAndCurrentState()
        {
            string text = TrayPolicy.Describe(AutoStartMode.WorkerWithTray, CloseBehavior.Exit, exists: false);

            Assert.Contains(nameof(AutoStartMode.WorkerWithTray), text, StringComparison.Ordinal);
            Assert.Contains(nameof(CloseBehavior.Exit), text, StringComparison.Ordinal);
            Assert.Contains("未创建", text, StringComparison.Ordinal);
        }

        // ==================== 计划任务路径自愈：参数 → 形态 ====================

        /// <summary>校正任务路径时从参数倒推形态，认不出按「只拉 Worker」。</summary>
        [Theory]
        [InlineData(null, AutoStartMode.WorkerOnly)]
        [InlineData("", AutoStartMode.WorkerOnly)]
        [InlineData("--open-ui", AutoStartMode.WorkerWithUI)]
        [InlineData("--tray", AutoStartMode.WorkerWithTray)]
        [InlineData("--TRAY", AutoStartMode.WorkerWithTray)]
        public void ParseArgumentsMode_MapsTaskArgumentsBackToMode(string? arguments, AutoStartMode expected)
        {
            Assert.Equal(expected, AutoStartService.ParseArgumentsMode(arguments));
        }

        // ==================== UiSettings：属性变更广播 ====================

        /// <summary>只有影响进程生命周期的字段广播，其余由绑定就地刷新。</summary>
        [Fact]
        public void UiSettings_RaisesPropertyChanged_OnlyForLifecycleFields()
        {
            UiSettings settings = new();
            List<string?> names = new();
            settings.PropertyChanged += (_, e) => names.Add(e.PropertyName);

            settings.AutoStartMode = AutoStartMode.WorkerWithTray;
            settings.CloseBehavior = CloseBehavior.Tray;

            settings.ThemeMode = AppThemeMode.Dark;
            settings.NotifyOnError = false;
            settings.WatchProcessBinding = false;

            Assert.Equal(
                new[] { nameof(UiSettings.AutoStartMode), nameof(UiSettings.CloseBehavior) },
                names);
        }

        /// <summary>赋同一个值不广播：回滚路径会重复赋值，否则托盘图标闪一下。</summary>
        [Fact]
        public void UiSettings_DoesNotRaise_WhenValueUnchanged()
        {
            UiSettings settings = new() { AutoStartMode = AutoStartMode.WorkerOnly };
            int raised = 0;
            settings.PropertyChanged += (_, _) => raised++;

            settings.AutoStartMode = AutoStartMode.WorkerOnly;

            Assert.Equal(0, raised);
        }

        /// <summary>落盘文件里不能再出现「托盘开关」字段，旧键在下次保存时自然清掉。</summary>
        [Fact]
        public void UiSettings_SerializesWithoutAnyTraySwitch()
        {
            string json = JsonSerializer.Serialize(
                new UiSettings { AutoStartMode = AutoStartMode.WorkerWithTray },
                AppJsonContext.Default.UiSettings);

            using JsonDocument doc = JsonDocument.Parse(json);

            foreach (JsonProperty property in doc.RootElement.EnumerateObject())
            {
                Assert.DoesNotContain("Tray", property.Name, StringComparison.OrdinalIgnoreCase);
            }

            Assert.Contains("WorkerWithTray", json, StringComparison.Ordinal);
        }

        // ==================== ScheduleRule.Id ====================

        /// <summary>旧 bindings.json 不再被读取：这是行为约定，不是注释。</summary>
        [Fact]
        public void SchedulingStore_DoesNotReadLegacyRuleFile()
        {
            FakeAppPaths paths = new();

            try
            {
                Directory.CreateDirectory(paths.DataDirectory);
                File.WriteAllText(
                    paths.File("bindings.json"),
                    """
                    { "Rules": [ { "Name": "game.exe", "Target": 1 } ] }
                    """);

                SchedulingStore store = new(new FakeLogService(), paths);
                store.Load();

                Assert.Empty(store.Profile.Rules);
            }
            finally
            {
                TryDelete(paths.DataDirectory);
            }
        }

        private static void TryDelete(string directory)
        {
            try
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 临时目录清理失败不影响断言结果。
            }
        }
    }
}
