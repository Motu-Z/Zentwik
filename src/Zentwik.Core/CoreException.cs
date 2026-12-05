namespace Zentwik.Core;

/// <summary>业务错误：Code 是协议错误码，Message 是给人看的一句话。</summary>
public sealed class CoreException(string code, string detail) : Exception(detail)
{
    public string Code { get; } = code;
}
