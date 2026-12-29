using Microsoft.Extensions.Configuration;

namespace DatabaseCdcMcp.Configuration;

/// <summary>
/// MongoDB Change Streams 数据源配置；凭据只通过环境变量或本地配置提供。
/// </summary>
public sealed record MongoDbCdcSettings(
    string Uri,
    int MaxRetainedEvents)
{
    public const int DefaultMaxRetainedEvents = 100_000;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Uri);

    public static MongoDbCdcSettings FromConfiguration(IConfiguration configuration)
    {
        var maxRetainedEvents = ParsePositiveInt(
            configuration["MONGODB_CDC_MAX_RETAINED_EVENTS"],
            DefaultMaxRetainedEvents,
            "MONGODB_CDC_MAX_RETAINED_EVENTS");

        return new MongoDbCdcSettings(
            configuration["MONGODB_CDC_URI"] ?? string.Empty,
            maxRetainedEvents);
    }

    private static int ParsePositiveInt(string? value, int defaultValue, string variableName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        if (!int.TryParse(value, out var parsed) || parsed < 1)
        {
            throw new InvalidOperationException(
                $"{variableName} must be a positive 32-bit integer.");
        }

        return parsed;
    }
}
