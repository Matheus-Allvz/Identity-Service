using StackExchange.Redis;

namespace IdentityService.Modules.M00Transversal.Redis;

public class DenylistService : IDenylist
{
    private readonly IConnectionMultiplexer _redis;
    private readonly TimeProvider _timeProvider;

    public DenylistService(IConnectionMultiplexer redis, TimeProvider timeProvider)
    {
        _redis = redis;
        _timeProvider = timeProvider;
    }

    private IDatabase Database => _redis.GetDatabase();

    public async Task RevokeJtiAsync(string jti, long exp, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var ttlSeconds = Math.Max(1, exp - now);
        await Database.StringSetAsync($"denylist:jti:{jti}", "1", TimeSpan.FromSeconds(ttlSeconds));
    }

    public async Task<bool> IsJtiRevokedAsync(string jti, CancellationToken cancellationToken = default)
    {
        return await Database.KeyExistsAsync($"denylist:jti:{jti}");
    }

    public async Task<long> BlockUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        await Database.StringSetAsync($"denylist:user:{userId:D}", now.ToString(), TimeSpan.FromSeconds(900));
        return now;
    }

    public async Task<long?> GetUserRevokedAtAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var val = await Database.StringGetAsync($"denylist:user:{userId:D}");
        return val.HasValue && long.TryParse(val.ToString(), out var s) ? s : null;
    }
}
