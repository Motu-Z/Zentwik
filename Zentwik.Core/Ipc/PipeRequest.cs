namespace Zentwik.Core.Ipc
{
    /// <summary>一条管道请求。字段刻意保持三个：协议只有一个版本、一条命令、一段可选载荷。字段刻意保持三个：协议只有一个版本、一条命令、一段可选载荷。</summary>
    public sealed class PipeRequest
    {
        /// <summary>协议版本。默认 0 表示未赋值，必须由调用方显式填，不能靠反序列化补。</summary>
        public int Version { get; set; }

        /// <summary>命令字。取值见 <see cref="WorkerPipeContract"/> 的 Command* 常量。</summary>
        public string Command { get; set; } = string.Empty;

        /// <summary>命令载荷。无参数的命令（ping / shutdown）留空。</summary>
        public string? Payload { get; set; }
    }
}
