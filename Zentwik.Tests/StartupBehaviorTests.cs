using System.Text.Json;
using Xunit;
using Zentwik.Core.Helpers;
using Zentwik.Core.Serialization;
using Zentwik.Core.Services;
using Zentwik.Tests.Fakes;
using Zentwik.Worker;

namespace Zentwik.Tests
{
    /// <summary>启动 / 关闭行为的纯逻辑：命令行组装、关闭策略、Payload 解析；写错不报错，只表现成另一种行为。</summary>
    public sealed class StartupBehaviorTests
    {
        // ==================== 命令行组装 ====================

        [Theory]
        [InlineData(AutoStartMode.WorkerWithUI, "--open-ui")]
        [InlineData(AutoStartMode.WorkerWithTray, "--tray")]
        [InlineData(AutoStartMode.WorkerOnly, "")]
        [InlineData(AutoStartMode.None, "")]
        public void BuildArguments_MapsModeToSwitch(AutoStartMode mode, string expected)
        {
            Assert.Equal(expected, AutoStartService.BuildArguments(mode));
        }

        /// <summary>None 与 WorkerOnly 参数都是空串，只有 None 会被 Enable 拒绝。</summary>
        [Fact]
        public void Enable_WithNone_RefusedWithoutTouchingTaskScheduler()
        {
            AutoStartService service = new(new FakeLogService());

            // 返回 false 而不是抛异常：调用方（管道分派）只处理 bool。
            Assert.False(service.Enable(AutoStartMode.None));
        }

        // ==================== 关闭策略 ====================

        /// <summary>三档关闭策略的判定形状一致：不取消、退出界面、保留主窗口引用。</summary>
        [Theory]
        [InlineData(CloseBehavior.Tray)]
        [InlineData(CloseBehavior.Exit)]
        [InlineData(CloseBehavior.WorkerOnly)]
        public void ClosePolicy_AlwaysShutsDownUi(CloseBehavior behavior)
        {
            CloseDecision decision = CloseBehaviorPolicy.Decide(behavior);

            Assert.False(decision.Cancel);
            Assert.True(decision.Shutdown);
            Assert.False(decision.ClearMainWindow);
        }

        /// <summary>Exit 与 WorkerOnly 判定一致，但日志必须不同。</summary>
        [Fact]
        public void ClosePolicy_ExitAndWorkerOnly_LogDifferently()
        {
            string exit = CloseBehaviorPolicy.Decide(CloseBehavior.Exit).LogMessage;
            string workerOnly = CloseBehaviorPolicy.Decide(CloseBehavior.WorkerOnly).LogMessage;

            Assert.NotEqual(exit, workerOnly);
            Assert.Contains("[关闭行为]", exit, System.StringComparison.Ordinal);
            Assert.Contains("[关闭行为]", workerOnly, System.StringComparison.Ordinal);
        }

        /// <summary>三档中文说明必须互不相同，否则下拉看起来是同一件事。</summary>
        [Fact]
        public void ClosePolicy_DescribeIsDistinctForEveryBehavior()
        {
            string exit = CloseBehaviorPolicy.Describe(CloseBehavior.Exit);
            string tray = CloseBehaviorPolicy.Describe(CloseBehavior.Tray);
            string workerOnly = CloseBehaviorPolicy.Describe(CloseBehavior.WorkerOnly);

            Assert.NotEqual(exit, tray);
            Assert.NotEqual(tray, workerOnly);
            Assert.NotEqual(exit, workerOnly);
            Assert.NotEqual(string.Empty, exit);
        }

        // ==================== register-autostart 的 Payload ====================

        [Theory]
        [InlineData("WorkerWithUI", AutoStartMode.WorkerWithUI)]
        [InlineData("workerwithtray", AutoStartMode.WorkerWithTray)]
        [InlineData(" WorkerOnly ", AutoStartMode.WorkerOnly)]
        [InlineData("None", AutoStartMode.None)]
        public void ParseAutoStartMode_AcceptsEnumNames(string payload, AutoStartMode expected)
        {
            Assert.True(PipeServerService.TryParseAutoStartMode(payload, out AutoStartMode mode));
            Assert.Equal(expected, mode);
        }

