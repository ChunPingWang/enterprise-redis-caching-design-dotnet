using System.Text.Json;

namespace CachingCore;

public sealed record LogicalCacheEntry<T>(T Data, DateTimeOffset ExpireAt)
{
    public bool IsLogicallyExpired(DateTimeOffset now) => now >= ExpireAt;

    public string ToJson() => JsonSerializer.Serialize(this);

    public static LogicalCacheEntry<T>? FromJson(string? json) =>
        string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<LogicalCacheEntry<T>>(json);
}
