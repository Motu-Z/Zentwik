using System;
using System.Diagnostics;
using Xunit;
using Zentwik.Core.Services;

namespace Zentwik.Tests
{
    /// <summary>
    /// 优先级下发只在本进程上验：改自己的优先级不需要额外权限，
    /// 也能同时证明 SetProcessInformation 的声明与结构体尺寸是对的。
    /// </summary>
    public sealed class PriorityApplyTests
    {
        [Fact]
        public void Options_EndsWithEcoQoS()
        {
            Assert.Equal(6, ProcessPriority.Options.Length);
            Assert.Equal("高", ProcessPriority.DisplayOf(ProcessPriority.Options[0]));
            Assert.Equal("效率模式", ProcessPriority.DisplayOf(ProcessPriority.Options[5]));
            Assert.Equal(ProcessPriority.Low, ProcessPriority.Options[4]);
        }

        [Fact]
        public void EcoQoS_AppliesAndNormalClears()
        {
            int pid = Environment.ProcessId;

            try
            {
                Assert.Equal(1, ProcessPriority.Apply(pid, ProcessPriority.EcoQoS).Ok);
            }
            finally
            {
                Assert.Equal(1, ProcessPriority.Apply(pid, ProcessPriority.Normal).Ok);
            }
        }

        [Fact]
        public void UnknownLabel_Fails()
        {
            PriorityApplyResult result = ProcessPriority.Apply(Environment.ProcessId, "Turbo");
            Assert.Equal(0, result.Ok);
            Assert.False(string.IsNullOrEmpty(result.Error));
        }

        /// <summary>
        /// 原值在改之前读、改之后写回，回读走 System.Diagnostics，与下发用的
        /// SetPriorityClass 是两条不同的路：只断言返回值等于 1 是自证。
        /// </summary>
        [Fact]
        public void Restore_PutsBackTheClassThatWasThereBefore()
        {
            int pid = Environment.ProcessId;
            ProcessPriorityClass before = Process.GetCurrentProcess().PriorityClass;
            string origin = ProcessPriority.ReadClass(pid);

            Assert.False(string.IsNullOrEmpty(origin));

            try
            {
                Assert.Equal(1, ProcessPriority.Apply(pid, ProcessPriority.EcoQoS).Ok);
                Assert.Equal(ProcessPriorityClass.Idle, Process.GetCurrentProcess().PriorityClass);

                Assert.Equal(1, ProcessPriority.Restore(pid, origin).Ok);
                Assert.Equal(before, Process.GetCurrentProcess().PriorityClass);
            }
            finally
            {
                ProcessPriority.Restore(pid, origin);
            }
        }
    }
}