        /// <summary>旧版 UI 发空 Payload，语义固定为「拉服务 + 开窗口」。</summary>
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void ParseAutoStartMode_EmptyMeansWorkerWithUi(string? payload)
        {
            Assert.True(PipeServerService.TryParseAutoStartMode(payload, out AutoStartMode mode));
            Assert.Equal(AutoStartMode.WorkerWithUI, mode);
        }

        /// <summary>数值形态必须拒绝：Enum.TryParse 默认接受「3」。</summary>
        [Theory]
        [InlineData("3")]
        [InlineData("99")]
        [InlineData("WorkerWithEverything")]
        public void ParseAutoStartMode_RejectsNumbersAndUnknownNames(string payload)
        {
            Assert.False(PipeServerService.TryParseAutoStartMode(payload, out _));
        }

        // ==================== ui.json 的默认值 ====================

        /// <summary>默认值必须是「不自启 + 关窗口就退」，不能靠枚举恰好为 0。</summary>
        [Fact]
        public void UiSettings_Defaults_AreConservative()
        {
            UiSettings settings = new();

            Assert.Equal(AutoStartMode.None, settings.AutoStartMode);
            Assert.Equal(CloseBehavior.Exit, settings.CloseBehavior);
        }

        /// <summary>两个枚举在 ui.json 里必须是名称而不是数字（可读、可手改）。</summary>
        [Fact]
        public void UiSettings_SerializesEnumsAsNames()
        {
            string json = JsonSerializer.Serialize(
                new UiSettings
                {
                    AutoStartMode = AutoStartMode.WorkerWithTray,
                    CloseBehavior = CloseBehavior.WorkerOnly
                },
                AppJsonContext.Default.UiSettings);

            Assert.Contains("\"WorkerWithTray\"", json, System.StringComparison.Ordinal);
            Assert.Contains("\"WorkerOnly\"", json, System.StringComparison.Ordinal);

            UiSettings? restored = JsonSerializer.Deserialize(json, AppJsonContext.Default.UiSettings);
            Assert.NotNull(restored);
            Assert.Equal(AutoStartMode.WorkerWithTray, restored!.AutoStartMode);
            Assert.Equal(CloseBehavior.WorkerOnly, restored.CloseBehavior);
        }

        // ==================== 旧键一律忽略（不迁移） ====================

        /// <summary>走真实的 Load 路径：只测 JsonSerializer 会漏掉读盘时的旧键兼容。</summary>
        private static UiSettings LoadFromJson(string json)
        {
            FakeAppPaths paths = new();
            try
            {
                paths.EnsureCreated();
                System.IO.File.WriteAllText(paths.File("ui.json"), json);

                UiSettingsStore store = new(paths);
                store.Load();
                return store.Settings;
            }
            finally
            {
                try
                {
                    System.IO.Directory.Delete(paths.DataDirectory, recursive: true);
                }
                catch
                {
                    // 清理失败不影响断言
                }
            }
        }

        // 旧键一律忽略，也不能让整份配置读失败；谁把迁移逻辑加回来，这条会红。
        [Fact]
        public void LegacyAndUnknownKeys_AreIgnored()
        {
            Assert.Equal(AutoStartMode.None, LoadFromJson("""{"AutoStart": true}""").AutoStartMode);

            UiSettings accent = LoadFromJson(
                """{"AccentVersion": 0, "FollowSystemAccentExplicit": true, "FollowSystemAccent": false}""");
            Assert.False(accent.FollowSystemAccent);

            Assert.Equal(
                CloseBehavior.Tray,
                LoadFromJson("""{"SomeFutureField": 42, "CloseBehavior": "Tray"}""").CloseBehavior);
        }

    }
}
