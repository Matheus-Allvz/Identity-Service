using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset;
using StackExchange.Redis;

namespace IdentityService.Modules.M01Login;

public sealed class RedisUserPendingCodes : IUserPendingCodes
{
    private readonly IConnectionMultiplexer _redis;

    public RedisUserPendingCodes(IConnectionMultiplexer redis)
    {
        _redis = redis;
    }

    /// <summary>
    /// Chaves por usuário do TDD §4.5. <c>invite:*</c> e <c>email-change:*</c> ainda não são gravadas (T-027, T-028, T-036),
    /// mas já entram aqui para a exclusão não depender da ordem das fases. Os limitadores do esqueci-senha
    /// (<c>pwreset:rl:*</c>) são por e-mail/IP, não por usuário, e ficam.
    /// </summary>
    public static RedisKey[] Keys(Guid userId) =>
    [
        RedisPasswordResetCodeStore.CodeKey(userId),
        RedisPasswordResetCodeStore.AttemptsKey(userId),
        $"invite:code:{userId:D}",
        $"invite:attempts:{userId:D}",
        $"email-change:code:{userId:D}",
        $"email-change:attempts:{userId:D}",
        $"email-change:limit:{userId:D}"
    ];

    public async Task DeleteAllAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await _redis.GetDatabase().KeyDeleteAsync(Keys(userId));
    }
}
