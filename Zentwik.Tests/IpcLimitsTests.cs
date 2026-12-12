using System.Text.Json;
using Xunit;
using Zentwik.Core.Ipc;
using Zentwik.Core.Serialization;

namespace Zentwik.Tests
{
    /// <summary>单条消息上限：400 KB Payload 能经源生成上下文原样往返；服务端只用同一常量当闸门。</summary>
    public sealed class IpcLimitsTests
    {
        [Fact]
        public void LargePayload_RoundTripsThroughSourceGenContext()
        {
            // 400 KB：明显超过旧的 64 KB，又留出 JSON 转义后的余量。
            string big = new('x', 400 * 1024);

            PipeResponse original = new()
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = "ok",
                Payload = big
            };

            string json = JsonSerializer.Serialize(original, IpcJsonContext.Default.PipeResponse);

            // 确认这条消息在旧上限下会被判超限 —— 否则这个测试证明不了任何事。
            Assert.True(WorkerPipeContract.Utf8.GetByteCount(json) > 64 * 1024);
            Assert.True(WorkerPipeContract.Utf8.GetByteCount(json) <= WorkerPipeContract.MaxMessageBytes);

            PipeResponse? back = JsonSerializer.Deserialize(json, IpcJsonContext.Default.PipeResponse);

            Assert.NotNull(back);
            Assert.True(back!.Success);
            Assert.Equal(big.Length, back.Payload!.Length);
        }
    }
}
