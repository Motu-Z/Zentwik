using Zentwik.Core;
using Zentwik.Core.Plans;
using Zentwik.Core.State;
using Zentwik.Core.Scenes;
using Zentwik.Core.Power;
using Zentwik.Core.Processes;
using Zentwik.Core.Diagnostics;
using Xunit;
using Zentwik.Desktop.Services;

namespace Zentwik.Desktop.Tests;

/// <summary>
/// 单实例闸门的命名规则。抢锁与管道唤醒只能在 Windows 上实测，
/// 这里只钉住两条容易写错的命名：互斥体按会话隔离、管道必须自带 SessionId。
/// </summary>
public sealed class SingleInstanceGateTests
{
    [Fact]
    public void Mutex_Name_Uses_Session_Local_Prefix()
    {
        // Local\ 前缀 = 按登录会话隔离：既不挡 Session 0 的服务，也不挡多用户各开一个。
        Assert.StartsWith(@"Local\", SingleInstanceGate.BuildMutexName(), StringComparison.Ordinal);
    }

    [Fact]
    public void Pipe_Name_Carries_Session_Id()
    {
        // 管道是全局命名空间，少了 SessionId 会唤醒别的会话里的实例。
        Assert.Equal("Zentwik.Desktop.Activate.3", SingleInstanceGate.BuildPipeName(3));
        Assert.NotEqual(SingleInstanceGate.BuildPipeName(1), SingleInstanceGate.BuildPipeName(2));
    }
}
