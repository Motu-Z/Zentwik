using Zentwik.Core;
using Zentwik.Core.Plans;
using Zentwik.Core.State;
using Zentwik.Core.Scenes;
using Zentwik.Core.Power;
using Zentwik.Core.Processes;
using Xunit;
using Zentwik.Contracts.Dto;
using Zentwik.Core.Diagnostics;

namespace Zentwik.Core.Tests;

public sealed class DiagnosticLogTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"zentwik-log-{Guid.NewGuid():N}");

    [Fact]
    public void Repeated_Debug_Is_Coalesced_Into_One_Line()
    {
        Run(log =>
        {
            for (var i = 0; i < 11; i++)
            {
                log.Debug("客户端接入 pid 22412");
            }
        });

        var text = ReadLog();
        Assert.Equal(1, CountLines(text));
        Assert.Contains("重复 11 次", text, StringComparison.Ordinal);
        Assert.Contains("客户端接入 pid 22412", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Different_Debug_Messages_Stay_Separate()
    {
        Run(log =>
        {
            log.Debug("客户端接入 pid 1");
            log.Debug("客户端断开 pid 1");
        });

        var text = ReadLog();
        Assert.Equal(2, CountLines(text));
        Assert.DoesNotContain("重复", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Pending_Debug_Flushes_Before_Info_And_Stays_Out_Of_Recent()
    {
        IReadOnlyList<LogEntryDto> recent = [];

        Run(log =>
        {
            log.Debug("客户端接入 pid 2");
            log.Info("方案已保存：cpu rev 1");
            recent = log.Recent(10);
        });

        var lines = ReadLog().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);

        // 时间顺序不能倒：debug 组先落盘，info 后落盘。
        Assert.Contains("DEBUG", lines[0], StringComparison.Ordinal);
        Assert.Contains("INFO", lines[1], StringComparison.Ordinal);

        // debug 不进日志页缓冲。
        Assert.Single(recent);
        Assert.Equal("info", recent[0].Level);
    }

    [Fact]
    public void Merged_Startup_Facts_Are_One_Line()
    {
        Run(log => log.Info(
            "代理启动 v0.1.0：协议 v2，管道 zentwik-service，服务模式，数据目录 C:\\ProgramData\\Zentwik；状态 已加载（方案 1 / 场景 0 / 账本 23）；唤醒核对 已启用"));

        Assert.Equal(1, CountLines(ReadLog()));
    }

    [Fact]
    public void Recent_Filters_By_Level()
    {
        IReadOnlyList<LogEntryDto> errors = [];

        Run(log =>
        {
            log.Info("信息一");
            log.Warn("警告一");
            log.Error("错误一");
            errors = log.Recent(10, "error");
        });

        Assert.Equal("错误一", Assert.Single(errors).Message);
    }

    [Fact]
    public void Export_Writes_Filtered_Lines_And_Honours_Limit()
    {
        var target = Path.Combine(_directory, "exports", "tail.log");

        Run(log =>
        {
            log.Info("信息一");
            log.Warn("警告一");
            log.Warn("警告二");
            log.Error("错误一");

            // 攒批的 info 也要在导出前落盘，否则条数对不上。
            var (lines, bytes) = log.Export(target, "warn", 10);

            Assert.Equal(2, lines);
            Assert.True(bytes > 0);
        });

        var exported = File.ReadAllText(target);
        Assert.Contains("警告一", exported, StringComparison.Ordinal);
        Assert.Contains("警告二", exported, StringComparison.Ordinal);

        // 级别是精确匹配，与 diagnostics.log 的过滤口径一致。
        Assert.DoesNotContain("错误一", exported, StringComparison.Ordinal);
        Assert.DoesNotContain("信息一", exported, StringComparison.Ordinal);
    }

    [Fact]
    public void Export_Limit_Keeps_The_Newest_Lines()
    {
        var target = Path.Combine(_directory, "exports", "newest.log");

        Run(log =>
        {
            for (var i = 1; i <= 5; i++)
            {
                log.Error($"错误 {i}");
            }

            log.Export(target, "error", 2);
        });

        var exported = File.ReadAllText(target);
        Assert.DoesNotContain("错误 3", exported, StringComparison.Ordinal);
        Assert.Contains("错误 4", exported, StringComparison.Ordinal);
        Assert.Contains("错误 5", exported, StringComparison.Ordinal);
    }

    private void Run(Action<DiagnosticLog> body)
    {
        using var log = new DiagnosticLog(_directory, echoToConsole: false);
        body(log);
    }

    private string ReadLog()
    {
        // DiagnosticLog 把文件统一放在 <数据目录>/logs 下。
        var path = Directory.GetFiles(Path.Combine(_directory, "logs"), "service-*.log").Single();
        return File.ReadAllText(path);
    }

    private static int CountLines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
