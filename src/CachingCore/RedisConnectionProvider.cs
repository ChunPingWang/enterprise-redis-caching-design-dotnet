using StackExchange.Redis;

namespace CachingCore;

public static class RedisConnectionProvider
{
    public static ConnectionMultiplexer Connect(string configuration = "localhost:6379,allowAdmin=true")
        => ConnectionMultiplexer.Connect(configuration);
}
