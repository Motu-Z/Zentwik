using System;

namespace Zentwik.Core.Ipc
{
    /// <summary>管道传输层故障：连不上、超时、对端关闭、协议版本不符、消息超限。</summary>
    public sealed class IpcTransportException : Exception
    {
        public IpcTransportException(string message)
            : base(message)
        {
        }

        public IpcTransportException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}
