using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rockestra.ConfigDsl;

public static class ConfigJson
{
    private static readonly JsonSerializerOptions s_options = CreateOptions();

    public static string Serialize<T>(T value)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(value);
        return JsonSerializer.Serialize(value, s_options);
    }

    private static JsonSerializerOptions CreateOptions() => new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNamingPolicy = SnakeCaseLowerNamingPolicy.Instance,
    };

    private sealed class SnakeCaseLowerNamingPolicy : JsonNamingPolicy
    {
        public static readonly SnakeCaseLowerNamingPolicy Instance = new();

        public override string ConvertName(string name) => SnakeCase.Convert(name);
    }
}
