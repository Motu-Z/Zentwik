using Zentwik.Core.Helpers;
using Zentwik.Core.Ipc;
using Zentwik.Core.Services;
using Xunit;

namespace Zentwik.Tests
{
    /// <summary>管道契约：常量形状 + 版本协商只有「相等才通过」一条规则。</summary>
    public sealed class WorkerPipeContractTests
    {
        [Fact]
        public void Capability_payload_roundtrips_states_and_usable()
        {
            CapabilitySnapshotPayload payload = new()
            {
                Vendor = CpuVendorNames.Amd,
                Modules =
                {
                    new ModuleInfoPayload
                    {
                        Id = "amd.cpu",
                        Name = "AMD 处理器调校",
                        Version = "1.0",
                        States = { "installed", "enabled", "hardwareSupported" },
                        Requires = { "core.runtime" },
                        Provides = { "tuning.apply" },
                        Reason = "驱动未安装"
                    }
                },
                Capabilities =
                {
                    new CapabilityInfoPayload
                    {
                        Id = "tuning.apply",
                        Provider = "amd.cpu",
                        States = { "installed", "enabled", "hardwareSupported" },
                        Usable = false,
                        Reason = "驱动未安装"
                    }
                }
            };

            string json = System.Text.Json.JsonSerializer.Serialize(
                payload, Zentwik.Core.Serialization.IpcJsonContext.Default.CapabilitySnapshotPayload);

            CapabilitySnapshotPayload? back = System.Text.Json.JsonSerializer.Deserialize(
                json, Zentwik.Core.Serialization.IpcJsonContext.Default.CapabilitySnapshotPayload);

            Assert.NotNull(back);
            Assert.Equal("amd", back!.Vendor);
            Assert.Single(back.Modules);
            Assert.Equal("amd.cpu", back.Modules[0].Id);
            Assert.Equal(new[] { "installed", "enabled", "hardwareSupported" }, back.Modules[0].States);
            Assert.Equal(new[] { "core.runtime" }, back.Modules[0].Requires);
            Assert.Single(back.Capabilities);
            Assert.False(back.Capabilities[0].Usable);
            Assert.Equal("tuning.apply", back.Capabilities[0].Id);
        }

        [Fact]
        public void ValidateVersion_accepts_only_protocol_version()
        {
            Assert.True(WorkerPipeContract.ValidateVersion(WorkerPipeContract.ProtocolVersion, out string ok));
            Assert.Equal(string.Empty, ok);

            foreach (int bad in new[] { 0, WorkerPipeContract.ProtocolVersion - 1, WorkerPipeContract.ProtocolVersion + 1, -1 })
            {
                Assert.False(WorkerPipeContract.ValidateVersion(bad, out string error));
                Assert.Equal(WorkerPipeContract.VersionMismatchMessage, error);
            }
        }

        [Fact]
        public void VersionMismatchResponse_has_fixed_shape()
        {
            PipeResponse response = WorkerPipeContract.VersionMismatchResponse();
            Assert.Equal(WorkerPipeContract.ProtocolVersion, response.Version);
            Assert.False(response.Success);
            Assert.Equal(WorkerPipeContract.VersionMismatchMessage, response.Message);
            Assert.Null(response.Payload);
        }

        [Fact]
        public void Topology_payload_roundtrips_core_relations()
        {
            CpuTopologyPayload payload = new()
            {
                Cores = 8,
                CoresPerCcd = 8,
                ThreadsPerCore = 2,
                Vendor = CpuVendorNames.Intel,
                CoreMasks = new CoreMask[] { new(0x3UL), new(0xCUL) },
                CoreClasses = new[] { 10, 1 }
            };

            string json = System.Text.Json.JsonSerializer.Serialize(
                payload, Zentwik.Core.Serialization.IpcJsonContext.Default.CpuTopologyPayload);

            CpuTopologyPayload? back = System.Text.Json.JsonSerializer.Deserialize(
                json, Zentwik.Core.Serialization.IpcJsonContext.Default.CpuTopologyPayload);

            Assert.NotNull(back);
            Assert.Equal("intel", back!.Vendor);
            Assert.Equal(new CoreMask[] { new(0x3UL), new(0xCUL) }, back.CoreMasks);
            Assert.Equal(new[] { 10, 1 }, back.CoreClasses);
            Assert.Contains("\"0x3\"", json);
        }
    }
}
