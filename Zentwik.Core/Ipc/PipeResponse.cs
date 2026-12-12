namespace Zentwik.Core.Ipc
{
    /// <summary>一条管道响应。「命令执行失败」是业务结果（例如 shutdown 被拒绝、载荷格式不对）， 它必须能被记录、被展示、被重试；「命令执行失败」是业务结果（例如 shutdown 被拒绝、载荷格式不对）， 它必须能被记录、被展示、被重试；</summary>
    public sealed class PipeResponse
    {
        /// <summary>协议版本。与请求版本不一致时客户端必须拒绝这条响应。与请求版本不一致时客户端必须拒绝这条响应。</summary>
        public int Version { get; set; }

        /// <summary>命令是否执行成功。</summary>
        public bool Success { get; set; }

        /// <summary>给人看的一句话结果。成功时可为空，失败时必须说明原因。</summary>
        public string Message { get; set; } = string.Empty;

        /// <summary>命令载荷。ping 返回 <c>pong</c>，其余命令按需填充。</summary>
        public string? Payload { get; set; }
    }
}
