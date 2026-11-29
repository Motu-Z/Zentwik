using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zentwik.Core.Serialization;

public static class IpcJsonContext
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static IpcJsonDefault Default { get; } = new();
}

public sealed class IpcJsonDefault
{
    public JsonSerializerOptions Options => IpcJsonContext.Options;
}
