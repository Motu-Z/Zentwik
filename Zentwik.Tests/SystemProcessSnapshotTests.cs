using System.Collections.Generic;
using System.Diagnostics;
using Xunit;
using Zentwik.Core.Services;

namespace Zentwik.Tests
{
    /// <summary>
    /// 全表进程快照的真机验证：结构体布局错了、ImageName 偏移错了，
    /// 都不可能正好在本进程上读出正确的 PID 与映像名。
    /// </summary>
    public sealed class SystemProcessSnapshotTests
    {
        [Fact]
        public void Capture_ReadsOwnProcess()
        {
            SystemProcessSnapshot snapshot = new();
            List<ProcessIdentity> frame = snapshot.Capture(new List<ProcessIdentity>());

            Assert.NotEmpty(frame);

            using Process self = Process.GetCurrentProcess();

            ProcessIdentity? mine = null;
            foreach (ProcessIdentity item in frame)
            {
                if (item.Pid == self.Id)
                {
                    mine = item;
                    break;
                }
            }

            Assert.NotNull(mine);

            // 映像名必须带扩展名：规则按 "cs2.exe" 这种写法匹配，少了后缀就永远命中不了。
            Assert.Equal(self.ProcessName + ".exe", mine!.Value.Name, ignoreCase: true);

            // 创建时间是 PID 复用判据，累计 CPU 时间是占用率基线，两者都不能为空。
            Assert.True(mine.Value.CreateTime > 0);
            Assert.True(mine.Value.CpuTime100Ns > 0);
        }
    }
}
