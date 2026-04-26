using StackExchange.Redis;
using Xunit;

namespace CachingCore.Tests;

public sealed class RedisFixture : IAsyncLifetime
{
    public ConnectionMultiplexer Connection { get; private set; } = null!;
    public IDatabase Db => Connection.GetDatabase();

    public async Task InitializeAsync()
    {
        Connection = await ConnectionMultiplexer.ConnectAsync(
            "localhost:6379,allowAdmin=true,abortConnect=false");
        await Db.ExecuteAsync("FLUSHDB");
    }

    public async Task DisposeAsync()
    {
        await Connection.DisposeAsync();
    }
}

[CollectionDefinition("Redis")]
public class RedisCollection : ICollectionFixture<RedisFixture> { }
